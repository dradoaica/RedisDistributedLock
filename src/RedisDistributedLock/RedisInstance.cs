using StackExchange.Redis;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;

namespace RedisDistributedLock;

/// <param name="multiplexer">The connection, which may still be connecting.</param>
/// <param name="endPoints">The endpoints rather than the configuration string, which may contain a password.</param>
internal sealed class RedisInstance(Task<IConnectionMultiplexer> multiplexer, IEnumerable<EndPoint> endPoints)
    : IRedisInstance
{
    // 2 when deleted, so that only then those waiting for the lock are told
    private const string ReleaseScript = """
                                         local currentVal = redis.call('get', KEYS[1])
                                         if (currentVal == false) then
                                             return 1
                                         elseif currentVal == ARGV[1] then
                                             return redis.call('del', KEYS[1]) + 1
                                         else
                                             return 0
                                         end
                                         """;

    // Never recreates a missing key: it expired or was released, so another client may have acquired it since
    private const string ExtendScript = """
                                        local currentVal = redis.call('get', KEYS[1])
                                        if (currentVal == false) then
                                            return 0
                                        elseif (currentVal == ARGV[1]) then
                                            return redis.call('pexpire', KEYS[1], ARGV[2])
                                        else
                                            return -1
                                        end
                                        """;

    // The counter only moves when the lock is acquired, in the same step
    private const string AcquireWithFencingTokenScript = """
                                                         if redis.call('set', KEYS[1], ARGV[1], 'NX', 'PX', ARGV[2]) then
                                                             return redis.call('incr', KEYS[2])
                                                         end
                                                         return 0
                                                         """;

    private const string RaiseFencingCounterScript = """
                                                     local current = tonumber(redis.call('get', KEYS[1]) or '0')
                                                     if current < tonumber(ARGV[1]) then
                                                         redis.call('set', KEYS[1], ARGV[1])
                                                     end
                                                     return 1
                                                     """;

    private const string ServerInfoScript = "return redis.call('info', 'server')";

    private const string RunIdField = "run_id:";

    public RedisInstance(IConnectionMultiplexer multiplexer)
        : this(Task.FromResult(multiplexer), multiplexer.GetEndPoints())
    {
    }

    public string Name { get; } = string.Join(",", endPoints.Select(endPoint => endPoint.ToString()));

    public async Task<IReadOnlyCollection<string>> GetServerIdsAsync()
    {
        var connection = await multiplexer.ConfigureAwait(false);
        string info;
        try
        {
            // Through a script: the client only sends INFO itself on connections that allow admin commands
            info =
                (string?)await connection.GetDatabase().ScriptEvaluateAsync(ServerInfoScript).ConfigureAwait(false) ??
                string.Empty;
        }
        catch (RedisServerException)
        {
            // The server answered, but doesn't let us ask, e.g. because of its access control list
            return [];
        }

        var serverIds = new List<string>();
        foreach (var line in info.AsSpan().EnumerateLines())
        {
            if (line.StartsWith(RunIdField, StringComparison.Ordinal))
            {
                serverIds.Add(line[RunIdField.Length..].Trim().ToString());
            }
        }

        return serverIds;
    }

    public async Task<bool> TryAcquireAsync(string key, byte[] value, TimeSpan ttl)
    {
        var connection = await multiplexer.ConfigureAwait(false);
        return await connection.GetDatabase().StringSetAsync(key, value, ttl, When.NotExists).ConfigureAwait(false);
    }

    public async Task<long> TryAcquireWithFencingTokenAsync(string key, string fencingKey, byte[] value, TimeSpan ttl)
    {
        var connection = await multiplexer.ConfigureAwait(false);
        RedisKey[] keys = [key, fencingKey,];
        RedisValue[] values = [value, (long)ttl.TotalMilliseconds,];
        return (long)await connection.GetDatabase()
            .ScriptEvaluateAsync(AcquireWithFencingTokenScript, keys, values)
            .ConfigureAwait(false);
    }

    public async Task<bool> RaiseFencingCounterAsync(string fencingKey, long token)
    {
        var connection = await multiplexer.ConfigureAwait(false);
        RedisKey[] keys = [fencingKey,];
        RedisValue[] values = [token,];
        await connection.GetDatabase()
            .ScriptEvaluateAsync(RaiseFencingCounterScript, keys, values)
            .ConfigureAwait(false);
        return true;
    }

    public async Task<bool> TryExtendAsync(string key, byte[] value, TimeSpan ttl)
    {
        var connection = await multiplexer.ConfigureAwait(false);
        RedisKey[] keys = [key,];
        RedisValue[] values = [value, (long)ttl.TotalMilliseconds,];
        var result = (long)await connection.GetDatabase()
            .ScriptEvaluateAsync(ExtendScript, keys, values)
            .ConfigureAwait(false);
        return result == 1;
    }

    public async Task<bool> TryReleaseAsync(string key, byte[] value, bool notifyWaiters)
    {
        var connection = await multiplexer.ConfigureAwait(false);
        RedisKey[] keys = [key,];
        RedisValue[] values = [value,];
        var result = (long)await connection.GetDatabase()
            .ScriptEvaluateAsync(ReleaseScript, keys, values)
            .ConfigureAwait(false);
        if (notifyWaiters && result == 2)
        {
            // Not part of the script, so that a server whose access control list doesn't allow publishing can still
            // release locks; those waiting then find out when they next try
            await connection.GetSubscriber()
                .PublishAsync(GetReleasedChannel(key), RedisValue.EmptyString, CommandFlags.FireAndForget)
                .ConfigureAwait(false);
        }

        return result != 0;
    }

    public async Task<TimeSpan?> GetTimeToLiveAsync(string key)
    {
        var connection = await multiplexer.ConfigureAwait(false);
        return await connection.GetDatabase().KeyTimeToLiveAsync(key).ConfigureAwait(false);
    }

    public async Task<TimeSpan> PingAsync()
    {
        var connection = await multiplexer.ConfigureAwait(false);
        return await connection.GetDatabase().PingAsync().ConfigureAwait(false);
    }

    public async Task<IAsyncDisposable> SubscribeToReleasesAsync(string key, Action onReleased)
    {
        var connection = await multiplexer.ConfigureAwait(false);
        var subscriber = connection.GetSubscriber();
        var channel = GetReleasedChannel(key);
        Action<RedisChannel, RedisValue> handler = (_, _) => onReleased();
        await subscriber.SubscribeAsync(channel, handler).ConfigureAwait(false);
        return new Subscription(subscriber, channel, handler);
    }

    private static RedisChannel GetReleasedChannel(string key) => RedisChannel.Literal($"{key}:released");

    private sealed class Subscription(
        ISubscriber subscriber,
        RedisChannel channel,
        Action<RedisChannel, RedisValue> handler
    ) : IAsyncDisposable
    {
        // Fire and forget: nothing depends on it, and the connection may be down
        public ValueTask DisposeAsync() =>
            new(subscriber.UnsubscribeAsync(channel, handler, CommandFlags.FireAndForget));
    }
}
