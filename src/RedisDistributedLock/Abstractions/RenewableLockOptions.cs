using System;
using System.Threading;
using System.Threading.Tasks;

namespace RedisDistributedLock.Abstractions;

/// <summary>
///     How a renewable lock is acquired and renewed, for
///     <see
///         cref="IDistributedLockManager.TryCreateRenewableLockHandleAsync(string, TimeSpan, RenewableLockOptions?, CancellationToken)" />
///     . Every option has a default.
/// </summary>
// Settable rather than init-only, so that callers can fill in the options step by step, e.g. conditionally
// ReSharper disable PropertyCanBeMadeInitOnly.Global
public sealed class RenewableLockOptions
{
    /// <summary>
    ///     The lease is renewed every half of this period. It must not be longer than the lock period, so that a renewal
    ///     that fails can be retried before the lock expires. Defaults to the lock period.
    /// </summary>
    public TimeSpan? LeasePeriod { get; set; }

    /// <summary>How failed renewals are retried. Defaults to <see cref="RenewalRetryStrategy.ExponentialBackoff" />.</summary>
    public RenewalRetryStrategy RetryStrategy { get; set; } = RenewalRetryStrategy.ExponentialBackoff;

    /// <summary>
    ///     Called before each renewal, with a token that is canceled when the handle is disposed of. Returning false
    ///     stops the renewal and cancels <see cref="IRenewableDistributedLockHandle.LockLost" />, because the lock then
    ///     expires; it is left to expire rather than released, which gives the holder the rest of the lock period to stop. A
    ///     check that throws doesn't stop the renewal.
    /// </summary>
    public Func<CancellationToken, ValueTask<bool>>? PreExecuteCheck { get; set; }

    /// <summary>
    ///     How long to wait for the lock while someone else holds it. Zero (the default) tries only briefly, as
    ///     <see cref="IDistributedLockManager.TryLockAsync(string, TimeSpan, CancellationToken)" /> does;
    ///     <see cref="Timeout.InfiniteTimeSpan" /> waits until the lock is acquired or the cancellation token is canceled.
    /// </summary>
    public TimeSpan WaitTimeout { get; set; } = TimeSpan.Zero;
}
// ReSharper restore PropertyCanBeMadeInitOnly.Global
