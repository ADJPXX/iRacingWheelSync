using System.Diagnostics;
using System.Text;

namespace iRacingWheelSync.Tests;

public sealed class ProcessRecoveryTests
{
    // The test assembly doubles as a worker so relaunching it uses the same ProfileStore binary.
    // It receives a private test directory and pauses only once the first file is on disk.
    public static int Main(string[] args)
    {
        if (args.Length != 2 || args[0] != "--interrupt-profile") return 2;
        var store = new ProfileStore(args[1])
        {
            AfterYamlFlush = () =>
            {
                Console.WriteLine($"yaml-flushed {Environment.ProcessId}");
                Console.Out.Flush();
                Thread.Sleep(TimeSpan.FromSeconds(30));
            }
        };
        var result = store.Synchronize((_, _) => new(SyncResult.Updated, "yaml-2"u8.ToArray(), "cfg-2"u8.ToArray()),
            () => false, default);
        return result == SyncResult.Updated ? 0 : 1;
    }

    [Fact]
    public async Task KillingTheOwnerBetweenFlushesReleasesBothLocksAndNextProcessCycleFinishesThePair()
    {
        var directory = Directory.CreateTempSubdirectory("wheel-crash-");
        try
        {
            var yaml = Path.Combine(directory.FullName, "joyCalib.yaml");
            var cfg = Path.Combine(directory.FullName, "controls.cfg");
            File.WriteAllText(yaml, "yaml-1", new UTF8Encoding(false));
            File.WriteAllText(cfg, "cfg-1", new UTF8Encoding(false));
            var info = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true
            };
            info.ArgumentList.Add("exec");
            info.ArgumentList.Add(typeof(ProcessRecoveryTests).Assembly.Location);
            info.ArgumentList.Add("--interrupt-profile");
            info.ArgumentList.Add(directory.FullName);
            using var child = Process.Start(info)!;
            var store = new ProfileStore(directory.FullName);
            SyncResult Recover() => store.Synchronize((_, _) => throw new InvalidOperationException("Expected pending journal"),
                () => false, default);
            try
            {
                Assert.Equal($"yaml-flushed {child.Id}", await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20)));
                Assert.Equal(SyncResult.Busy, Recover());
            }
            finally
            {
                if (!child.HasExited) child.Kill();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            Assert.Equal("yaml-2", await ReadAfterTerminationAsync(yaml));
            Assert.Equal("cfg-1", await ReadAfterTerminationAsync(cfg));
            Assert.Equal(SyncResult.Updated, Recover());
            Assert.Equal("yaml-2", File.ReadAllText(yaml));
            Assert.Equal("cfg-2", File.ReadAllText(cfg));
            Assert.Equal(2, directory.GetFiles().Length);
        }
        finally
        {
            // A terminated Windows process can signal exit before file-system filters release its files.
            await RetrySharingViolation(() => { directory.Delete(recursive: true); return true; });
        }
    }

    private static Task<string> ReadAfterTerminationAsync(string path) =>
        RetrySharingViolation(() => File.ReadAllText(path));

    private static async Task<T> RetrySharingViolation<T>(Func<T> action)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try { return action(); }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33 && elapsed.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(20);
            }
        }
    }
}
