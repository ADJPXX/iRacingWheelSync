using System.Security;
using System.Text;

namespace iRacingWheelSync;

public static class LogService
{
    private const string FileName = "iRacingWheelSyncLog.log";
    private static readonly string Primary = Path.Combine(AppContext.BaseDirectory, FileName);
    private static readonly string LocalData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string? Fallback = string.IsNullOrEmpty(LocalData) ? null : Path.Combine(LocalData, "iRacingWheelSync", FileName);
    private static readonly object Gate = new();
    private static readonly Encoding LogEncoding = new UTF8Encoding(false);

    public static void AddLog(string log) => Write(Primary, Fallback, log, Console.Error);

    public static void CheckLogFile() => Write(Primary, Fallback, null, Console.Error);

    internal static void Write(string primary, string? fallback, string? message, TextWriter errors)
    {
        lock (Gate)
        {
            try
            {
                Append(primary, message);
                return;
            }
            catch (Exception primaryError) when (IsFileError(primaryError))
            {
                var failure = $"Primary log unavailable ({primary}): {primaryError.Message}";
                if (fallback != null)
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(fallback)!);
                        Append(fallback, $"{failure} | {message}");
                        return;
                    }
                    catch (Exception fallbackError) when (IsFileError(fallbackError))
                    {
                        failure += $" | Fallback log unavailable ({fallback}): {fallbackError.Message}";
                    }
                }

                try
                {
                    errors.WriteLine($"{failure} | {message}");
                }
                catch (Exception error) when (IsFileError(error) || error is ObjectDisposedException)
                {
                    // A WinExe can also lack a writable stderr. Diagnostics must not abort a sync.
                }
            }
        }
    }

    private static void Append(string path, string? message)
    {
        using var stream = OpenForAppend(path);
        if (message != null)
        {
            using var writer = new StreamWriter(stream, LogEncoding);
            writer.WriteLine($"[ {DateTime.Now:G} ] {message}");
        }
    }

    private static FileStream OpenForAppend(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            }
            catch (IOException error) when (attempt < 3 && (error.HResult & 0xffff) is 32 or 33)
            {
                Thread.Sleep(10 << attempt);
            }
        }
    }

    private static bool IsFileError(Exception error) =>
        error is IOException or UnauthorizedAccessException or SecurityException;
}
