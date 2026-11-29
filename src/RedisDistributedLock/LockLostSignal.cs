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
    public static void Signal(CancellationTokenSource lockLost, ILogger logger, string lockId)
    {
        try
        {
            lockLost.Cancel();
        }
        catch (AggregateException ex)
        {
            logger.LogWarning(
                ex,
                "A callback registered on LockLost of the distributed lock '{LockId}' threw.",
                lockId
            );
        }
    }
}
