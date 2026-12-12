using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Options;
using RedisDistributedLock.Abstractions;
using RedisDistributedLock.HealthChecks;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace RedisDistributedLock.UnitTests;

public class ObservabilityTests
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(30);

    private static CancellationToken TestCancelled => TestContext.Current.CancellationToken;

    private static IMeterFactory CreateMeterFactory() =>
        new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>();

    [Fact]
    public async Task Acquisitions_AreCountedByResult_AndTaggedWithTheManagerName()
    {
        var meterFactory = CreateMeterFactory();
        using var acquisitions = new MetricCollector<long>(
            meterFactory,
            "RedisDistributedLock",
            "redis_distributed_lock.acquisitions"
        );
        using var duration = new MetricCollector<double>(
            meterFactory,
            "RedisDistributedLock",
            "redis_distributed_lock.acquisition.duration"
        );
        var (manager, _, _) = FakeTime.Create(meterFactory: meterFactory, name: "orders");

        Assert.NotNull(await manager.TryLockAsync("a", Period, TestCancelled));
        Assert.Null(await manager.TryLockAsync("a", Period, TestCancelled));

        var results = acquisitions.GetMeasurementSnapshot()
            .Select(measurement => measurement.Tags["redis_distributed_lock.result"])
            .ToArray();
        Assert.Equal(["acquired", "not_acquired",], results);
        Assert.All(
            acquisitions.GetMeasurementSnapshot(),
            measurement => Assert.Equal("orders", measurement.Tags["redis_distributed_lock.manager"])
        );
        Assert.Equal(2, duration.GetMeasurementSnapshot().Count);
    }

    [Fact]
    public async Task RenewalsAndLosses_AreCounted()
    {
        var meterFactory = CreateMeterFactory();
        using var renewals = new MetricCollector<long>(
            meterFactory,
            "RedisDistributedLock",
            "redis_distributed_lock.renewals"
        );
        using var losses = new MetricCollector<long>(
            meterFactory,
            "RedisDistributedLock",
            "redis_distributed_lock.losses"
        );
        var (manager, instances, time) = FakeTime.Create(meterFactory: meterFactory);
        var handle = await manager.TryCreateRenewableLockHandleAsync(
            "a",
            Period,
            new RenewableLockOptions
            {
                LeasePeriod = TimeSpan.FromSeconds(10),
            },
            TestCancelled
        );
        Assert.NotNull(handle);

        await time.AdvanceAsync(TimeSpan.FromSeconds(11));
        Assert.Equal(
            2,
            renewals.GetMeasurementSnapshot().Count(m => m.Tags["redis_distributed_lock.result"] is "extended")
        );

        Assert.All(instances, instance => instance.Clear());
        Assert.True(await time.AdvanceUntilAsync(() => handle.LockLost.IsCancellationRequested, Period));

        Assert.Contains(renewals.GetMeasurementSnapshot(), m => m.Tags["redis_distributed_lock.result"] is "lost");
        Assert.Equal(1, losses.GetMeasurementSnapshot().Sum(m => m.Value));
        await time.DisposeAsync(handle);
    }

    [Fact]
    public async Task Acquire_IsTraced()
    {
        var lockId = $"traced-{Guid.NewGuid():N}";
        var activities = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener();
        listener.ShouldListenTo = source => source.Name == "RedisDistributedLock";
        listener.Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded;
        listener.ActivityStopped = activity =>
        {
            if (Equals(activity.GetTagItem("redis_distributed_lock.lock_id"), lockId))
            {
                activities.Enqueue(activity);
            }
        };
        ActivitySource.AddActivityListener(listener);
        var (manager, _, _) = FakeTime.Create();

        var acquired = await manager.TryLockAsync(lockId, Period, TestCancelled);
        Assert.NotNull(acquired);
        await acquired.DisposeAsync();

        Assert.Equal(
            ["RedisDistributedLock.Acquire", "RedisDistributedLock.Release",],
            activities.Select(activity => activity.OperationName)
        );
        Assert.Equal("acquired", activities.First().GetTagItem("redis_distributed_lock.result"));
    }
}

