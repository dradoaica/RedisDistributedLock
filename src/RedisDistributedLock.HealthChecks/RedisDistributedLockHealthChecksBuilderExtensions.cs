using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using RedisDistributedLock.Abstractions;
using System;
using System.Collections.Generic;

namespace RedisDistributedLock.HealthChecks;

// Public API: consumers call it and chain calls on the returned builder, which nothing in this solution does
// ReSharper disable UnusedType.Global, UnusedMethodReturnValue.Global
/// <summary>Adds the health check of a lock manager to a health checks builder.</summary>
public static class RedisDistributedLockHealthChecksBuilderExtensions
{
    /// <summary>
    ///     Adds a health check of the lock manager registered by <c>AddRedisDistributedLock</c>, or by
    ///     <c>AddKeyedRedisDistributedLock</c> with <paramref name="lockManagerName" />. It is healthy when every Redis master
    ///     answers, degraded when only a majority does, and <paramref name="failureStatus" /> when fewer do, because no lock
    ///     can then be acquired.
    /// </summary>
    /// <param name="builder">The health checks builder.</param>
    /// <param name="name">The name of the health check.</param>
    /// <param name="failureStatus">The status when locks can't be acquired; null for <see cref="HealthStatus.Unhealthy" />.</param>
    /// <param name="tags">Tags to filter the health check by, e.g. <c>ready</c>.</param>
    /// <param name="timeout">How long the check may take; null for no limit beyond the masters' own timeout.</param>
    /// <param name="lockManagerName">The name of a keyed lock manager; null for the unkeyed one.</param>
    public static IHealthChecksBuilder AddRedisDistributedLock(
        this IHealthChecksBuilder builder,
        string name = "redis-distributed-lock",
        HealthStatus? failureStatus = null,
        IEnumerable<string>? tags = null,
        TimeSpan? timeout = null,
        string? lockManagerName = null
    )
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Add(
            new HealthCheckRegistration(
                name,
                serviceProvider =>
                    new RedisDistributedLockHealthCheck(() => GetLockManager(serviceProvider, lockManagerName)),
                failureStatus,
                tags,
                timeout
            )
        );
    }

    private static RedisDistributedLockManager GetLockManager(IServiceProvider serviceProvider, string? name)
    {
        var lockManager = name == null ? serviceProvider.GetRequiredService<IDistributedLockManager>()
            : serviceProvider.GetRequiredKeyedService<IDistributedLockManager>(name);
        return lockManager as RedisDistributedLockManager ??
               throw new InvalidOperationException(
                   $"The registered {nameof(IDistributedLockManager)} is a {lockManager.GetType().Name}, not a {nameof(RedisDistributedLockManager)}."
               );
    }
}
