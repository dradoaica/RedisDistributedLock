using Microsoft.Extensions.Logging;
using System;
using System.Threading;

namespace RedisDistributedLock;

internal static class LockLostSignal
{
    /// <summary>
    ///     Cancels <paramref name="lockLost" />. Its callbacks are the holder's code, which runs right here: one that
    ///     throws must neither keep the renewal going nor keep the handle from being disposed of, so its exception is only
    ///     logged.
    /// </summary>
    public static void Signal(CancellationTokenSource lockLost, ILogger logger, LockMetrics metrics, string lockId)
    {
        if (lockLost.IsCancellationRequested)
        {
            return;
        }

        metrics.RecordLoss();
        try
        {
            lockLost.Cancel();
        }
        catch (AggregateException ex)
        {
            Log.LockLostCallbackFailed(logger, ex, lockId);
        }
    }
}
