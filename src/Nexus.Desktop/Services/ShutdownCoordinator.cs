namespace Nexus.Desktop.Services;

/// <summary>
/// Serialized, idempotent shutdown coordinator ensuring bounded runtime disposal,
/// tray cleanup, and single-instance release without Dispatcher deadlocks.
/// </summary>
public sealed class ShutdownCoordinator
{
    private readonly Func<Task> _shutdownRuntimeAsync;
    private readonly Action _disposeUiAndOwnership;
    private int _started;

    public ShutdownCoordinator(
        Func<Task> shutdownRuntimeAsync,
        Action disposeUiAndOwnership)
    {
        _shutdownRuntimeAsync = shutdownRuntimeAsync;
        _disposeUiAndOwnership = disposeUiAndOwnership;
    }

    public bool IsShuttingDown => Volatile.Read(ref _started) == 1;

    public async Task ExecuteAsync(TimeSpan? timeout = null)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        var deadline = timeout ?? TimeSpan.FromSeconds(5);
        try
        {
            var task = Task.Run(_shutdownRuntimeAsync);
            await Task.WhenAny(task, Task.Delay(deadline));
        }
        catch
        {
            // Best-effort bounded shutdown.
        }
        finally
        {
            try { _disposeUiAndOwnership(); } catch { }
        }
    }

    /// <summary>
    /// Safe synchronous wrapper for Windows SessionEnding (logout/shutdown) that avoids
    /// WPF Dispatcher deadlocks by executing async runtime teardown on a thread-pool thread.
    /// </summary>
    public void ExecuteForSessionEnding()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        try
        {
            var task = Task.Run(_shutdownRuntimeAsync);
            task.Wait(TimeSpan.FromSeconds(4));
        }
        catch
        {
            // Best-effort bounded shutdown.
        }
        finally
        {
            try { _disposeUiAndOwnership(); } catch { }
        }
    }
}
