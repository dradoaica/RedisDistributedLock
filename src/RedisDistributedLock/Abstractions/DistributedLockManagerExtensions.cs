using System;
using System.Threading;
using System.Threading.Tasks;

namespace RedisDistributedLock.Abstractions;

// Public API: consumers call these, which nothing in this solution does
// ReSharper disable UnusedMember.Global
/// <summary>Shorthands for <see cref="IDistributedLockManager" />.</summary>
public static class DistributedLockManagerExtensions
{
    /// <summary>
    ///     Try create a renewable lock handle specified by lockId, renewed every half of the lock period with the default
    ///     <see cref="RenewableLockOptions" />.
    /// </summary>
    /// <returns>Null if can't acquire the lock. This is common if somebody else holds it.</returns>
    /// <remarks>Dispose of the handle to stop the renewal and release the lock.</remarks>
    public static Task<IRenewableDistributedLockHandle?> TryCreateRenewableLockHandleAsync(
        this IDistributedLockManager lockManager,
        string lockId,
        TimeSpan lockPeriod,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(lockManager);
        return lockManager.TryCreateRenewableLockHandleAsync(lockId, lockPeriod, null, cancellationToken);
    }

    /// <summary>Whether the lock specified by lockId is held by anyone, as far as the reachable instances tell.</summary>
    /// <remarks>For diagnostics: the answer can be out of date by the time it arrives.</remarks>
    public static async Task<bool> IsLockedAsync(
        this IDistributedLockManager lockManager,
        string lockId,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(lockManager);
        return await lockManager.GetLockTimeToLiveAsync(lockId, cancellationToken).ConfigureAwait(false) != null;
    }
}
