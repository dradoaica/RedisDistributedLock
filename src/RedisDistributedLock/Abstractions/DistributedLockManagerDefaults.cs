using System;
using System.Threading;
using System.Threading.Tasks;

namespace RedisDistributedLock.Abstractions;

/// <summary>The default implementations of the members that were added to <see cref="IDistributedLockManager" />.</summary>
internal static class DistributedLockManagerDefaults
{
    private static readonly TimeSpan FirstDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>The longest wait between two attempts, so that a lock that expires is noticed soon after.</summary>
    private static readonly TimeSpan MaximumDelay = TimeSpan.FromSeconds(1);

    internal static void ValidateWaitTimeout(TimeSpan waitTimeout, string paramName)
    {
        if (waitTimeout < TimeSpan.Zero && waitTimeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(
                paramName,
                "The wait timeout must not be negative, except for Timeout.InfiniteTimeSpan."
            );
        }
    }

    /// <summary>The delay before the next attempt: doubling, randomized, and never past the deadline.</summary>
    internal static TimeSpan NextDelay(ref TimeSpan delay, TimeSpan? remaining)
    {
        var next = TimeSpan.FromTicks(Random.Shared.NextInt64(delay.Ticks / 2, delay.Ticks + 1));
        delay = delay * 2 < MaximumDelay ? delay * 2 : MaximumDelay;
        return remaining < next ? remaining.Value : next;
    }

    internal static TimeSpan InitialDelay(TimeSpan retryDelay) =>
        retryDelay > FirstDelay ? retryDelay < MaximumDelay ? retryDelay : MaximumDelay : FirstDelay;

    public static async Task<T?> WaitAsync<T>(
        Func<Task<T?>> tryAcquire,
        TimeSpan waitTimeout,
        CancellationToken cancellationToken
    )
        where T : class
    {
        ValidateWaitTimeout(waitTimeout, nameof(waitTimeout));
        var started = TimeProvider.System.GetTimestamp();
        var delay = FirstDelay;
        while (true)
        {
            var acquired = await tryAcquire().ConfigureAwait(false);
            if (acquired != null)
            {
                return acquired;
            }

            TimeSpan? remaining = waitTimeout == Timeout.InfiniteTimeSpan ? null
                : waitTimeout - TimeProvider.System.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                return null;
            }

            await Task.Delay(NextDelay(ref delay, remaining), cancellationToken).ConfigureAwait(false);
        }
    }

    public static Task<IRenewableDistributedLockHandle?> TryCreateRenewableLockHandleAsync(
        IDistributedLockManager lockManager,
        string lockId,
        TimeSpan lockPeriod,
        RenewableLockOptions options,
        CancellationToken cancellationToken
    )
    {
        var preExecuteCheck = options.PreExecuteCheck;
        return WaitAsync(
            () => lockManager.TryCreateRenewableLockHandleAsync(
                lockId,
                lockPeriod,
                options.LeasePeriod ?? lockPeriod,
                options.RetryStrategy,
                preExecuteCheck == null ? null : () =>
                    preExecuteCheck(CancellationToken.None).AsTask().GetAwaiter().GetResult(),
                cancellationToken
            ),
            options.WaitTimeout,
            cancellationToken
        );
    }
}
