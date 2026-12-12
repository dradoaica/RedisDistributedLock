using Microsoft.Extensions.Logging;
using System;

namespace RedisDistributedLock;

/// <summary>The log messages, generated at compile time so that a disabled level costs next to nothing.</summary>
internal static partial class Log
{
    [LoggerMessage(1, LogLevel.Warning, "Failed to release the distributed lock '{LockId}'.")]
    public static partial void ReleaseFailed(ILogger logger, Exception exception, string lockId);

    [LoggerMessage(2, LogLevel.Warning, "The distributed lock '{LockId}' was lost.")]
    public static partial void LockLost(ILogger logger, string lockId);

    [LoggerMessage(3, LogLevel.Warning, "Failed to connect to Redis instance {Instance}; it counts as unreachable.")]
    public static partial void ConnectFailed(ILogger logger, Exception exception, string instance);

    [LoggerMessage(4, LogLevel.Debug, "Redis instance {Instance} didn't answer within {Timeout} ms.")]
    public static partial void InstanceTimedOut(ILogger logger, string instance, double timeout);

    [LoggerMessage(5, LogLevel.Debug, "Redis instance {Instance} failed.")]
    public static partial void InstanceFailed(ILogger logger, Exception exception, string instance);

    [LoggerMessage(
        6,
        LogLevel.Warning,
        "Redis instance {Instance} doesn't report its run id, so it can't be checked that it is configured only once."
    )]
    public static partial void RunIdUnknown(ILogger logger, string instance);

    [LoggerMessage(7, LogLevel.Debug, "Failed to acquire the distributed lock '{LockId}'.")]
    public static partial void AcquireFailed(ILogger logger, string lockId);

    [LoggerMessage(
        8,
        LogLevel.Warning,
        "Failed to release the distributed lock '{LockId}' on a majority of the Redis instances; it's left to expire."
    )]
    public static partial void ReleaseQuorumFailed(ILogger logger, string lockId);

    [LoggerMessage(9, LogLevel.Warning, "The distributed lock '{LockId}' expired before it could be renewed.")]
    public static partial void ExpiredBeforeRenewal(ILogger logger, string lockId);

    [LoggerMessage(10, LogLevel.Warning, "A callback registered on LockLost of the distributed lock '{LockId}' threw.")]
    public static partial void LockLostCallbackFailed(ILogger logger, Exception exception, string lockId);

    [LoggerMessage(
        11,
        LogLevel.Warning,
        "The pre-execute check of the distributed lock '{LockId}' threw; renewing anyway."
    )]
    public static partial void PreExecuteCheckFailed(ILogger logger, Exception exception, string lockId);
}
