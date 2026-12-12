using System;
using System.Collections.Generic;
using System.Linq;

namespace RedisDistributedLock;

/// <summary>
///     Whether the Redis masters of a lock manager can be reached, from
///     <see cref="RedisDistributedLockManager.GetMastersStatusAsync" />.
/// </summary>
/// <param name="quorum">How many masters must grant a lock: a majority of them.</param>
/// <param name="masters">Each master.</param>
public sealed class RedisMastersStatus(int quorum, IReadOnlyList<RedisMasterStatus> masters)
{
    /// <summary>How many masters must grant a lock: a majority of them.</summary>
    public int Quorum { get; } = quorum;

    /// <summary>Each master, in the order they were configured.</summary>
    public IReadOnlyList<RedisMasterStatus> Masters { get; } = masters;

    /// <summary>How many masters answered.</summary>
    public int ReachableCount => Masters.Count(master => master.IsReachable);

    /// <summary>Whether enough masters answered for locks to be acquired.</summary>
    public bool HasQuorum => ReachableCount >= Quorum;
}

/// <summary>Whether one Redis master can be reached.</summary>
/// <param name="name">The master's endpoints.</param>
/// <param name="roundTripTime">How long it took to answer; null if it didn't answer in time.</param>
public sealed class RedisMasterStatus(string name, TimeSpan? roundTripTime)
{
    /// <summary>The master's endpoints, without credentials.</summary>
    public string Name { get; } = name;

    /// <summary>How long it took to answer; null if it didn't answer in time.</summary>
    public TimeSpan? RoundTripTime { get; } = roundTripTime;

    /// <summary>Whether it answered in time.</summary>
    public bool IsReachable => RoundTripTime != null;
}
