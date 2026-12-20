using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace RedisDistributedLock;

/// <summary>The lock operations on a single Redis master. Implementations throw when the master can't be reached.</summary>
internal interface IRedisInstance
{
    /// <summary>A name for logging. Must not contain credentials.</summary>
    string Name { get; }

    /// <summary>
    ///     The identities of the servers behind this instance, which stay the same however the server is addressed. Two
    ///     instances that share one are the same master, which must not get two votes. Empty if the server doesn't tell.
    /// </summary>
    Task<IReadOnlyCollection<string>> GetServerIdsAsync();

    /// <returns>True if the key was set, false if it already exists.</returns>
    Task<bool> TryAcquireAsync(string key, byte[] value, TimeSpan ttl);

    /// <summary>Sets the key, if it doesn't exist, and then increments the fencing counter, atomically.</summary>
    /// <returns>The incremented fencing counter if the key was set, 0 if it already exists.</returns>
    Task<long> TryAcquireWithFencingTokenAsync(string key, string fencingKey, byte[] value, TimeSpan ttl);

    /// <summary>Raises the fencing counter to the token, unless it is already at least that high.</summary>
    /// <returns>True.</returns>
    Task<bool> RaiseFencingCounterAsync(string fencingKey, long token);

    /// <returns>True if the key was extended, false if it no longer exists or holds another value.</returns>
    Task<bool> TryExtendAsync(string key, byte[] value, TimeSpan ttl);

    /// <summary>Deletes the key if it holds the value.</summary>
    /// <param name="key">The lock key.</param>
    /// <param name="value">The value the key must hold.</param>
    /// <param name="notifyWaiters">Whether to let those waiting for the key know, if it was deleted.</param>
    /// <returns>True if the key was deleted or didn't exist, false if it holds another value.</returns>
    Task<bool> TryReleaseAsync(string key, byte[] value, bool notifyWaiters);

    /// <returns>How long the key still lives, or null if it doesn't exist.</returns>
    Task<TimeSpan?> GetTimeToLiveAsync(string key);

    /// <returns>The round-trip time.</returns>
    Task<TimeSpan> PingAsync();

    /// <summary>Calls <paramref name="onReleased" /> whenever the key is released, until the result is disposed of.</summary>
    Task<IAsyncDisposable> SubscribeToReleasesAsync(string key, Action onReleased);
}
