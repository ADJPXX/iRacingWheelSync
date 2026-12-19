using System.Diagnostics;
using System.Text;
using NSubstitute;

namespace iRacingWheelSync.Tests;

public sealed class MonitorTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative")]
    public void UnavailableDocumentsNeverSelectsAProfileInTheWorkingDirectory(string? documents)
    {
        Assert.Throws<DirectoryNotFoundException>(() => Program.ProfileDirectory(documents));
        var root = Path.GetFullPath(Path.GetTempPath());
        Assert.Equal(Path.Combine(root, "iRacing", "profiles", "controls", "Baseline"), Program.ProfileDirectory(root));
    }

    private sealed class ObservedProcess : Process
    {
        public bool Released { get; private set; }
        protected override void Dispose(bool disposing)
        {
            if (disposing) Released = true;
            base.Dispose(disposing);
        }
    }

    [Theory]
    [InlineData("iRacingSim")]
    [InlineData("iRacingSim64DX11")]
    [InlineData("iRacingUI")]
    public void EveryMatchingProcessIsDisposedEvenWhenTheFirstIsEnough(string name)
    {
        ObservedProcess[] matches = [new(), new(), new()];
        Assert.True(WindowsDevices.IsIRacingRunning(query => query == name ? matches : []));
        Assert.All(matches, process => Assert.True(process.Released));
        Assert.False(WindowsDevices.IsIRacingRunning(_ => []));
    }

    [Fact]
    public void NativeSessionIsReleasedOnSuccessAndFailure()
    {
        var input = Substitute.For<IDisposable>();
        Assert.Empty(WindowsDevices.ReadSnapshot(() => input, _ => []));
        Assert.Throws<IOException>(() =>
            WindowsDevices.ReadSnapshot(() => input, _ => throw new IOException("Device disconnected")));
        input.Received(2).Dispose();
    }

    [Fact]
    public void PollRetriesFailedInitializationThenUsesOneHardwareSnapshotForBothGuids()
    {
        var directory = Directory.CreateTempSubdirectory("wheel-poll-");
        try
        {
            var store = new ProfileStore(directory.FullName);
            var product = Guid.NewGuid();
            var connected = Guid.NewGuid();
            var old = Guid.NewGuid();
            var yaml = Path.Combine(directory.FullName, "joyCalib.yaml");
            var cfg = Path.Combine(directory.FullName, "controls.cfg");
            File.WriteAllText(yaml, $"CalibrationInfo:\n  DeviceList:\n  - ProductGUID: '{product:B}'\n    InstanceGUID: '{old:B}'\n", Encoding.UTF8);
            var initialCfg = ControlsFixture.Axis(product, old);
            File.WriteAllBytes(cfg, initialCfg);
            int calls = 0;
            IReadOnlyList<WheelDevice> Devices() => ++calls switch
            {
                1 => throw new IOException("DirectInput initialization failed"),
                2 => [new(product, connected)],
                _ => throw new InvalidOperationException("Hardware was sampled twice in one poll")
            };
            Assert.Throws<IOException>(() => Program.Poll(store, Devices, () => false, default));
            Assert.Equal(initialCfg, File.ReadAllBytes(cfg));
            Assert.Equal(new PollResult(SyncResult.Updated, old, connected),
                Program.Poll(store, Devices, () => false, default));
            Assert.Equal(2, calls);
            Assert.Equal(ControlsFixture.Axis(product, connected), File.ReadAllBytes(cfg));
            Assert.Contains(connected.ToString("D"), File.ReadAllText(yaml), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(SyncResult.Equal, Program.Poll(store, () => [new(product, connected)], () => false, default).Result);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task DistinctConsecutiveErrorsAreVisibleAndRetryDelayResetsAfterRecovery()
    {
        using var stop = new CancellationTokenSource();
        List<double> delays = [];
        List<string> messages = [];
        int polls = 0;
        var monitor = new WheelMonitor(_ => ++polls switch
        {
            1 or 2 => throw new IOException("locked"),
            3 => throw new InvalidDataException("journal damaged"),
            4 => new(SyncResult.Equal),
            5 => new(SyncResult.Equal),
            _ => throw new InvalidOperationException()
        }, messages.Add, (_, _) => Task.CompletedTask, (delay, _) =>
        {
            delays.Add(delay.TotalSeconds);
            if (delays.Count == 6) stop.Cancel();
            return Task.CompletedTask;
        });
        await monitor.RunAsync(stop.Token).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([3d, 6, 12, 24, 3, 3], delays);
        Assert.Equal(3, messages.Count);
        Assert.Contains("locked", messages[0]);
        Assert.Contains("journal damaged", messages[1]);
        Assert.Contains("both profile files", messages[2]);
    }

    [Fact]
    public async Task ShutdownInterruptsDelayWithoutOpeningFilesOrWaitingThreeSeconds()
    {
        using var stop = new CancellationTokenSource();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = new WheelMonitor(_ => throw new InvalidOperationException(), _ => { },
            (_, _) => Task.CompletedTask, (_, token) =>
            {
                waiting.SetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, token);
            });
        var run = monitor.RunAsync(stop.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
