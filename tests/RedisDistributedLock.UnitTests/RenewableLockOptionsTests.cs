using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using RedisDistributedLock.Abstractions;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace RedisDistributedLock.UnitTests;

public class RenewableLockOptionsTests
{
    private static readonly TimeSpan LockPeriod = TimeSpan.FromSeconds(60);

    private static CancellationToken TestCancelled => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Handle_WithDefaultOptions_IsRenewedEveryHalfOfTheLockPeriod()
    {
        var (manager, instances, time) = FakeTime.Create();

        var handle = await manager.TryCreateRenewableLockHandleAsync("a", LockPeriod, TestCancelled);
        Assert.NotNull(handle);

        await time.AdvanceAsync(TimeSpan.FromSeconds(29));
        Assert.Equal(0, instances[0].Extensions);
        await time.AdvanceAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, instances[0].Extensions);
        await time.AdvanceAsync(LockPeriod * 2);
        Assert.False(handle.LockLost.IsCancellationRequested);
        Assert.True(handle.InnerLock.IsValid);

        await time.DisposeAsync(handle);
        Assert.All(instances, instance => Assert.False(instance.HasKey("lock_a")));
    }

    [Fact]
    public async Task Handle_WithAnAsyncPreExecuteCheckThatFails_StopsRenewingAndSignalsLockLost()
    {
        var (manager, instances, time) = FakeTime.Create();
        var keepRenewing = true;
        var handle = await manager.TryCreateRenewableLockHandleAsync(
            "a",
            LockPeriod,
            new RenewableLockOptions
            {
                LeasePeriod = TimeSpan.FromSeconds(10),
                RetryStrategy = RenewalRetryStrategy.Speedup,
                PreExecuteCheck = async cancellationToken =>
                {
                    await Task.Yield();
                    cancellationToken.ThrowIfCancellationRequested();
                    // The test turns it off on purpose
                    // ReSharper disable once AccessToModifiedClosure
                    return Volatile.Read(ref keepRenewing);
                },
            },
            TestCancelled
        );
        Assert.NotNull(handle);
        await time.AdvanceAsync(TimeSpan.FromSeconds(11));
        Assert.Equal(2, instances[0].Extensions);

        Volatile.Write(ref keepRenewing, false);
        Assert.True(
            await time.AdvanceUntilAsync(() => handle.LockLost.IsCancellationRequested, TimeSpan.FromSeconds(10))
        );
        var extensions = instances[0].Extensions;
        await time.AdvanceAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(extensions, instances[0].Extensions);

        await time.DisposeAsync(handle);
    }

    [Fact]
    public async Task Handle_WithAPreExecuteCheckThatThrows_LogsItAndKeepsRenewing()
    {
        var logger = new FakeLogger();
        var (manager, instances, time) = FakeTime.Create(logger: logger);
        var handle = await manager.TryCreateRenewableLockHandleAsync(
            "a",
            LockPeriod,
            new RenewableLockOptions
            {
                LeasePeriod = TimeSpan.FromSeconds(10),
                PreExecuteCheck = _ => throw new InvalidOperationException("The check failed."),
            },
            TestCancelled
        );
        Assert.NotNull(handle);

        await time.AdvanceAsync(LockPeriod * 2);

        Assert.False(handle.LockLost.IsCancellationRequested);
        Assert.InRange(instances[0].Extensions, 20, 25);
        Assert.Contains(
            logger.Collector.GetSnapshot(),
            record => record is { Level: LogLevel.Warning, Exception: InvalidOperationException, }
        );
        await time.DisposeAsync(handle);
    }

    [Fact]
    public async Task Handle_WithWaitTimeout_IsCreatedOnceTheHolderReleases()
    {
        var (manager, _, _) = FakeTime.Create();
        var holder = await manager.TryLockAsync("a", LockPeriod, TestCancelled);
        Assert.NotNull(holder);

        var waiting = manager.TryCreateRenewableLockHandleAsync(
            "a",
            LockPeriod,
            new RenewableLockOptions
            {
                WaitTimeout = Timeout.InfiniteTimeSpan,
            },
            TestCancelled
        );
        await Task.Delay(50, TestCancelled);
        Assert.False(waiting.IsCompleted);
        await holder.DisposeAsync();

        await using var handle = await waiting.WaitAsync(TimeSpan.FromSeconds(10), TestCancelled);
        Assert.NotNull(handle);
    }

    [Fact]
    public async Task Handle_WithALeasePeriodLongerThanTheLockPeriod_Throws()
    {
        var (manager, _, _) = FakeTime.Create();

        await Assert.ThrowsAsync<ArgumentException>(() => manager.TryCreateRenewableLockHandleAsync(
                "a",
                LockPeriod,
                new RenewableLockOptions
                {
                    LeasePeriod = LockPeriod * 2,
                },
                TestCancelled
            )
        );
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => manager.TryCreateRenewableLockHandleAsync(
                "a",
                LockPeriod,
                new RenewableLockOptions
                {
                    WaitTimeout = TimeSpan.FromSeconds(-2),
                },
                TestCancelled
            )
        );
    }
}

