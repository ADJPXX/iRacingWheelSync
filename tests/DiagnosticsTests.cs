using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using NSubstitute;

namespace iRacingWheelSync.Tests;

public sealed class DiagnosticsTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("wheel-sync-diagnostics-");
    private string Primary => Path.Combine(directory.FullName, "app.log");
    private string Fallback => Path.Combine(directory.FullName, "fallback", "app.log");

    public void Dispose() => directory.Delete(recursive: true);

    [Fact]
    public async Task ConcurrentCreationAndAppendPreserveEveryEntry()
    {
        const int count = 80;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = Enumerable.Range(0, count).Select(index => Task.Run(async () =>
        {
            await start.Task;
            LogService.Write(Primary, Fallback, null, TextWriter.Null);
            LogService.Write(Primary, Fallback, $"entry-{index:D3}", TextWriter.Null);
        })).ToArray();
        start.SetResult();
        await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(10));

        var lines = File.ReadAllLines(Primary);
        Assert.Equal(count, lines.Length);
        for (var index = 0; index < count; index++)
            Assert.Single(lines, line => line.EndsWith($"entry-{index:D3}", StringComparison.Ordinal));
        Assert.False(File.Exists(Fallback));
    }

    [Fact]
    public void LockedPrimaryUsesFallbackAndResumesAfterRelease()
    {
        File.WriteAllText(Primary, "existing entry\n");
        using (File.Open(Primary, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            LogService.Write(Primary, Fallback, null, TextWriter.Null);
            LogService.Write(Primary, Fallback, "configuration error", TextWriter.Null);
        }

        Assert.Contains("configuration error", File.ReadAllText(Fallback));
        LogService.Write(Primary, Fallback, "next cycle", TextWriter.Null);
        var primary = File.ReadAllText(Primary);
        Assert.Contains("existing entry", primary);
        Assert.Contains("next cycle", primary);
    }

    [Fact]
    public void FailureOfBothLogFilesAndStderrDoesNotEscape()
    {
        using var errors = new StringWriter();
        var impossible = Path.Combine(Primary, "nested", "app.log");
        File.WriteAllText(Primary, "ordinary file, not a directory");
        LogService.Write(impossible, impossible, "original failure", errors);
        Assert.Contains("original failure", errors.ToString());
        errors.Close();
        LogService.Write(impossible, impossible, "next cycle", errors);
    }

    [Fact]
    public async Task QuotesNewlinesAndUnicodeTravelOnlyAsMessageData()
    {
        const string message = "Driver's wheel \"GT\"\r\nCalibração 🏁 & <wheel>";
        var log = Substitute.For<Action<string>>();
        var launches = new List<ProcessStartInfo>();
        Task Capture(ProcessStartInfo info, CancellationToken token)
        {
            launches.Add(info);
            return Task.CompletedTask;
        }

        await NotificationService.SendAsync(message, default, Capture, log);
        await NotificationService.SendAsync("Baseline is already synchronized.", default, Capture, log);
        Assert.Equal(2, launches.Count);
        Assert.Equal(launches[0].ArgumentList.ToArray(), launches[1].ArgumentList.ToArray());
        var info = launches[0];
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
        Assert.Equal(message, info.Environment["IRACING_WHEEL_SYNC_TOAST"]);
        var script = info.ArgumentList.Last();
        Assert.DoesNotContain(message, script);
        Assert.Contains("ToastText01", script);
        Assert.Contains("CreateTextNode($env:IRACING_WHEEL_SYNC_TOAST)", script);
        Assert.DoesNotContain("sincronizado com o novo GUID", script);
        log.DidNotReceiveWithAnyArgs().Invoke(default!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("bad\u0001text")]
    public async Task InvalidToastTextDoesNotLaunchAProcess(string? message)
    {
        var calls = 0;
        var log = Substitute.For<Action<string>>();
        await NotificationService.SendAsync(message, default, (_, _) =>
        {
            calls++;
            return Task.CompletedTask;
        }, log);

        Assert.Equal(0, calls);
        if (!string.IsNullOrWhiteSpace(message))
            log.Received(1).Invoke(Arg.Any<string>());
    }

    [Fact]
    public async Task NotificationFailureIsLoggedOnceAndCancellationSkipsLaunch()
    {
        var log = Substitute.For<Action<string>>();
        var calls = 0;
        Task Fail(ProcessStartInfo info, CancellationToken token)
        {
            calls++;
            throw new Win32Exception("PowerShell unavailable");
        }

        await NotificationService.SendAsync("Sync complete", default, Fail, log);
        log.Received(1).Invoke(Arg.Is<string>(entry => entry.Contains("PowerShell unavailable")));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            NotificationService.SendAsync("Sync complete", new CancellationToken(true), Fail, log));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimeoutAndCancellationReapTheLaunchedProcess(bool callerCancels)
    {
        using var stop = new CancellationTokenSource();
        Process? observer = null;
        SafeProcessHandle? launchedHandle = null;
        try
        {
            var info = OperatingSystem.IsWindows()
                ? new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /q /c set /p marker=")
                : new ProcessStartInfo("/bin/cat");
            info.CreateNoWindow = true;
            info.UseShellExecute = false;
            info.RedirectStandardInput = true;
            var run = NotificationService.RunProcessAsync(info,
                callerCancels ? TimeSpan.FromSeconds(10) : TimeSpan.FromMilliseconds(500),
                stop.Token, options =>
                {
                    var process = Process.Start(options)!;
                    launchedHandle = process.SafeHandle;
                    observer = Process.GetProcessById(process.Id);
                    _ = observer.Handle;
                    return process;
                });
            if (callerCancels)
            {
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            else
            {
                var error = await Assert.ThrowsAsync<TimeoutException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Contains("notification process exceeded", error.Message);
            }

            Assert.NotNull(observer);
            Assert.True(observer.HasExited);
            Assert.NotNull(launchedHandle);
            Assert.True(launchedHandle.IsClosed);
        }
        finally
        {
            using (observer)
                if (observer is { HasExited: false })
                    observer.Kill();
        }
    }

    [Fact]
    public async Task NonzeroChildExitIsReported()
    {
        var info = OperatingSystem.IsWindows()
            ? new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c exit 7")
            : new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", "exit 7" } };
        info.CreateNoWindow = true;
        info.UseShellExecute = false;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            NotificationService.RunProcessAsync(info, TimeSpan.FromSeconds(5), default));
        Assert.Contains("code 7", error.Message);
    }
}
