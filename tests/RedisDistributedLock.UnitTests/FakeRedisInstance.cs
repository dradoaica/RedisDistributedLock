using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace RedisDistributedLock.UnitTests;

public enum FakeRedisMode
{
    Healthy,

    /// <summary>Every command fails right away.</summary>
    Down,

    /// <summary>Commands are never answered.</summary>
    Hung,
}

/// <summary>An in-memory stand-in for one Redis master that can be taken down, hung or wiped.</summary>
internal sealed class FakeRedisInstance(string name, TimeProvider timeProvider) : IRedisInstance
{
    private readonly Dictionary<string, long> _counters = new();
    private readonly Dictionary<string, (byte[] Value, long ExpiresAt)> _keys = new();
    private readonly List<(string Key, Action OnReleased)> _subscribers = [];
    private int _acquireAttempts;
    private int _extensions;

    public FakeRedisMode Mode { get; set; } = FakeRedisMode.Healthy;

    /// <summary>What identifies the server; two instances with the same one are the same master.</summary>
    public string ServerId { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>How many times acquiring a key was tried, without a fencing token.</summary>
    public int AcquireAttempts => Volatile.Read(ref _acquireAttempts);

    /// <summary>How many times a key was extended.</summary>
    public int Extensions => Volatile.Read(ref _extensions);

    /// <summary>Whether raising a fencing counter fails, while everything else works.</summary>
    public bool FailFencingCounterRaises { get; set; }

    /// <summary>How many times a fencing counter was raised.</summary>
    public int RaisedFencingCounters { get; private set; }

    /// <summary>How many are waiting for a key to be released.</summary>
    public int SubscriberCount
    {
        get
        {
            lock (_keys)
            {
                return _subscribers.Count;
            }
        }
    }

    public string Name { get; } = name;

    public Task<IReadOnlyCollection<string>> GetServerIdsAsync() =>
        ExecuteAsync<IReadOnlyCollection<string>>(() => [ServerId,]);

    public Task<bool> TryAcquireAsync(string key, byte[] value, TimeSpan ttl) => ExecuteAsync(() =>
        {
            Interlocked.Increment(ref _acquireAttempts);
            if (TryGet(key, out _))
            {
                return false;
            }

            _keys[key] = (value, GetExpiry(ttl));
            return true;
        }
    );

    public Task<long> TryAcquireWithFencingTokenAsync(string key, string fencingKey, byte[] value, TimeSpan ttl) =>
        ExecuteAsync(() =>
            {
                if (TryGet(key, out _))
                {
                    return 0L;
                }

                _keys[key] = (value, GetExpiry(ttl));
                _counters[fencingKey] = _counters.GetValueOrDefault(fencingKey) + 1;
                return _counters[fencingKey];
            }
        );

    public Task<bool> RaiseFencingCounterAsync(string fencingKey, long token) => ExecuteAsync(() =>
        {
            if (FailFencingCounterRaises)
            {
                throw new InvalidOperationException($"{Name} failed to raise the fencing counter.");
            }

            RaisedFencingCounters++;
            _counters[fencingKey] = Math.Max(_counters.GetValueOrDefault(fencingKey), token);
            return true;
        }
    );

    public Task<TimeSpan?> GetTimeToLiveAsync(string key) => ExecuteAsync(() =>
        _keys.TryGetValue(key, out var entry) && TryGet(key, out _) ? TimeSpan.FromSeconds(
            (double)(entry.ExpiresAt - timeProvider.GetTimestamp()) / timeProvider.TimestampFrequency
        ) : (TimeSpan?)null
    );

    public Task<TimeSpan> PingAsync() => ExecuteAsync(() => TimeSpan.FromMilliseconds(1));

    public async Task<IAsyncDisposable> SubscribeToReleasesAsync(string key, Action onReleased)
    {
        var subscriber = (key, onReleased);
        await ExecuteAsync(() =>
            {
                _subscribers.Add(subscriber);
                return true;
            }
        );
        return new Unsubscriber(() =>
            {
                lock (_keys)
                {
                    _subscribers.Remove(subscriber);
                }
            }
        );
    }

    public Task<bool> TryExtendAsync(string key, byte[] value, TimeSpan ttl) => ExecuteAsync(() =>
        {
            if (!TryGet(key, out var current) || !current.SequenceEqual(value))
            {
                return false;
            }

            _keys[key] = (value, GetExpiry(ttl));
            Interlocked.Increment(ref _extensions);
            return true;
        }
    );

    public Task<bool> TryReleaseAsync(string key, byte[] value, bool notifyWaiters) => ExecuteAsync(() =>
        {
            if (!TryGet(key, out var current))
            {
                return true;
            }

            if (!current.SequenceEqual(value) || !_keys.Remove(key))
            {
                return false;
            }

            foreach (var (subscribedKey, onReleased) in _subscribers.ToArray())
            {
                if (notifyWaiters && subscribedKey == key)
                {
                    onReleased();
                }
            }

            return true;
        }
    );

    public long GetFencingCounter(string fencingKey)
    {
        lock (_keys)
        {
            return _counters.GetValueOrDefault(fencingKey);
        }
    }

    public void SetFencingCounter(string fencingKey, long value)
    {
        lock (_keys)
        {
            _counters[fencingKey] = value;
        }
    }

    public bool HasKey(string key)
    {
        lock (_keys)
        {
            return TryGet(key, out _);
        }
    }

    /// <summary>Loses all keys, like a master restarted without persistence.</summary>
    public void Clear()
    {
        lock (_keys)
        {
            _keys.Clear();
        }
    }

    private long GetExpiry(TimeSpan ttl) =>
        timeProvider.GetTimestamp() + (long)(ttl.TotalSeconds * timeProvider.TimestampFrequency);

    private Task<T> ExecuteAsync<T>(Func<T> command)
    {
        switch (Mode)
        {
            case FakeRedisMode.Down:
                return Task.FromException<T>(new InvalidOperationException($"{Name} is down."));
            case FakeRedisMode.Hung:
                return new TaskCompletionSource<T>().Task;
            default:
                lock (_keys)
                {
                    return Task.FromResult(command());
                }
        }
    }

    private bool TryGet(string key, out byte[] value)
    {
        if (_keys.TryGetValue(key, out var entry) && timeProvider.GetTimestamp() < entry.ExpiresAt)
        {
            value = entry.Value;
            return true;
        }

        _keys.Remove(key);
        value = [];
        return false;
    }

    private sealed class Unsubscriber(Action unsubscribe) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            unsubscribe();
            return ValueTask.CompletedTask;
        }
    }
}
