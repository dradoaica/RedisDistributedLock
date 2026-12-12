using System;
using System.Threading;
using System.Threading.Tasks;

namespace RedisDistributedLock.Abstractions;

/// <summary>
///     A lock acquired through <see cref="IDistributedLockManager" />. It is a lease: it can only be assumed to be
///     held until it expires, unless it is renewed. Disposing of it releases it, so <c>await using</c> works on a lock
///     that <see cref="IDistributedLockManager.TryLockAsync(string, TimeSpan, CancellationToken)" /> returned.
/// </summary>
public interface IDistributedLock : IAsyncDisposable
{
    /// <summary>The Lock identity, as passed when acquiring the lock.</summary>
    string LockId { get; }

    /// <summary>The key that holds the lock in the underlying store: the lock id with the configured prefix.</summary>
    string Key { get; }

    /// <summary>How long the lock can still be assumed to be held, unless it is renewed. Zero once it expired or was released.</summary>
    TimeSpan RemainingValidity { get; }

    /// <summary>Whether the lock can still be assumed to be held.</summary>
    bool IsValid { get; }

    /// <summary>
    ///     A number that is greater for each later acquisition of the same lock id, to pass to the protected resource so
    ///     that it can reject a holder whose lock was lost in the meantime (a fencing token). Null unless the lock manager was
    ///     configured to issue them.
    /// </summary>
    long? FencingToken => null;

    /// <summary>
    ///     Releases the lock, unless it was already released. Implementations that predate this member don't release
    ///     anything here.
    /// </summary>
    ValueTask IAsyncDisposable.DisposeAsync() => ValueTask.CompletedTask;
}
