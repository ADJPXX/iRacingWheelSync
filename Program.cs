using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.DirectInput;

namespace iRacingWheelSync;

internal enum SyncResult
{
    Running, MissingFiles, NoWheel, Ambiguous, InvalidConfiguration, InconsistentControls, Equal, Updated, Busy
}

internal readonly record struct WheelDevice(Guid Product, Guid Instance);
internal sealed record MigrationPlan(SyncResult Result, byte[]? Yaml = null, byte[]? Controls = null)
{
    public Guid? ConfiguredInstance { get; init; }
    public Guid? ConnectedInstance { get; init; }
}

internal readonly record struct PollResult(SyncResult Result, Guid? Configured = null, Guid? Connected = null);

public static class Program
{
    public static async Task Main()
    {
        using var shutdown = new CancellationTokenSource();
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, signal =>
        {
            signal.Cancel = true;
            shutdown.Cancel();
        });
        var monitor = new WheelMonitor(
            token => Poll(new ProfileStore(ProfileDirectory(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))),
                WindowsDevices.ReadSnapshot, WindowsDevices.IsIRacingRunning, token),
            LogService.AddLog, NotificationService.SendAsync, Task.Delay);
        await monitor.RunAsync(shutdown.Token);
    }

    internal static string ProfileDirectory(string? documents)
    {
        if (string.IsNullOrWhiteSpace(documents) || !Path.IsPathFullyQualified(documents))
            throw new DirectoryNotFoundException("Windows did not provide an absolute Documents directory.");
        return Path.Combine(documents, "iRacing", "profiles", "controls", "Baseline");
    }

    internal static PollResult Poll(ProfileStore store, Func<IReadOnlyList<WheelDevice>> devices,
        Func<bool> isRunning, CancellationToken token)
    {
        MigrationPlan? migration = null;
        var result = store.Synchronize((yaml, controls) =>
        {
            migration = Calibration.Plan(yaml, controls, devices());
            return migration;
        }, isRunning, token);
        return result is SyncResult.Equal or SyncResult.Updated
            ? new(result, migration?.ConfiguredInstance, migration?.ConnectedInstance)
            : new(result);
    }
}

internal static class WindowsDevices
{
    private static readonly string[] ProcessNames = ["iRacingSim", "iRacingSim64DX11", "iRacingUI"];

    internal static bool IsIRacingRunning() => IsIRacingRunning(Process.GetProcessesByName);

    internal static bool IsIRacingRunning(Func<string, Process[]> find)
    {
        foreach (var name in ProcessNames)
        {
            var matches = find(name);
            foreach (var process in matches)
                process.Dispose();
            if (matches.Length != 0)
                return true;
        }
        return false;
    }

    internal static IReadOnlyList<WheelDevice> ReadSnapshot() =>
        ReadSnapshot(() => DInput.DirectInput8Create(), input => input
            .GetDevices(DeviceClass.GameControl, DeviceEnumerationFlags.AttachedOnly)
            .Select(device => new WheelDevice(device.ProductGuid, device.InstanceGuid)).ToArray());

    internal static IReadOnlyList<WheelDevice> ReadSnapshot<T>(Func<T> open, Func<T, WheelDevice[]> enumerate)
        where T : IDisposable
    {
        using var input = open();
        return enumerate(input);
    }
}