/// <summary>The members added in 3.2, on an implementation that only has those of 3.1.</summary>
public class DefaultInterfaceImplementationTests
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(30);

    private static CancellationToken TestCancelled => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TryLock_WithWaitTimeout_PollsUntilTheLockIsFree()
    {
        IDistributedLockManager manager = new LegacyLockManager();
        var holder = await manager.TryLockAsync("a", Period, TestCancelled);
        Assert.NotNull(holder);

        var waiting = manager.TryLockAsync("a", Period, TimeSpan.FromSeconds(10), TestCancelled);
        await Task.Delay(100, TestCancelled);
        await manager.ReleaseLockAsync(holder, TestCancelled);

        Assert.NotNull(await waiting.WaitAsync(TimeSpan.FromSeconds(10), TestCancelled));
        Assert.Null(await manager.TryLockAsync("a", Period, TimeSpan.FromMilliseconds(200), TestCancelled));
    }

    [Fact]
    public async Task TryCreateRenewableLockHandle_WithOptions_CallsTheOriginalOverload()
    {
        var manager = new LegacyLockManager();
        var checks = 0;

        await ((IDistributedLockManager)manager).TryCreateRenewableLockHandleAsync(
            "a",
            Period,
            new RenewableLockOptions
            {
                RetryStrategy = RenewalRetryStrategy.Speedup,
                PreExecuteCheck = _ =>
                {
                    checks++;
                    return ValueTask.FromResult(false);
                },
            },
            TestCancelled
        );

        var (leasePeriod, retryStrategy, preExecuteCheck) = Assert.Single(manager.RenewableRequests);
        Assert.Equal(Period, leasePeriod);
        Assert.Equal(RenewalRetryStrategy.Speedup, retryStrategy);
        Assert.NotNull(preExecuteCheck);
        Assert.False(preExecuteCheck());
        Assert.Equal(1, checks);
    }

    [Fact]
    public async Task GetLockTimeToLive_IsNotSupported()
    {
        IDistributedLockManager manager = new LegacyLockManager();

        await Assert.ThrowsAsync<NotSupportedException>(() => manager.IsLockedAsync("a", TestCancelled));
    }

    [Fact]
    public async Task Lock_HasNoFencingToken_AndDisposingOfItDoesNothing()
    {
        IDistributedLockManager manager = new LegacyLockManager();
        var acquired = await manager.TryLockAsync("a", Period, TestCancelled);
        Assert.NotNull(acquired);

        Assert.Null(acquired.FencingToken);
        await acquired.DisposeAsync();
        Assert.Null(await manager.TryLockAsync("a", Period, TestCancelled));
    }

    /// <summary>An implementation written against 3.1, with none of the members added since.</summary>
    private sealed class LegacyLockManager : IDistributedLockManager
    {
        private readonly HashSet<string> _held = [];

        public List<(TimeSpan LeasePeriod, RenewalRetryStrategy RetryStrategy, Func<bool>? PreExecuteCheck)>
            RenewableRequests { get; } = [];

        public Task<IDistributedLock?> TryLockAsync(
            string lockId,
            TimeSpan lockPeriod,
            CancellationToken cancellationToken
        )
        {
            lock (_held)
            {
                return Task.FromResult<IDistributedLock?>(_held.Add(lockId) ? new LegacyLock(lockId) : null);
            }
        }

        public Task<IRenewableDistributedLockHandle?> TryCreateRenewableLockHandleAsync(
            string lockId,
            TimeSpan lockPeriod,
            TimeSpan leasePeriod,
            RenewalRetryStrategy retryStrategy,
            Func<bool>? preExecuteCheck,
            CancellationToken cancellationToken
        )
        {
            RenewableRequests.Add((leasePeriod, retryStrategy, preExecuteCheck));
            return Task.FromResult<IRenewableDistributedLockHandle?>(null);
        }

        public Task<bool> RenewAsync(IDistributedLock lockHandle, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task ReleaseLockAsync(IDistributedLock lockHandle, CancellationToken cancellationToken)
        {
            lock (_held)
            {
                _held.Remove(lockHandle.LockId);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class LegacyLock(string lockId) : IDistributedLock
    {
        public string LockId { get; } = lockId;

        public string Key => LockId;

        public TimeSpan RemainingValidity => Period;

        public bool IsValid => true;
    }
}
