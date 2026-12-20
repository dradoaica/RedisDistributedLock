using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RedisDistributedLock.Abstractions;
using StackExchange.Redis;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RedisDistributedLock;

/// <summary>
///     Distributed locks on one or more independent Redis masters, using the Redlock algorithm: a lock is held when a
///     majority of the masters granted it. Meant to be a singleton, as registered by
///     <see cref="RedisDistributedLockExtensions" />.
/// </summary>
public class RedisDistributedLockManager : IDistributedLockManager, IDisposable, IAsyncDisposable
{
    private readonly string _lockPrefix;
    private readonly ILogger _logger;
    private readonly LockMetrics _metrics;
    private readonly List<Task<IConnectionMultiplexer>> _ownedMultiplexers = [];
    private readonly RedLock _redLock;
    private readonly TimeSpan _retryDelay;
    private readonly TimeProvider _timeProvider;
    private int _disposed;

    /// <summary>
    ///     Creates a lock manager that records its metrics on a meter from <paramref name="meterFactory" />. The
    ///     connections to the masters given by connection strings are opened in the background, so this doesn't wait for them.
    /// </summary>
    /// <exception cref="OptionsValidationException">The options are invalid.</exception>
    // Public API: for callers that create the lock manager themselves, which nothing in this solution does
    // ReSharper disable once MemberCanBePrivate.Global
    public RedisDistributedLockManager(
        IOptions<RedisDistributedLockOptions> redisDistributedLockOptions,
        ILogger<RedisDistributedLockManager>? logger,
        IMeterFactory? meterFactory
    )
        : this(redisDistributedLockOptions.Value, logger, meterFactory, null)
    {
    }

    /// <param name="options">The options.</param>
    /// <param name="logger">The logger, if any.</param>
    /// <param name="meterFactory">Creates the meter, if any.</param>
    /// <param name="name">The name the lock manager was registered with, if any, for its metrics and traces.</param>
    internal RedisDistributedLockManager(
        RedisDistributedLockOptions options,
        ILogger? logger,
        IMeterFactory? meterFactory,
        string? name
    )
    {
        RedisDistributedLockOptionsValidator.ThrowIfInvalid(options);
        _logger = logger ?? NullLogger.Instance;
        _lockPrefix = options.LockPrefix;
        _retryDelay = options.RetryDelay;
        _timeProvider = options.TimeProvider;

        var redisInstances = new List<IRedisInstance>();
        try
        {
            foreach (var redisConnectionString in GetConnectionStrings(options))
            {
                var configuration = GetConfiguration(redisConnectionString);
                // Not awaited: the masters connect in the background, all at once, and one that can't be reached
                // doesn't hold up the others or whoever resolves the manager
                var multiplexer = ConnectAsync(configuration);
                _ownedMultiplexers.Add(multiplexer);
                redisInstances.Add(new RedisInstance(multiplexer, configuration.EndPoints));
            }
        }
        catch
        {
            Dispose();
            throw;
        }

        redisInstances.AddRange(options.ConnectionMultiplexers.Select(multiplexer => new RedisInstance(multiplexer)));
        _metrics = new LockMetrics(meterFactory, name);
        _redLock = new RedLock(redisInstances, options, _logger, this);
    }

    internal RedisDistributedLockManager(
        IReadOnlyList<IRedisInstance> redisInstances,
        RedisDistributedLockOptions options,
        ILogger? logger = null,
        IMeterFactory? meterFactory = null,
        string? name = null
    )
    {
        _logger = logger ?? NullLogger.Instance;
        _lockPrefix = options.LockPrefix;
        _retryDelay = options.RetryDelay;
        _timeProvider = options.TimeProvider;
        _metrics = new LockMetrics(meterFactory, name);
        _redLock = new RedLock(redisInstances, options, _logger, this);
    }

