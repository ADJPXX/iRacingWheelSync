using System.ComponentModel;
using System.Diagnostics;
using System.Security;
using System.Xml;

namespace iRacingWheelSync;

public static class NotificationService
{
    private const string MessageVariable = "IRACING_WHEEL_SYNC_TOAST";
    private const string ToastScript = """
        $ErrorActionPreference = 'Stop'
        [Windows.UI.Notifications.ToastNotificationManager, Windows.UI, ContentType = WindowsRuntime] | Out-Null
        $template = [Windows.UI.Notifications.ToastNotificationManager]::GetTemplateContent([Windows.UI.Notifications.ToastTemplateType]::ToastText01)
        $node = $template.CreateTextNode($env:IRACING_WHEEL_SYNC_TOAST)
        $template.GetElementsByTagName('text')[0].AppendChild($node) | Out-Null
        $toast = [Windows.UI.Notifications.ToastNotification]::new($template)
        [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier('iRacingWheelSync').Show($toast)
        """;

    public static void Send(string msg) => SendAsync(msg, CancellationToken.None).GetAwaiter().GetResult();

    public static Task SendAsync(string message, CancellationToken cancellationToken) =>
        SendAsync(message, cancellationToken,
            (startInfo, token) => RunProcessAsync(startInfo, TimeSpan.FromSeconds(5), token), LogService.AddLog);

    internal static async Task SendAsync(string? message, CancellationToken token,
        Func<ProcessStartInfo, CancellationToken, Task> deliver, Action<string> log)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(message))
            return;

        try
        {
            XmlConvert.VerifyXmlChars(message);
            var info = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                UseShellExecute = false,
                CreateNoWindow = true
            };
            info.ArgumentList.Add("-NoProfile");
            info.ArgumentList.Add("-NonInteractive");
            info.ArgumentList.Add("-Command");
            info.ArgumentList.Add(ToastScript);
            info.Environment[MessageVariable] = message;
            await deliver(info, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException
                                     or SecurityException or TimeoutException or InvalidOperationException or XmlException)
        {
            log($"Notification failed: {error.Message}");
            token.ThrowIfCancellationRequested();
        }
    }

    internal static async Task RunProcessAsync(ProcessStartInfo startInfo, TimeSpan timeout, CancellationToken token,
        Func<ProcessStartInfo, Process?>? start = null)
    {
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        start ??= Process.Start;
        using var process = start(startInfo)
            ?? throw new InvalidOperationException("Could not start the notification process.");

        var exited = false;
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            exited = true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("The notification process exceeded its time limit.");
        }
        finally
        {
            if (!exited)
                await StopProcessAsync(process).ConfigureAwait(false);
        }

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"The notification process exited with code {process.ExitCode}.");
    }

    private static async Task StopProcessAsync(Process process)
    {
        try
        {
            process.Kill();
        }
        catch (Exception error) when ((error is InvalidOperationException or Win32Exception) && process.HasExited)
        {
            // It exited between the deadline and Kill.
        }

        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await process.WaitForExitAsync(cleanup.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("The notification process did not exit after termination was requested.");
        }
    }
}
