using System.Diagnostics;

namespace KoraKagaz;

/// <summary>
/// Safe execution helpers for bridging synchronous WPF event callbacks to <c>async Task</c> workflows
/// without creating unguarded async-void methods or unobserved task exceptions.
/// </summary>
public static class AsyncSafe
{
    /// <summary>
    /// Invokes an asynchronous workflow from a synchronous event callback. Catches both synchronous
    /// pre-await exceptions and asynchronous faults, logs them to <see cref="AppLogger"/>, and
    /// forwards them to an optional non-blocking UI handler.
    /// </summary>
    public static void FireAndForget(
        Func<Task> work,
        string category,
        string operation,
        Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(work);
        _ = RunObservedAsync(work, category, operation, onError);
    }

    internal static async Task RunObservedAsync(
        Func<Task> work,
        string category,
        string operation,
        Action<Exception>? onError = null)
    {
        try
        {
            await work();
        }
        catch (OperationCanceledException)
        {
            // Expected cancellation path — do not log as an error.
        }
        catch (ObjectDisposedException ex)
        {
            AppLogger.Warn(category, $"{operation} skipped (object disposed)", ex.Message);
        }
        catch (Exception ex)
        {
            AppLogger.Error(category, $"{operation} failed", ex);
            if (onError is not null)
            {
                try
                {
                    onError(ex);
                }
                catch (Exception cbEx)
                {
                    Debug.WriteLine($"[AsyncSafe] Error callback failed for '{operation}': {cbEx.Message}");
                }
            }
        }
    }
}
