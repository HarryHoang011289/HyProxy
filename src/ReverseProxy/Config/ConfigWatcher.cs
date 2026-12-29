namespace ReverseProxy.Config;

/// <summary>Polls local files or a shared directory. Slow network I/O never runs on a request thread.</summary>
internal static class ConfigWatcher
{
    public static async Task RunAsync(Action check, CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        try
        {
            while (await timer.WaitForNextTickAsync(stopping))
            {
                check();
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // Stopping.
        }
    }
}