    /// <summary>
    ///     Closes the connections the lock manager opened, not those passed in through
    ///     <see cref="RedisDistributedLockOptions.ConnectionMultiplexers" />. Locks still held are left to expire.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var multiplexer in _ownedMultiplexers)
        {
            try
            {
                await (await multiplexer.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Never connected, so there is nothing to dispose of
            }
        }

        // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract
        // Null when the constructor failed before creating it
        _metrics?.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    ///     Closes the connections the lock manager opened, without waiting for those still connecting, and not those
    ///     passed in through <see cref="RedisDistributedLockOptions.ConnectionMultiplexers" />. Locks still held are left to
    ///     expire.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var multiplexer in _ownedMultiplexers)
        {
            // Without blocking on a connection that is still being established
            multiplexer.ContinueWith(
                static connecting =>
                {
                    if (connecting.Status == TaskStatus.RanToCompletion)
                    {
                        connecting.Result.Dispose();
                    }
                    else
                    {
                        _ = connecting.Exception;
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
        }

        // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract
        // Null when the constructor failed before creating it
        _metrics?.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc />
    public Task<IDistributedLock?> TryLockAsync(
        string lockId,
        TimeSpan lockPeriod,
        CancellationToken cancellationToken
    ) => TryLockAsync(lockId, lockPeriod, TimeSpan.Zero, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    ///     Those waiting are told when the lock is released, by Redis pub/sub, and otherwise try again at most a second
    ///     later, e.g. to find a lock that expired. A master that doesn't answer can make it return up to one
    ///     <see cref="RedisDistributedLockOptions.InstanceTimeout" /> after <paramref name="waitTimeout" />.
    /// </remarks>
    public async Task<IDistributedLock?> TryLockAsync(
        string lockId,
        TimeSpan lockPeriod,
        TimeSpan waitTimeout,
        CancellationToken cancellationToken
    )
    {
        ThrowIfDisposed();
        ValidateLock(lockId, lockPeriod);
        DistributedLockManagerDefaults.ValidateWaitTimeout(waitTimeout, nameof(waitTimeout));
        return await AcquireAsync(lockId, lockPeriod, waitTimeout, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<IRenewableDistributedLockHandle?> TryCreateRenewableLockHandleAsync(
        string lockId,
        TimeSpan lockPeriod,
        TimeSpan leasePeriod,
        RenewalRetryStrategy retryStrategy,
        Func<bool>? preExecuteCheck,
        CancellationToken cancellationToken
    ) => CreateRenewableLockHandleAsync(
        lockId,
        lockPeriod,
        leasePeriod,
        retryStrategy,
        preExecuteCheck == null ? null : _ => ValueTask.FromResult(preExecuteCheck()),
        TimeSpan.Zero,
        cancellationToken
    );

    /// <inheritdoc />
    public Task<IRenewableDistributedLockHandle?> TryCreateRenewableLockHandleAsync(
        string lockId,
        TimeSpan lockPeriod,
        RenewableLockOptions? options,
        CancellationToken cancellationToken
    )
    {
        options ??= new RenewableLockOptions();
        return CreateRenewableLockHandleAsync(
            lockId,
            lockPeriod,
            options.LeasePeriod ?? lockPeriod,
            options.RetryStrategy,
            options.PreExecuteCheck,
            options.WaitTimeout,
            cancellationToken
        );
    }

    /// <inheritdoc />
    /// <remarks>
    ///     The lock is held when a majority of the masters hold its key; the time is until fewer of them will. Masters
    ///     that don't answer count as not holding it.
    /// </remarks>
    public async Task<TimeSpan?> GetLockTimeToLiveAsync(string lockId, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (string.IsNullOrEmpty(lockId))
        {
            throw new ArgumentException("The lock id must not be null or empty.", nameof(lockId));
        }

        return await _redLock.GetTimeToLiveAsync(GetKey(lockId)).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ReleaseLockAsync(IDistributedLock lockHandle, CancellationToken cancellationToken)
    {
        var entry = GetEntry(lockHandle);
        // Before unlocking, so a renewal that finds the key gone doesn't report the lock as lost
        entry.MarkReleased();
        if (Volatile.Read(ref _disposed) != 0)
        {
            // The connections are gone; the lock expires by itself
            return;
        }

        using var activity = _metrics.StartActivity("Release", entry.LockId);
        try
        {
            await _redLock.UnlockAsync(entry, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The lock expires by itself
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            Log.ReleaseFailed(_logger, ex, entry.LockId);
        }
    }

    /// <inheritdoc />
    public async Task<bool> RenewAsync(IDistributedLock lockHandle, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var entry = GetEntry(lockHandle);
        if (entry.IsReleased)
        {
            // Nothing left to renew or to lose; a renewal timer that is still running just idles
            return true;
        }

        using var activity = _metrics.StartActivity("Renew", entry.LockId);
        var result = await _redLock.ExtendAsync(entry, cancellationToken).ConfigureAwait(false);
        if (result == ExtendResult.Extended || entry.IsReleased)
        {
            RecordRenewal(activity, "extended");
            return true;
        }

        // Either a quorum can no longer be reached, or we failed to extend the lock before it expired
        if (result == ExtendResult.Lost || entry.IsExpired)
        {
            RecordRenewal(activity, "lost");
            Log.LockLost(_logger, entry.LockId);
            // Don't keep the instances that still hold our value locked until they expire
            await _redLock.UnlockOnceAsync(entry).ConfigureAwait(false);
            throw new DistributedLockLostException(entry.LockId);
        }

        RecordRenewal(activity, "failed");
        return false;
    }

    /// <summary>
    ///     Pings every master, e.g. for a health check. A master that doesn't answer within
    ///     <see cref="RedisDistributedLockOptions.InstanceTimeout" /> (5 seconds if it isn't set) counts as unreachable.
    /// </summary>
    public async Task<RedisMastersStatus> GetMastersStatusAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return await _redLock.GetMastersStatusAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void RecordRenewal(Activity? activity, string result)
    {
        _metrics.RecordRenewal(result);
        activity?.SetTag(LockMetrics.ResultTag, result);
    }

    private async Task<IRenewableDistributedLockHandle?> CreateRenewableLockHandleAsync(
        string lockId,
        TimeSpan lockPeriod,
        TimeSpan leasePeriod,
        RenewalRetryStrategy retryStrategy,
        Func<CancellationToken, ValueTask<bool>>? preExecuteCheck,
        TimeSpan waitTimeout,
        CancellationToken cancellationToken
    )
    {
        ThrowIfDisposed();
        ValidateLock(lockId, lockPeriod);
        if (leasePeriod <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(leasePeriod), "The lease period must be positive.");
        }

        // The lease is renewed every leasePeriod / 2, which leaves at least half of the lock period for retries
        if (leasePeriod > lockPeriod)
        {
            throw new ArgumentException(
                "The lease period must not be longer than the lock period, otherwise a renewal that fails can't be retried before the lock expires.",
                nameof(leasePeriod)
            );
        }

        DistributedLockManagerDefaults.ValidateWaitTimeout(waitTimeout, nameof(waitTimeout));
        var distributedLock = await AcquireAsync(lockId, lockPeriod, waitTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (distributedLock == null)
        {
            return null;
        }

        return RenewableDistributedLockHandleFactory.CreateRenewableLockHandle(
            leasePeriod,
            retryStrategy,
            this,
            distributedLock,
            preExecuteCheck,
            _timeProvider,
            _logger,
            _metrics
        );
    }

    private async Task<DistributedLock?> AcquireAsync(
        string lockId,
        TimeSpan lockPeriod,
        TimeSpan waitTimeout,
        CancellationToken cancellationToken
    )
    {
        using var activity = _metrics.StartActivity("Acquire", lockId);
        var started = _timeProvider.GetTimestamp();
        var key = GetKey(lockId);
        var acquired = waitTimeout == TimeSpan.Zero
            ? await _redLock.LockAsync(lockId, key, lockPeriod, null, cancellationToken).ConfigureAwait(false)
            : await WaitForLockAsync(lockId, key, lockPeriod, waitTimeout, cancellationToken).ConfigureAwait(false);
        _metrics.RecordAcquisition(acquired != null, _timeProvider.GetElapsedTime(started));
        activity?.SetTag(LockMetrics.ResultTag, acquired != null ? "acquired" : "not_acquired");
        return acquired;
    }

    private async Task<DistributedLock?> WaitForLockAsync(
        string lockId,
        string key,
        TimeSpan lockPeriod,
        TimeSpan waitTimeout,
        CancellationToken cancellationToken
    )
    {
        var started = _timeProvider.GetTimestamp();
        var delay = DistributedLockManagerDefaults.InitialDelay(_retryDelay);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IAsyncDisposable? subscription = null;
        try
        {
            while (true)
            {
                // Before the attempt, so that a release during the attempt isn't missed
                Volatile.Write(
                    ref released,
                    new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                );
                // Each attempt is a single round: this loop is the retry
                var acquired = await _redLock.LockAsync(lockId, key, lockPeriod, 0, cancellationToken)
                    .ConfigureAwait(false);
                if (acquired != null)
                {
                    return acquired;
                }

                TimeSpan? remaining = waitTimeout == Timeout.InfiniteTimeSpan ? null
                    : waitTimeout - _timeProvider.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    return null;
                }

                if (subscription == null)
                {
                    // Only once the lock turned out to be held, so that acquiring a free lock costs nothing more; then at
                    // once another attempt, for a release that came before the subscription
                    subscription = await _redLock.SubscribeToReleasesAsync(
                            key,
                            lockPeriod,
                            remaining,
                            // The signal of the current attempt, which each attempt replaces on purpose
                            // ReSharper disable once AccessToModifiedClosure
                            () => Volatile.Read(ref released).TrySetResult()
                        )
                        .ConfigureAwait(false);
                    continue;
                }

                using var stopDelay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                await Task.WhenAny(
                        Task.Delay(
                            DistributedLockManagerDefaults.NextDelay(ref delay, remaining),
                            _timeProvider,
                            stopDelay.Token
                        ),
                        Volatile.Read(ref released).Task
                    )
                    .ConfigureAwait(false);
                await stopDelay.CancelAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (Volatile.Read(ref released).Task.IsCompleted)
                {
                    // Others may go for it at the same time, so that nobody gets a majority: then try again soon
                    delay = DistributedLockManagerDefaults.InitialDelay(_retryDelay);
                }
            }
        }
        finally
        {
            if (subscription != null)
            {
                await subscription.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    // It is the precondition check
    // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
    private static void ValidateLock(string lockId, TimeSpan lockPeriod)
    {
        if (string.IsNullOrEmpty(lockId))
        {
            throw new ArgumentException("The lock id must not be null or empty.", nameof(lockId));
        }

        // Redis expires keys with a precision of 1 millisecond
        if (lockPeriod < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(lockPeriod), "The lock period must be at least 1ms.");
        }
    }

    private static DistributedLock GetEntry(IDistributedLock lockHandle)
    {
        if (lockHandle is DistributedLock entry)
        {
            return entry;
        }

        throw new ArgumentException(
            $"The lock was not acquired from a {nameof(RedisDistributedLockManager)}.",
            nameof(lockHandle)
        );
    }

    private static List<string> GetConnectionStrings(RedisDistributedLockOptions options)
    {
        var redisConnectionStrings = new List<string>();
        if (!string.IsNullOrWhiteSpace(options.RedisConnectionString))
        {
            redisConnectionStrings.Add(options.RedisConnectionString!);
        }

        redisConnectionStrings.AddRange(options.RedisConnectionStrings.Where(cs => !string.IsNullOrWhiteSpace(cs)));
        return redisConnectionStrings.Distinct().ToList();
    }

    internal static ConfigurationOptions GetConfiguration(string redisConnectionString)
    {
        var configuration = ConfigurationOptions.Parse(redisConnectionString);
        configuration.ClientName ??= nameof(RedisDistributedLockManager);
        // A master that is down must not prevent the others from forming a quorum: keep connecting in the
        // background instead of throwing, and fail commands right away instead of queueing them until it's back
        configuration.AbortOnConnectFail = false;
        configuration.BacklogPolicy = BacklogPolicy.FailFast;
        return configuration;
    }

    /// <summary>
    ///     The key of the fencing counter, in the same hash slot as the lock key so that a script can use both on a Redis
    ///     Cluster: the lock key's own hash tag if it has one, otherwise the whole lock key as the hash tag.
    /// </summary>
    internal static string GetFencingKey(string key)
    {
        var open = key.IndexOf('{');
        var close = open < 0 ? -1 : key.IndexOf('}', open + 1);
        // A key with a '}' but no hash tag can't be wrapped in one; outside a cluster that doesn't matter
        return close > open + 1 || key.Contains('}') ? $"{key}:fencing" : $"{{{key}}}:fencing";
    }

    private async Task<IConnectionMultiplexer> ConnectAsync(ConfigurationOptions configuration)
    {
        try
        {
            return await ConnectionMultiplexer.ConnectAsync(configuration).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.ConnectFailed(
                _logger,
                ex,
                string.Join(",", configuration.EndPoints.Select(endPoint => endPoint.ToString()))
            );
            throw;
        }
    }

    private string GetKey(string lockId) => $"{_lockPrefix}{lockId}";

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(RedisDistributedLockManager));
        }
    }

    private enum ExtendResult
    {
        Extended,
        Failed,
        Lost,
    }

    internal sealed class DistributedLock(
        string lockId,
        string key,
        byte[] value,
        TimeSpan ttl,
        TimeProvider timeProvider,
        TimeSpan validity,
        long? fencingToken,
        RedisDistributedLockManager owner
    ) : IDistributedLock
    {
        private int _released;
        private long _validUntil = GetTimestampAfter(timeProvider, validity);

        public byte[] Value { get; } = value;

        /// <summary>The requested time to live, also used when extending the lock.</summary>
        public TimeSpan Ttl { get; } = ttl;

        public bool IsExpired => timeProvider.GetTimestamp() >= Volatile.Read(ref _validUntil);

        public bool IsReleased => Volatile.Read(ref _released) != 0;

        /// <summary>How long the lock can still be assumed to be held, whether or not it was released since.</summary>
        public TimeSpan TimeUntilExpiry
        {
            get
            {
                var remaining = Volatile.Read(ref _validUntil) - timeProvider.GetTimestamp();
                return remaining <= 0 ? TimeSpan.Zero
                    : TimeSpan.FromSeconds((double)remaining / timeProvider.TimestampFrequency);
            }
        }

        public string LockId { get; } = lockId;

        public string Key { get; } = key;

        public TimeSpan RemainingValidity => IsReleased ? TimeSpan.Zero : TimeUntilExpiry;

        public bool IsValid => !IsReleased && !IsExpired;

        public long? FencingToken { get; } = fencingToken;

        public async ValueTask DisposeAsync()
        {
            if (!IsReleased)
            {
                await owner.ReleaseLockAsync(this, CancellationToken.None).ConfigureAwait(false);
            }
        }

        public void MarkReleased() => Volatile.Write(ref _released, 1);

        /// <summary>The lock can no longer be assumed to be held once this validity time has passed.</summary>
        public void Extend(TimeSpan validity) =>
            Volatile.Write(ref _validUntil, GetTimestampAfter(timeProvider, validity));

        private static long GetTimestampAfter(TimeProvider timeProvider, TimeSpan timeSpan) =>
            timeProvider.GetTimestamp() + (long)(timeSpan.TotalSeconds * timeProvider.TimestampFrequency);
    }

    private sealed class RedLock(
        IReadOnlyList<IRedisInstance> redisMasters,
        RedisDistributedLockOptions options,
        ILogger logger,
        RedisDistributedLockManager owner
    )
    {
        private const double ClockDriftFactor = 0.01;
        private static readonly TimeSpan DefaultQueryTimeout = TimeSpan.FromSeconds(5);
        private readonly bool _fencingTokens = options.EnableFencingTokens;
        private readonly TimeSpan? _instanceTimeout = options.InstanceTimeout;
        private readonly int _retryCount = options.RetryCount;
        private readonly int _retryDelayMsec = (int)options.RetryDelay.TotalMilliseconds;

        private readonly IReadOnlyCollection<string>?[] _serverIds =
            new IReadOnlyCollection<string>?[redisMasters.Count];

        private readonly TimeProvider _timeProvider = options.TimeProvider;
        private volatile bool _mastersVerified;

        private int Quorum => (redisMasters.Count / 2) + 1;

        /// <summary>For queries, which aren't bound to a lock period.</summary>
        private TimeSpan QueryTimeout => _instanceTimeout ?? DefaultQueryTimeout;

        private static byte[] CreateUniqueLockId() => Guid.NewGuid().ToByteArray();

        /*
         * Add 2 milliseconds to the drift to account for Redis expires
         * precision, which is 1 millisecond, plus 1 millisecond min drift
         * for small TTLs.
         */
        private static TimeSpan GetValidityTime(TimeSpan ttl, TimeSpan elapsed)
        {
            var drift = Convert.ToInt32((ttl.TotalMilliseconds * ClockDriftFactor) + 2);
            return ttl - elapsed - new TimeSpan(0, 0, 0, 0, drift);
        }

        private TimeSpan GetRetryDelay() => TimeSpan.FromMilliseconds(Random.Shared.Next(_retryDelayMsec + 1));

        // Never more than half of the lock period, so that a master that doesn't answer leaves the lock some validity
        private TimeSpan GetInstanceTimeout(TimeSpan ttl)
        {
            var timeout = _instanceTimeout ?? new TimeSpan(ttl.Ticks / 4);
            var maximum = new TimeSpan(ttl.Ticks / 2);
            return timeout < maximum ? timeout : maximum;
        }

        /// <returns>Whether the instance answered in time, and if so its answer.</returns>
        private async Task<(bool Answered, T Answer)> ExecuteAsync<T>(
            IRedisInstance redis,
            Func<IRedisInstance, Task<T>> operation,
            TimeSpan timeout
        )
        {
            try
            {
                var task = operation(redis);
                if (!task.IsCompleted)
                {
                    using var timeoutCancellation = new CancellationTokenSource();
                    var completed = await Task.WhenAny(
                            task,
                            Task.Delay(timeout, _timeProvider, timeoutCancellation.Token)
                        )
                        .ConfigureAwait(false);
                    if (completed != task)
                    {
                        // Observe a failure that arrives after we stopped waiting
                        _ = task.ContinueWith(
                            static t => _ = t.Exception,
                            CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default
                        );
                        Log.InstanceTimedOut(logger, redis.Name, timeout.TotalMilliseconds);
                        return (false, default!);
                    }

                    await timeoutCancellation.CancelAsync().ConfigureAwait(false);
                }

                return (true, await task.ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                Log.InstanceFailed(logger, ex, redis.Name);
                return (false, default!);
            }
        }

        /// <returns>For each instance whether it answered in time, and if so its answer.</returns>
        private Task<(bool Answered, T Answer)[]> ExecuteOnAllAsync<T>(
            Func<IRedisInstance, Task<T>> operation,
            TimeSpan timeout
        ) => Task.WhenAll(redisMasters.Select(redis => ExecuteAsync(redis, operation, timeout)));

        /// <returns>For each instance its answer, or null if it failed or didn't answer in time.</returns>
        private async Task<bool?[]> ExecuteOnAllAsync(Func<IRedisInstance, Task<bool>> operation, TimeSpan timeout) =>
            (await ExecuteOnAllAsync<bool>(operation, timeout).ConfigureAwait(false))
            .Select(result => result.Answered ? result.Answer : (bool?)null)
            .ToArray();

        private Task<bool?[]> UnlockInstancesAsync(string key, byte[] value, TimeSpan timeout) =>
            ExecuteOnAllAsync(redis => redis.TryReleaseAsync(key, value, true), timeout);

        /// <summary>
        ///     Cleans up after an attempt that didn't acquire the lock. Nobody is told: the lock wasn't released, and a
        ///     waiter that is granted a minority of the instances, e.g. one that restarted and lost the holder's key, would wake
        ///     itself up again and again.
        /// </summary>
        private Task UndoAcquireAsync(string key, byte[] value, TimeSpan timeout) =>
            ExecuteOnAllAsync(redis => redis.TryReleaseAsync(key, value, false), timeout);

        /// <summary>
        ///     Throws if two of the configured masters turn out to be the same server, e.g. addressed once by name and once
        ///     by IP address: it would get two votes, and a majority would no longer mean a majority of servers. Masters that
        ///     can't be reached yet are checked the next time.
        /// </summary>
        private async Task VerifyMastersAreDistinctAsync(TimeSpan timeout)
        {
            if (_mastersVerified)
            {
                return;
            }

            await Task.WhenAll(
                    redisMasters.Select(async (redis, index) =>
                        {
                            if (Volatile.Read(ref _serverIds[index]) != null)
                            {
                                return;
                            }

                            var (answered, ids) = await ExecuteAsync(redis, r => r.GetServerIdsAsync(), timeout)
                                .ConfigureAwait(false);
                            if (!answered)
                            {
                                return;
                            }

                            if (ids.Count == 0)
                            {
                                Log.RunIdUnknown(logger, redis.Name);
                            }

                            Volatile.Write(ref _serverIds[index], ids);
                        }
                    )
                )
                .ConfigureAwait(false);

            var known = _serverIds.ToArray();
            for (var i = 0; i < known.Length; i++)
            {
                for (var j = i + 1; j < known.Length; j++)
                {
                    if (known[i] != null && known[j] != null && known[i]!.Intersect(known[j]!).Any())
                    {
                        throw new InvalidOperationException(
                            $"The Redis instances {redisMasters[i].Name} and {redisMasters[j].Name} are the same server. Each master must be configured only once, otherwise it gets more than one vote."
                        );
                    }
                }
            }

            _mastersVerified = known.All(ids => ids != null);
        }

        /// <summary>One round of acquiring the lock on every instance.</summary>
        /// <returns>Whether a majority granted it, and the fencing token if they did and there is one.</returns>
        private async Task<(bool Granted, long? FencingToken)> AcquireOnAllAsync(
            string key,
            byte[] value,
            TimeSpan ttl,
            TimeSpan timeout
        )
        {
            if (!_fencingTokens)
            {
                var results = await ExecuteOnAllAsync(redis => redis.TryAcquireAsync(key, value, ttl), timeout)
                    .ConfigureAwait(false);
                return (results.Count(r => r == true) >= Quorum, null);
            }

            var fencingKey = GetFencingKey(key);
            var tokens =
                (await ExecuteOnAllAsync(
                        redis => redis.TryAcquireWithFencingTokenAsync(key, fencingKey, value, ttl),
                        timeout
                    )
                    .ConfigureAwait(false)).Where(result => result is { Answered: true, Answer: > 0, })
                .Select(result => result.Answer)
                .ToList();
            if (tokens.Count < Quorum)
            {
                return (false, null);
            }

            // Any later acquisition is granted by a majority, which shares a master with every majority. So once a
            // majority's counters are at least this token, every later token is greater.
            var token = tokens.Max();
            if (tokens.Count(t => t == token) < Quorum)
            {
                var raised = await ExecuteOnAllAsync(
                        redis => redis.RaiseFencingCounterAsync(fencingKey, token),
                        timeout
                    )
                    .ConfigureAwait(false);
                if (raised.Count(r => r == true) < Quorum)
                {
                    return (false, null);
                }
            }

            return (true, token);
        }

        /// <param name="lockId">The lock id.</param>
        /// <param name="key">The lock key.</param>
        /// <param name="ttl">The lock period.</param>
        /// <param name="retryCount">How many times a failed round is retried; null for the configured count.</param>
        /// <param name="cancellationToken">Stops retrying.</param>
        public async Task<DistributedLock?> LockAsync(
            string lockId,
            string key,
            TimeSpan ttl,
            int? retryCount,
            CancellationToken cancellationToken
        )
        {
            var value = CreateUniqueLockId();
            var timeout = GetInstanceTimeout(ttl);
            for (var attempt = 0;; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var started = _timeProvider.GetTimestamp();
                // Alongside the round rather than before it, so that it doesn't use up validity time
                var verification = VerifyMastersAreDistinctAsync(timeout);
                var (granted, fencingToken) = await AcquireOnAllAsync(key, value, ttl, timeout).ConfigureAwait(false);
                try
                {
                    await verification.ConfigureAwait(false);
                }
                catch
                {
                    await UndoAcquireAsync(key, value, timeout).ConfigureAwait(false);
                    throw;
                }

                var validityTime = GetValidityTime(ttl, _timeProvider.GetElapsedTime(started));
                if (granted && validityTime > TimeSpan.Zero)
                {
                    return new DistributedLock(
                        lockId,
                        key,
                        value,
                        ttl,
                        _timeProvider,
                        validityTime,
                        fencingToken,
                        owner
                    );
                }

                // Also on the instances that didn't answer: they may still have set the key
                await UndoAcquireAsync(key, value, timeout).ConfigureAwait(false);
                if (attempt >= (retryCount ?? _retryCount))
                {
                    Log.AcquireFailed(logger, lockId);
                    return null;
                }

                await Task.Delay(GetRetryDelay(), _timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task UnlockAsync(DistributedLock lockObject, CancellationToken cancellationToken)
        {
            var timeout = GetInstanceTimeout(lockObject.Ttl);
            for (var attempt = 0;; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var results = await UnlockInstancesAsync(lockObject.Key, lockObject.Value, timeout)
                    .ConfigureAwait(false);

                // An answer is final, even if the key holds another value because the lock was already lost.
                // Only instances that couldn't be reached are worth retrying.
                if (results.Count(r => r.HasValue) >= Quorum)
                {
                    return;
                }

                if (attempt >= _retryCount)
                {
                    Log.ReleaseQuorumFailed(logger, lockObject.LockId);
                    return;
                }

                await Task.Delay(GetRetryDelay(), _timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }

        public Task UnlockOnceAsync(DistributedLock lockObject) => UnlockInstancesAsync(
            lockObject.Key,
            lockObject.Value,
            GetInstanceTimeout(lockObject.Ttl)
        );

        public async Task<ExtendResult> ExtendAsync(DistributedLock lockObject, CancellationToken cancellationToken)
        {
            for (var attempt = 0;; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Don't wait for an instance beyond the moment the lock expires: the holder must know by then
                var timeout = GetInstanceTimeout(lockObject.Ttl);
                var timeUntilExpiry = lockObject.TimeUntilExpiry;
                if (timeUntilExpiry > TimeSpan.Zero && timeUntilExpiry < timeout)
                {
                    timeout = timeUntilExpiry;
                }

                var started = _timeProvider.GetTimestamp();
                var results = await ExecuteOnAllAsync(
                        redis => redis.TryExtendAsync(lockObject.Key, lockObject.Value, lockObject.Ttl),
                        timeout
                    )
                    .ConfigureAwait(false);

                var validityTime = GetValidityTime(lockObject.Ttl, _timeProvider.GetElapsedTime(started));
                if (results.Count(r => r == true) >= Quorum && validityTime > TimeSpan.Zero)
                {
                    lockObject.Extend(validityTime);
                    return ExtendResult.Extended;
                }

                // Don't unlock on failure: the lock may still be valid and the next renewal may succeed.
                // It's lost only if too many instances no longer hold our value for a quorum to be possible.
                var lostCount = results.Count(r => r == false);
                if (lostCount > redisMasters.Count - Quorum)
                {
                    return ExtendResult.Lost;
                }

                if (attempt >= _retryCount || lockObject.IsExpired)
                {
                    return ExtendResult.Failed;
                }

                await Task.Delay(GetRetryDelay(), _timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <returns>
        ///     How long until fewer than a majority of the instances hold the key, or null if fewer than a majority hold it
        ///     now.
        /// </returns>
        public async Task<TimeSpan?> GetTimeToLiveAsync(string key)
        {
            var timesToLive =
                (await ExecuteOnAllAsync(redis => redis.GetTimeToLiveAsync(key), QueryTimeout).ConfigureAwait(false))
                .Where(result => result is { Answered: true, Answer: not null, })
                .Select(result => result.Answer!.Value)
                .OrderDescending()
                .ToList();
            return timesToLive.Count >= Quorum ? timesToLive[Quorum - 1] : null;
        }

        public async Task<RedisMastersStatus> GetMastersStatusAsync()
        {
            var results = await ExecuteOnAllAsync(redis => redis.PingAsync(), QueryTimeout).ConfigureAwait(false);
            return new RedisMastersStatus(
                Quorum,
                results.Select((result, index) => new RedisMasterStatus(
                            redisMasters[index].Name,
                            result.Answered ? result.Answer : null
                        )
                    )
                    .ToList()
            );
        }

        /// <summary>
        ///     Calls <paramref name="onReleased" /> whenever the key is released on any instance, until the result is
        ///     disposed of. Instances that can't subscribe are left out: those waiting on them find out by trying again.
        /// </summary>
        /// <param name="key">The lock key.</param>
        /// <param name="ttl">The lock period, which bounds how long to wait for an instance.</param>
        /// <param name="remaining">How long the caller still waits for the lock, if it waits only so long.</param>
        /// <param name="onReleased">Called on each release.</param>
        public async Task<IAsyncDisposable> SubscribeToReleasesAsync(
            string key,
            TimeSpan ttl,
            TimeSpan? remaining,
            Action onReleased
        )
        {
            var timeout = GetInstanceTimeout(ttl);
            if (remaining < timeout)
            {
                timeout = remaining.Value;
            }

            var subscriptions = (await Task.WhenAll(
                        redisMasters.Select(redis => ExecuteAsync(
                                redis,
                                r => DisposeIfLate(r.SubscribeToReleasesAsync(key, onReleased), timeout),
                                timeout
                            )
                        )
                    )
                    .ConfigureAwait(false)).Where(result => result.Answered)
                .Select(result => result.Answer)
                .ToList();
            return new Subscriptions(subscriptions);
        }

        /// <summary>
        ///     Disposes of a subscription that arrives after the timeout, which no one else will: the caller stopped waiting
        ///     for it.
        /// </summary>
        private Task<IAsyncDisposable> DisposeIfLate(Task<IAsyncDisposable> subscribing, TimeSpan timeout)
        {
            var started = _timeProvider.GetTimestamp();
            _ = subscribing.ContinueWith(
                async t =>
                {
                    if (t.Status == TaskStatus.RanToCompletion && _timeProvider.GetElapsedTime(started) >= timeout)
                    {
                        await t.Result.DisposeAsync().ConfigureAwait(false);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
            return subscribing;
        }

        private sealed class Subscriptions(List<IAsyncDisposable> subscriptions) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                foreach (var subscription in subscriptions)
                {
                    try
                    {
                        await subscription.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // The instance went away, and its subscription with it
                    }
                }
            }
        }
    }

    /// <summary>Creates a lock manager that doesn't log.</summary>
    /// <exception cref="OptionsValidationException">The options are invalid.</exception>
    // Separate constructors rather than optional parameters: code compiled against the shorter ones keeps working
    // ReSharper disable IntroduceOptionalParameters.Global
    public RedisDistributedLockManager(IOptions<RedisDistributedLockOptions> redisDistributedLockOptions)
        : this(redisDistributedLockOptions, null)
    {
    }

    /// <summary>
    ///     Creates a lock manager. The connections to the masters given by connection strings are opened in the
    ///     background, so this doesn't wait for them.
    /// </summary>
    /// <exception cref="OptionsValidationException">The options are invalid.</exception>
    public RedisDistributedLockManager(
        IOptions<RedisDistributedLockOptions> redisDistributedLockOptions,
        ILogger<RedisDistributedLockManager>? logger
    )
        : this(redisDistributedLockOptions, logger, null)
    {
    }
    // ReSharper restore IntroduceOptionalParameters.Global
}
