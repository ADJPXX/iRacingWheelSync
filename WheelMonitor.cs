namespace iRacingWheelSync;

internal sealed class WheelMonitor(Func<CancellationToken, PollResult> poll, Action<string> log,
    Func<string, CancellationToken, Task> notify, Func<TimeSpan, CancellationToken, Task> delay)
{
    internal async Task RunAsync(CancellationToken token)
    {
        string? previous = null;
        var seconds = 3;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await delay(TimeSpan.FromSeconds(seconds), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                string message;
                bool sendToast;
                bool retry;
                try
                {
                    var state = poll(token);
                    message = Describe(state);
                    sendToast = state.Result is SyncResult.Equal or SyncResult.Updated;
                    retry = state.Result == SyncResult.Busy;
                }
                catch (Exception error) when (error is not (OutOfMemoryException or AccessViolationException))
                {
                    token.ThrowIfCancellationRequested();
                    message = $"Synchronization failed ({error.GetType().Name}): {error.Message}";
                    sendToast = true;
                    retry = true;
                }
                seconds = retry ? Math.Min(30, seconds * 2) : 3;
                if (message == previous)
                    continue;
                previous = message;
                log(message);
                try { Console.WriteLine(message); }
                catch (IOException) { /* A console redirected to a closed pipe is optional. */ }
                if (sendToast)
                    await notify(message, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The polling delay and notification worker both observe shutdown.
        }
    }

    private static string Describe(PollResult state)
    {
        var message = state.Result switch
        {
            SyncResult.Running => "iRacing is running. Close the UI and simulator to synchronize.",
            SyncResult.MissingFiles => "iRacing configuration files were not found.",
            SyncResult.NoWheel => "No attached controller matches the calibration.",
            SyncResult.Ambiguous => "Ambiguous controller identifiers. Check the attached devices and calibration.",
            SyncResult.InvalidConfiguration => "The calibration file or device identifiers are invalid.",
            SyncResult.InconsistentControls => "Cannot verify the wheel bindings in controls.cfg. Check the file format and device bindings in iRacing.",
            SyncResult.Equal => "The wheel GUID is present in both profile files.",
            SyncResult.Updated => "Wheel profile update committed to disk.",
            SyncResult.Busy => "The profile is in use. Synchronization will retry.",
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        };
        return state.Configured is Guid configured && state.Connected is Guid connected
            ? $"{message} Configured: {configured:B}. Connected: {connected:B}." : message;
    }
}
