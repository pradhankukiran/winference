using Winference.App.Diagnostics;

namespace Winference.App.Services;

/// <summary>
/// Runs a task whose result nobody awaits, such as work started from a property setter.
/// The error is reported instead of becoming an unobserved task exception.
/// </summary>
public static class FireAndForget
{
    public static void Observe(Task task, Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        _ = ObserveCoreAsync(task, onError);
    }

    private static async Task ObserveCoreAsync(Task task, Action<Exception>? onError)
    {
        try { await task; }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (onError is null) AppDiagnostics.WriteException("task.unobserved", error);
            else onError(error);
        }
    }
}
