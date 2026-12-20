using RedisDistributedLock.Abstractions;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace RedisDistributedLock.UnitTests;

public class WaitingAndFencingTests
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(30);

    private static CancellationToken TestCancelled => TestContext.Current.CancellationToken;

    /// <summary>Until the waiter has subscribed everywhere, in real time: subscribing doesn't wait on the clock.</summary>
    private static async Task WaitForSubscribersAsync(FakeRedisInstance[] instances, int count = 1)
    {
        for (var i = 0; i < 1000 && instances.Any(instance => instance.SubscriberCount < count); i++)
        {
            await Task.Delay(5, TestCancelled);
        }

        Assert.All(instances, instance => Assert.Equal(count, instance.SubscriberCount));
    }

    [Fact]
    public async Task TryLock_WithWaitTimeout_AcquiresAsSoonAsTheHolderReleases_WithoutWaitingOnTheClock()
    {
        var (manager, instances, _) = FakeTime.Create();
        var holder = await manager.TryLockAsync("a", Period, TestCancelled);
        Assert.NotNull(holder);

        var waiting = manager.TryLockAsync("a", Period, TimeSpan.FromMinutes(1), TestCancelled);
        await WaitForSubscribersAsync(instances);
        Assert.False(waiting.IsCompleted);

        await manager.ReleaseLockAsync(holder, TestCancelled);

        var acquired = await waiting.WaitAsync(TimeSpan.FromSeconds(10), TestCancelled);
        Assert.NotNull(acquired);
        Assert.All(instances, instance => Assert.Equal(0, instance.SubscriberCount));
    }

    [Fact]
    public async Task TryLock_WithWaitTimeout_AcquiresALockThatExpires()
    {
        var (manager, instances, time) = FakeTime.Create();
        Assert.NotNull(await manager.TryLockAsync("a", Period, TestCancelled));

        var waiting = manager.TryLockAsync("a", Period, TimeSpan.FromMinutes(1), TestCancelled);
        var acquired = await time.AdvanceUntilCompletedAsync(waiting, TimeSpan.FromMinutes(1));

        Assert.NotNull(acquired);
        Assert.All(instances, instance => Assert.Equal(0, instance.SubscriberCount));
    }

    [Fact]
    public async Task TryLock_WithWaitTimeout_GivesUpAtTheTimeout()
    {
        var (manager, instances, time) = FakeTime.Create();
        Assert.NotNull(await manager.TryLockAsync("a", Period, TestCancelled));
        var started = time.GetTimestamp();

        var waiting = manager.TryLockAsync("a", Period, TimeSpan.FromSeconds(5), TestCancelled);
        var acquired = await time.AdvanceUntilCompletedAsync(waiting, Period);

        Assert.Null(acquired);
        Assert.InRange(time.GetElapsedTime(started), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(6));
        Assert.All(instances, instance => Assert.Equal(0, instance.SubscriberCount));
    }

    [Fact]
    public async Task TryLock_WaitingWithoutTimeout_StopsWhenCanceled()
    {
        var (manager, instances, _) = FakeTime.Create();
        Assert.NotNull(await manager.TryLockAsync("a", Period, TestCancelled));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestCancelled);

        var waiting = manager.TryLockAsync("a", Period, Timeout.InfiniteTimeSpan, cancellation.Token);
        await WaitForSubscribersAsync(instances);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(
                TimeSpan.FromSeconds(10),
                TestCancelled
            )
        );
        Assert.All(instances, instance => Assert.Equal(0, instance.SubscriberCount));
    }

    [Fact]
    public async Task TryLock_WithoutWaitTimeout_DoesNotSubscribe()
    {
        var (manager, instances, _) = FakeTime.Create();
        Assert.NotNull(await manager.TryLockAsync("a", Period, TimeSpan.Zero, TestCancelled));

        Assert.Null(await manager.TryLockAsync("a", Period, TimeSpan.Zero, TestCancelled));

        Assert.All(instances, instance => Assert.Equal(0, instance.SubscriberCount));
    }

    [Fact]
    public async Task TryLock_WithNegativeWaitTimeout_Throws()
    {
        var (manager, _, _) = FakeTime.Create();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => manager.TryLockAsync(
                "a",
                Period,
                TimeSpan.FromSeconds(-1),
                TestCancelled
            )
        );
    }

    [Fact]
    public async Task TryLock_WithWaitTimeout_StillWorks_WhenAMinorityCantSubscribe()
    {
        var (manager, instances, _) = FakeTime.Create();
        var holder = await manager.TryLockAsync("a", Period, TestCancelled);
        Assert.NotNull(holder);
        instances[2].Mode = FakeRedisMode.Down;

        var waiting = manager.TryLockAsync("a", Period, TimeSpan.FromMinutes(1), TestCancelled);
        await WaitForSubscribersAsync(instances[..2]);
        await manager.ReleaseLockAsync(holder, TestCancelled);

        Assert.NotNull(await waiting.WaitAsync(TimeSpan.FromSeconds(10), TestCancelled));
    }

    [Fact]
    public async Task TryLock_WithWaitTimeout_DoesNotWakeItselfUp_WhenAMasterLostTheHoldersKey()
    {
        var (manager, instances, _) = FakeTime.Create();
        var holder = await manager.TryLockAsync("a", Period, TestCancelled);
        Assert.NotNull(holder);
        instances[2].Clear();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestCancelled);
        var stopWaiting = cancellation.Token;

        // On another thread: a waiter that keeps waking itself up never yields, since the fakes answer at once
        var waiting = Task.Run(
            () => manager.TryLockAsync("a", Period, Timeout.InfiniteTimeSpan, stopWaiting),
            TestCancelled
        );
        await WaitForSubscribersAsync(instances);
        // Real time for it to go wrong in: the clock stands still, so only a release may cause another attempt
        await Task.Delay(100, TestCancelled);
        var attempts = instances[0].AcquireAttempts;
        if (attempts > 3)
        {
            await cancellation.CancelAsync();
        }

        // The holder's, and the waiter's before and after subscribing
        Assert.InRange(attempts, 1, 3);

        await manager.ReleaseLockAsync(holder, TestCancelled);
        Assert.NotNull(await waiting.WaitAsync(TimeSpan.FromSeconds(10), TestCancelled));
    }

    [Fact]
    public async Task Lock_DisposedOf_IsReleased()
    {
        var (manager, instances, _) = FakeTime.Create();

        await using (var acquired = await manager.TryLockAsync("a", Period, TestCancelled))
        {
            Assert.NotNull(acquired);
            Assert.All(instances, instance => Assert.True(instance.HasKey("lock_a")));
        }

        Assert.All(instances, instance => Assert.False(instance.HasKey("lock_a")));
        Assert.NotNull(await manager.TryLockAsync("a", Period, TestCancelled));
    }

    [Fact]
    public async Task Lock_DisposedOfAfterBeingReleased_DoesNotReleaseTheNextHolder()
    {
        var (manager, instances, _) = FakeTime.Create();
        var first = await manager.TryLockAsync("a", Period, TestCancelled);
        Assert.NotNull(first);
        await manager.ReleaseLockAsync(first, TestCancelled);
        var second = await manager.TryLockAsync("a", Period, TestCancelled);
        Assert.NotNull(second);

        await first.DisposeAsync();
        await first.DisposeAsync();

        Assert.All(instances, instance => Assert.True(instance.HasKey("lock_a")));
    }

    [Fact]
    public async Task Lock_DisposedOfAfterTheManager_DoesNotThrow()
    {
        var (manager, _, _) = FakeTime.Create();
        var acquired = await manager.TryLockAsync("a", Period, TestCancelled);
        Assert.NotNull(acquired);
        await manager.DisposeAsync();

        await acquired.DisposeAsync();

        Assert.False(acquired.IsValid);
    }

    [Fact]
    public async Task FencingToken_IsNull_UnlessEnabled()
    {
        var (manager, _, _) = FakeTime.Create();

        var acquired = await manager.TryLockAsync("a", Period, TestCancelled);

        Assert.NotNull(acquired);
        Assert.Null(acquired.FencingToken);
    }

    [Fact]
    public async Task FencingToken_GrowsWithEachAcquisition()
    {
        var (manager, instances, _) = FakeTime.Create(configure: options => options.EnableFencingTokens = true);

        long previous = 0;
        for (var i = 0; i < 5; i++)
        {
            await using var acquired = await manager.TryLockAsync("a", Period, TestCancelled);
            Assert.NotNull(acquired);
            Assert.True(acquired.FencingToken > previous);
            previous = acquired.FencingToken!.Value;
        }

        // The counters agreed throughout, so they never had to be raised
        Assert.All(instances, instance => Assert.Equal(0, instance.RaisedFencingCounters));
        // A counter per lock id, apart from the lock key
        Assert.Equal(5, instances[0].GetFencingCounter("{lock_a}:fencing"));
    }

    [Fact]
    public async Task FencingToken_GrowsEvenWhenTheNextHolderIsGrantedByOtherMasters()
    {
        var (manager, instances, _) = FakeTime.Create(configure: options => options.EnableFencingTokens = true);
        // The first master is far ahead, e.g. because the others restarted without persistence
        instances[0].SetFencingCounter("{lock_a}:fencing", 100);
        instances[2].Mode = FakeRedisMode.Down;

        var first = await manager.TryLockAsync("a", Period, TestCancelled);
        Assert.NotNull(first);
        Assert.Equal(101, first.FencingToken);
        await manager.ReleaseLockAsync(first, TestCancelled);

        // The next lock is granted by the second and the third master only
        instances[2].Mode = FakeRedisMode.Healthy;
        instances[0].Mode = FakeRedisMode.Down;
        var second = await manager.TryLockAsync("a", Period, TestCancelled);

        Assert.NotNull(second);
        Assert.True(second.FencingToken > first.FencingToken);
    }

    [Fact]
    public async Task FencingToken_WhenTheCountersCantBeRaisedOnAMajority_TheLockIsNotAcquired()
    {
        var (manager, instances, _) = FakeTime.Create(configure: options => options.EnableFencingTokens = true);
        // The counters differ, so the token (101) must first be made the floor of a majority's counters
        instances[0].SetFencingCounter("{lock_a}:fencing", 100);
        instances[1].FailFencingCounterRaises = true;
        instances[2].FailFencingCounterRaises = true;

        Assert.Null(await manager.TryLockAsync("a", Period, TestCancelled));
        Assert.All(instances, instance => Assert.False(instance.HasKey("lock_a")));

        instances[1].FailFencingCounterRaises = false;
        var acquired = await manager.TryLockAsync("a", Period, TestCancelled);
        Assert.NotNull(acquired);
        Assert.Equal(102, acquired.FencingToken);
        Assert.Equal(102, instances[1].GetFencingCounter("{lock_a}:fencing"));
    }

    [Theory]
    [InlineData("lock_a", "{lock_a}:fencing")]
    [InlineData("lock_{user}", "lock_{user}:fencing")]
    [InlineData("lock_{}x", "lock_{}x:fencing")]
    [InlineData("lock_a}", "lock_a}:fencing")]
    public void FencingKey_IsInTheSameHashSlotAsTheLockKey(string key, string fencingKey) => Assert.Equal(
        fencingKey,
        RedisDistributedLockManager.GetFencingKey(key)
    );

    [Fact]
    public async Task GetLockTimeToLive_TellsWhetherAndHowLongTheLockIsHeld()
    {
        var (manager, instances, time) = FakeTime.Create();
        Assert.Null(await manager.GetLockTimeToLiveAsync("a", TestCancelled));
        Assert.False(await manager.IsLockedAsync("a", TestCancelled));

        var acquired = await manager.TryLockAsync("a", Period, TestCancelled);
        Assert.NotNull(acquired);
        time.Advance(TimeSpan.FromSeconds(10));

        Assert.Equal(TimeSpan.FromSeconds(20), await manager.GetLockTimeToLiveAsync("a", TestCancelled));
        Assert.True(await manager.IsLockedAsync("a", TestCancelled));

        // A majority still holds it
        instances[0].Clear();
        Assert.NotNull(await manager.GetLockTimeToLiveAsync("a", TestCancelled));

        // Only a minority does
        instances[1].Clear();
        Assert.Null(await manager.GetLockTimeToLiveAsync("a", TestCancelled));
    }

    [Fact]
    public async Task GetMastersStatus_TellsWhichMastersAnswer()
    {
        var (manager, instances, _) = FakeTime.Create();

        var healthy = await manager.GetMastersStatusAsync(TestCancelled);
        Assert.Equal(2, healthy.Quorum);
        Assert.Equal(3, healthy.ReachableCount);
        Assert.True(healthy.HasQuorum);
        Assert.Equal(["redis1", "redis2", "redis3",], healthy.Masters.Select(master => master.Name));

        instances[1].Mode = FakeRedisMode.Down;
        var degraded = await manager.GetMastersStatusAsync(TestCancelled);
        Assert.Equal(2, degraded.ReachableCount);
        Assert.False(degraded.Masters[1].IsReachable);
        Assert.Null(degraded.Masters[1].RoundTripTime);
        Assert.True(degraded.HasQuorum);

        instances[2].Mode = FakeRedisMode.Down;
        Assert.False((await manager.GetMastersStatusAsync(TestCancelled)).HasQuorum);
    }
}