public class RegistrationTests
{
    private static ServiceProvider Build(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        configure(services);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task AddRedisDistributedLock_WithTheServiceProvider_ConfiguresFromOtherServices()
    {
        await using var serviceProvider = Build(services =>
            {
                services.AddSingleton(new Prefix("from_services_"));
                services.AddRedisDistributedLock((options, provider) =>
                    {
                        options.RedisConnectionString = "redis1:6379";
                        options.LockPrefix = provider.GetRequiredService<Prefix>().Value;
                    }
                );
            }
        );

        Assert.Equal(
            "from_services_",
            serviceProvider.GetRequiredService<IOptions<RedisDistributedLockOptions>>().Value.LockPrefix
        );
        Assert.IsType<RedisDistributedLockManager>(serviceProvider.GetRequiredService<IDistributedLockManager>());
    }

    [Fact]
    public async Task AddKeyedRedisDistributedLock_RegistersAManagerPerName_WithItsOwnOptions()
    {
        await using var serviceProvider = Build(services =>
            {
                services.AddRedisDistributedLock("redis1:6379");
                services.AddKeyedRedisDistributedLock(
                    "orders",
                    options => options.RedisConnectionString = "redis2:6379"
                );
                services.AddKeyedRedisDistributedLock(
                    "billing",
                    (options, _) =>
                    {
                        options.RedisConnectionString = "redis3:6379";
                        options.LockPrefix = "billing_";
                    }
                );
            }
        );

        var unkeyed = serviceProvider.GetRequiredService<IDistributedLockManager>();
        var orders = serviceProvider.GetRequiredKeyedService<IDistributedLockManager>("orders");
        var billing = serviceProvider.GetRequiredKeyedService<IDistributedLockManager>("billing");

        Assert.Equal(
            3,
            new HashSet<IDistributedLockManager>
            {
                unkeyed,
                orders,
                billing,
            }.Count
        );
        Assert.Same(orders, serviceProvider.GetRequiredKeyedService<IDistributedLockManager>("orders"));
        var options = serviceProvider.GetRequiredService<IOptionsMonitor<RedisDistributedLockOptions>>();
        Assert.Equal("redis2:6379", options.Get("orders").RedisConnectionString);
        Assert.Equal("billing_", options.Get("billing").LockPrefix);
        Assert.Equal("lock_", options.Get("orders").LockPrefix);
    }

    [Fact]
    public async Task AddKeyedRedisDistributedLock_WithInvalidOptions_FailsWhenResolved()
    {
        await using var serviceProvider = Build(services =>
            services.AddKeyedRedisDistributedLock("orders", options => options.RetryCount = -1)
        );

        var exception = Assert.Throws<OptionsValidationException>(() =>
            serviceProvider.GetRequiredKeyedService<IDistributedLockManager>("orders")
        );
        Assert.Contains(nameof(RedisDistributedLockOptions.RetryCount), exception.Message);
    }

    [Fact]
    public async Task AddRedisDistributedLock_FromConfiguration_BindsTheOptions()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Locks:RedisConnectionStrings:0"] = "redis1:6379",
                    ["Locks:RedisConnectionStrings:1"] = "redis2:6379",
                    ["Locks:RedisConnectionStrings:2"] = "redis3:6379",
                    ["Locks:LockPrefix"] = "cfg_",
                    ["Locks:InstanceTimeout"] = "00:00:02",
                    ["Locks:RetryCount"] = "5",
                    ["Locks:EnableFencingTokens"] = "true",
                    ["Billing:RedisConnectionString"] = "redis4:6379",
                }
            )
            .Build();
        await using var serviceProvider = Build(services =>
            {
                services.AddRedisDistributedLock(configuration.GetSection("Locks"));
                services.AddKeyedRedisDistributedLock("billing", configuration.GetSection("Billing"));
            }
        );

        var options = serviceProvider.GetRequiredService<IOptionsMonitor<RedisDistributedLockOptions>>();
        var bound = options.CurrentValue;
        Assert.Equal(["redis1:6379", "redis2:6379", "redis3:6379",], bound.RedisConnectionStrings);
        Assert.Equal("cfg_", bound.LockPrefix);
        Assert.Equal(TimeSpan.FromSeconds(2), bound.InstanceTimeout);
        Assert.Equal(5, bound.RetryCount);
        Assert.True(bound.EnableFencingTokens);
        Assert.Equal("redis4:6379", options.Get("billing").RedisConnectionString);
        Assert.NotNull(serviceProvider.GetRequiredService<IDistributedLockManager>());
        Assert.NotNull(serviceProvider.GetRequiredKeyedService<IDistributedLockManager>("billing"));
    }

    [Theory]
    [InlineData(0, HealthStatus.Healthy)]
    [InlineData(1, HealthStatus.Degraded)]
    [InlineData(2, HealthStatus.Unhealthy)]
    public async Task HealthCheck_ReportsWhetherAMajorityOfTheMastersAnswer(int down, HealthStatus expected)
    {
        var (manager, instances, _) = FakeTime.Create();
        foreach (var instance in instances.Take(down))
        {
            instance.Mode = FakeRedisMode.Down;
        }

        await using var serviceProvider = Build(services =>
            {
                services.AddLogging();
                services.AddKeyedSingleton<IDistributedLockManager>("orders", manager);
                services.AddHealthChecks().AddRedisDistributedLock(lockManagerName: "orders", tags: ["ready",]);
            }
        );

        var report = await serviceProvider.GetRequiredService<HealthCheckService>()
            .CheckHealthAsync(TestContext.Current.CancellationToken);

        var entry = Assert.Single(report.Entries);
        Assert.Equal("redis-distributed-lock", entry.Key);
        Assert.Equal(expected, entry.Value.Status);
        Assert.Equal(["ready",], entry.Value.Tags);
        Assert.Equal(3 - down, entry.Value.Data["reachable"]);
    }

    [Fact]
    public async Task HealthCheck_OfAnotherKindOfLockManager_Fails()
    {
        await using var serviceProvider = Build(services =>
            {
                services.AddLogging();
                services.AddSingleton<IDistributedLockManager>(new NotRedis());
                services.AddHealthChecks().AddRedisDistributedLock();
            }
        );

        var report = await serviceProvider.GetRequiredService<HealthCheckService>()
            .CheckHealthAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HealthStatus.Unhealthy, report.Status);
        Assert.IsType<InvalidOperationException>(report.Entries.Single().Value.Exception);
    }

    private sealed record Prefix(string Value);

    private sealed class NotRedis : IDistributedLockManager
    {
        public Task<IDistributedLock?> TryLockAsync(
            string lockId,
            TimeSpan lockPeriod,
            CancellationToken cancellationToken
        ) =>
            throw new NotImplementedException();

        public Task<IRenewableDistributedLockHandle?> TryCreateRenewableLockHandleAsync(
            string lockId,
            TimeSpan lockPeriod,
            TimeSpan leasePeriod,
            RenewalRetryStrategy retryStrategy,
            Func<bool>? preExecuteCheck,
            CancellationToken cancellationToken
        ) => throw new NotImplementedException();

        public Task<bool> RenewAsync(IDistributedLock lockHandle, CancellationToken cancellationToken) =>
            throw new NotImplementedException();

        public Task ReleaseLockAsync(IDistributedLock lockHandle, CancellationToken cancellationToken) =>
            throw new NotImplementedException();
    }
}
