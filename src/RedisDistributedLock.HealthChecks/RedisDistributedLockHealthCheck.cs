using Microsoft.Extensions.Diagnostics.HealthChecks;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RedisDistributedLock.HealthChecks;

/// <summary>
///     Healthy when every Redis master answers, degraded when only a majority does (locks still work, but one more
///     failure stops them), and failing when fewer do.
/// </summary>
/// <param name="getLockManager">
///     Finds the lock manager when the check runs, so that one that can't be found fails this
///     check rather than the whole health report.
/// </param>
internal sealed class RedisDistributedLockHealthCheck(Func<RedisDistributedLockManager> getLockManager) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default
    )
    {
        var status = await getLockManager().GetMastersStatusAsync(cancellationToken).ConfigureAwait(false);
        var data = new Dictionary<string, object>
        {
            ["quorum"] = status.Quorum,
            ["reachable"] = status.ReachableCount,
            ["masters"] = status.Masters.Count,
        };
        foreach (var master in status.Masters)
        {
            data[master.Name] = master.RoundTripTime is { } roundTripTime ? $"{roundTripTime.TotalMilliseconds:0.#} ms"
                : "unreachable";
        }

        var unreachable = string.Join(", ", status.Masters.Where(master => !master.IsReachable).Select(m => m.Name));
        if (!status.HasQuorum)
        {
            return new HealthCheckResult(
                context.Registration.FailureStatus,
                $"Only {status.ReachableCount} of {status.Masters.Count} Redis masters can be reached, fewer than the {status.Quorum} needed to acquire a lock. Unreachable: {unreachable}.",
                data: data
            );
        }

        return status.ReachableCount < status.Masters.Count ? HealthCheckResult.Degraded(
            $"{status.ReachableCount} of {status.Masters.Count} Redis masters can be reached; locks still work. Unreachable: {unreachable}.",
            data: data
        ) : HealthCheckResult.Healthy($"All {status.Masters.Count} Redis masters can be reached.", data);
    }
}
