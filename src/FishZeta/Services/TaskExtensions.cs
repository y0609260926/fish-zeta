using Microsoft.Extensions.Logging;

namespace FishZeta.Services;

internal static class TaskExtensions
{
    public static void SafeFireAndForget(this Task task, ILogger? logger = null, string? operationName = null)
    {
        if (task.IsCompletedSuccessfully)
            return;

        _ = task.ContinueWith(
            static (t, state) =>
            {
                var ex = t.Exception?.GetBaseException();
                if (ex is null || ex is OperationCanceledException)
                    return;

                var (log, op) = ((ILogger? Logger, string? OperationName))state!;
                if (log is not null)
                    LogMessages.LogBackgroundTaskFailed(log, ex, op ?? "Unknown");
            },
            (logger, operationName),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
