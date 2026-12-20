# RedisDistributedLock (extracted from [redlock-cs](https://github.com/KidFashion/redlock-cs/) and improved)

Distributed locks on Redis or [Valkey](https://valkey.io/) for .NET, using the
[Redlock](https://redis.io/docs/latest/develop/clients/patterns/distributed-locks/) algorithm, with background lease
renewal, waiting for a lock, fencing tokens, a notification when a lock is lost, metrics, traces and a health check.

The library needs nothing beyond `SET NX PX`, Lua scripting and (optionally) pub/sub, and is tested against both Redis
and Valkey. Wherever this document says Redis, Valkey works the same way, with the same connection strings.

## Installation

The packages are published to [GitHub Packages](https://github.com/dradoaica/RedisDistributedLock/packages), which
needs a GitHub token with the `read:packages` scope, even for a public package. Add the feed once, then install:

```bash
dotnet nuget add source https://nuget.pkg.github.com/dradoaica/index.json --name github \
    --username <your GitHub user> --password <token> --store-password-in-clear-text
dotnet add package RedisDistributedLock --source github
# optional: the health check
dotnet add package RedisDistributedLock.HealthChecks --source github
```

## Registration

```csharp
// A single Redis instance
services.AddRedisDistributedLock("localhost:6379");

// Redlock across independent Redis masters: a lock needs a majority of them (here 2 of 3)
services.AddRedisDistributedLock(["redis1:6379", "redis2:6379", "redis3:6379"]);

// Connections you already have; the lock manager doesn't dispose of them
services.AddRedisDistributedLock(options => options.ConnectionMultiplexers.Add(multiplexer));

// ... or one registered in the same container
services.AddRedisDistributedLock((options, serviceProvider) =>
    options.ConnectionMultiplexers.Add(serviceProvider.GetRequiredService<IConnectionMultiplexer>()));

// From configuration, e.g. { "RedisDistributedLock": { "RedisConnectionStrings": [ "redis1:6379", ... ] } }
services.AddRedisDistributedLock(configuration.GetSection("RedisDistributedLock"));
```

The masters must be independent: no replication between them and not nodes of the same cluster. Use an odd number, so
that a majority survives the loss of a minority. A master that is down, at startup or later, doesn't prevent locking as
long as a majority is reachable.

For locks on more than one set of masters, or with different options, register keyed lock managers. Each has its own
options of the same name, and every overload above has a keyed counterpart:

```csharp
services.AddKeyedRedisDistributedLock("orders", options => options.RedisConnectionString = "orders-redis:6379");

public class OrderService([FromKeyedServices("orders")] IDistributedLockManager lockManager) { /* ... */ }
```

## Usage

Resolve `IDistributedLockManager` (a singleton) and pick one of the two kinds of lock.

### A lock that renews itself

For work of unknown duration. The lease is renewed in the background until the handle is disposed, which also releases
the lock:

```csharp
await using var handle = await lockManager.TryCreateRenewableLockHandleAsync(
    "my-resource",
    lockPeriod: TimeSpan.FromSeconds(30), // renewed every 15 seconds
    cancellationToken
);
if (handle == null)
{
    return; // someone else holds the lock
}

// handle.LockLost is canceled if the lock can't be kept: stop working on the resource
using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, handle.LockLost);
await DoWorkAsync(cts.Token);
```

`RenewableLockOptions` changes how the lock is acquired and renewed; every option has a default:

```csharp
await using var handle = await lockManager.TryCreateRenewableLockHandleAsync(
    "my-resource",
    TimeSpan.FromSeconds(30),
    new RenewableLockOptions
    {
        LeasePeriod = TimeSpan.FromSeconds(10), // renewed every 5 seconds
        RetryStrategy = RenewalRetryStrategy.Speedup,
        PreExecuteCheck = async ct => await IsStillNeededAsync(ct),
        WaitTimeout = TimeSpan.FromSeconds(5), // wait for the lock while someone else holds it
    },
    cancellationToken
);
```

- `LeasePeriod` (default: the lock period) must not be longer than the lock period. The lease is renewed every
  `LeasePeriod / 2`, which leaves at least half of the lock period to retry a renewal that fails.
- `RetryStrategy` chooses how failed renewals are retried: `ExponentialBackoff` (the default) retries as soon as
  possible and then backs off exponentially, `Speedup` halves the delay after each failure.
- `PreExecuteCheck` is called before each renewal. Returning `false` stops the renewal and cancels `LockLost`. The lock
  is then left to expire rather than released, which gives you the rest of the lock period to stop. A check that throws
  is logged and doesn't stop the renewal.
- `WaitTimeout` (default: zero) is how long to wait for the lock; see [Waiting for a lock](#waiting-for-a-lock).
- `LockLost` is canceled when the lock is held by someone else, or at the moment it expires without having been renewed
  (e.g. because a majority of the masters stayed unreachable). It is not canceled when you release the lock. Callbacks
  you register on it run on the renewal's thread, so keep them short; one that throws is logged and doesn't affect the
  handle.

The overload of 3.x that takes the lease period, the retry strategy and a synchronous `Func<bool>` check still works.

### A lock with a fixed lifetime

For short work that is sure to finish within `lockPeriod`. Nothing renews this lock; it expires by itself if it isn't
released. Disposing of it releases it:

```csharp
await using var distributedLock = await lockManager.TryLockAsync("my-resource", TimeSpan.FromSeconds(30), cancellationToken);
if (distributedLock != null)
{
    // critical section
}
```

`ReleaseLockAsync` releases it explicitly, e.g. to release it before the end of the scope. `RenewAsync` extends it by
another `lockPeriod`. It returns `false` when the renewal failed but the lock is still valid (try again soon), and throws
`DistributedLockLostException` once the lock is gone.

Both `Try...` methods return `null` when the lock is held by someone else, after a few quick retries. Locks aren't
reentrant: acquiring a lock you already hold fails too.

A lock (`handle.InnerLock` for a renewable one) tells how long it can still be assumed to be held: `IsValid` and
`RemainingValidity`, which is somewhat less than the lock period to allow for clock drift. `LockId` is the id you
passed, `Key` the Redis key that holds the lock.

### Waiting for a lock

Pass a wait timeout to wait while someone else holds the lock, instead of giving up after the quick retries:

```csharp
await using var distributedLock = await lockManager.TryLockAsync(
    "my-resource",
    lockPeriod: TimeSpan.FromSeconds(30),
    waitTimeout: TimeSpan.FromSeconds(10), // or Timeout.InfiniteTimeSpan, until cancellationToken is canceled
    cancellationToken
);
```

It returns `null` if the lock is still held when the wait timeout is up. A waiter subscribes to the lock's release
through Redis pub/sub (the channel is the lock key with `:released` appended), so it tries again as soon as the holder
releases it, and otherwise every second at most, e.g. for a lock that expires. On a server whose access control list
doesn't allow pub/sub, waiting still works, by trying again. Each attempt waits for the masters as `TryLockAsync` does,
so a master that doesn't answer can make it return up to one `InstanceTimeout` after the wait timeout.

### Fencing tokens

A lock is a lease (see [What a lock does and doesn't guarantee](#what-a-lock-does-and-doesnt-guarantee)), so a holder
that was paused can carry on after its lock was lost. A fencing token lets the protected resource reject it: each
acquisition of a lock id gets a greater token, which the holder passes along with its writes, and the resource rejects
a write with a token lower than one it already saw.

```csharp
services.AddRedisDistributedLock("localhost:6379", options => options.EnableFencingTokens = true);

await using var distributedLock = await lockManager.TryLockAsync("orders", TimeSpan.FromSeconds(30), cancellationToken);
await orders.SaveAsync(order, fencingToken: distributedLock!.FencingToken!.Value);
```

Each lock id then has a counter in Redis, next to its lock key (the key with `:fencing` appended, in the same Redis
Cluster hash slot), which never expires. With several masters, the token is the highest of the counters of the masters
that granted the lock; when those differ, a second round trip raises a majority's counters to the token before the lock
is returned, so that any later lock, which is granted by a majority too, gets a greater one. The tokens are as reliable
as Redlock itself: they don't protect against the clocks of the masters running at very different rates.

`FencingToken` is `null` unless fencing tokens are enabled.

### Is a lock held?

`GetLockTimeToLiveAsync` tells how long a lock is still held by anyone, and `IsLockedAsync` whether it is, as far as
the reachable masters tell. They are for diagnostics: the answer can be out of date by the time it arrives, so don't
check before acquiring; just try to acquire.

## Health check

The `RedisDistributedLock.HealthChecks` package checks that the masters can be reached:

```csharp
services.AddHealthChecks().AddRedisDistributedLock(tags: ["ready"]);
// for a keyed lock manager
services.AddHealthChecks().AddRedisDistributedLock("orders-locks", lockManagerName: "orders");
```

It is healthy when every master answers, degraded when only a majority does (locks still work, but one more failure
stops them), and unhealthy (or the `failureStatus` you pass) when fewer do. Its data has each master's round-trip time.
`RedisDistributedLockManager.GetMastersStatusAsync` gives the same information to your own code.

## Metrics, traces and logs

The lock manager records metrics on the meter `RedisDistributedLock`, through the `IMeterFactory` of the container if
there is one, and traces on the activity source of the same name. With OpenTelemetry:

```csharp
services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics.AddMeter("RedisDistributedLock"))
    .WithTracing(tracing => tracing.AddSource("RedisDistributedLock"));
```

| Metric                                        | Unit | Tags     | Description                                                          |
|-----------------------------------------------|------|----------|----------------------------------------------------------------------|
| `redis_distributed_lock.acquisitions`         |      | `result` | Attempts to acquire a lock: `acquired`, or `not_acquired`.           |
| `redis_distributed_lock.acquisition.duration` | s    | `result` | How long acquiring took, including waiting for the lock.             |
| `redis_distributed_lock.renewals`             |      | `result` | Renewals: `extended`, `failed` (still valid, retried) or `lost`.     |
| `redis_distributed_lock.losses`               |      |          | Renewable locks lost before they were released, whatever the reason. |

The tag names are prefixed with `redis_distributed_lock.`. A keyed lock manager adds the tag
`redis_distributed_lock.manager` with its name. The activities `RedisDistributedLock.Acquire`, `.Release` and `.Renew`
have the lock id and the result as tags.

The manager logs through `ILogger<RedisDistributedLockManager>`: unreachable instances at `Debug`, and lost locks,
failed releases and failing callbacks at `Warning`.

## Options

| Option                   | Default               | Description                                                                                                 |
|--------------------------|-----------------------|-------------------------------------------------------------------------------------------------------------|
| `RedisConnectionString`  |                       | Connection string of a Redis master.                                                                        |
| `RedisConnectionStrings` |                       | Connection strings of further independent Redis masters.                                                    |
| `ConnectionMultiplexers` |                       | Existing connections to independent Redis masters, used in addition to the connection strings.              |
| `LockPrefix`             | `lock_`               | Prepended to every lock id to build the Redis key.                                                          |
| `InstanceTimeout`        | `lockPeriod / 4`      | How long to wait for one master before counting it as unreachable. Never more than half of the lock period. |
| `RetryCount`             | `3`                   | How many times acquiring, renewing or releasing is retried when a majority isn't reached.                   |
| `RetryDelay`             | `200ms`               | Upper bound of the random delay before each retry.                                                          |
| `EnableFencingTokens`    | `false`               | Whether locks get a [fencing token](#fencing-tokens).                                                       |
| `TimeProvider`           | `TimeProvider.System` | The clock that lock periods, timeouts and delays are measured with. Replaceable for tests.                  |

Invalid options (no master, a timeout that isn't positive, a negative retry count or delay) throw an
`OptionsValidationException` when the lock manager is created.

Connections created from connection strings are opened in the background, so creating the lock manager doesn't wait for
them. They always use `abortConnect=false` and fail commands right away while disconnected, so that an unreachable
master can't hold up the others. Their client name is `RedisDistributedLockManager`, unless the connection string has a
`name=`. Connections you pass in keep your settings; the `InstanceTimeout` still applies to them.

Each master must be configured only once. A master that is configured twice, e.g. once by name and once by IP address,
would get two votes, so the lock manager compares the run ids of the masters and throws an `InvalidOperationException`
from `Try...` when two of them are the same server.

## What a lock does and doesn't guarantee

A lock is a lease: it is yours only until it expires. A process that is paused for longer than the lock period (a long
garbage collection, a suspended VM) can resume believing that it still holds a lock that someone else has acquired in
the meantime, and `LockLost` can only tell it after the fact. Redlock also assumes that the clocks of the masters run at
roughly the same rate.

So use these locks to avoid doing the same work twice, not as the only protection of data that must never be written
concurrently. For that, also make the protected resource reject stale writers, with a version check or a
[fencing token](#fencing-tokens) (see also
[How to do distributed locking](https://martin.kleppmann.com/2016/02/08/how-to-do-distributed-locking.html)).

## What's new in 3.2.2

3.2.2 is a drop-in update of 3.2.1, with no changes to the public API:

- **Fix**: waiting for a lock no longer turns into a busy loop when a minority of the masters don't have the holder's
  key, e.g. because one restarted without persistence. The waiter was granted the lock by those masters only, gave it
  back, and took that for a release of the lock, so it tried again at once, over and over.
- **Trimming and native AOT**: the assemblies are marked as compatible. Binding the options from configuration still
  isn't, and warns about it.
- **Client name**: a `name=` in a connection string is kept, instead of being replaced by `RedisDistributedLockManager`.
- **Dependencies**: StackExchange.Redis is on 3.6.0.

## What's new in 3.2.1

3.2.1 is a drop-in update of 3.2, with no changes to the public API or behavior:

- **Dependencies**: the Microsoft.Extensions dependencies of both packages are on 10.0.16.

## What's new in 3.2

3.2 is a drop-in update of 3.1: everything it adds is optional, and code written for 3.1 compiles and behaves as before.

- **Waiting for a lock**: `TryLockAsync` with a wait timeout, and `RenewableLockOptions.WaitTimeout`. Waiters are told
  of a release through Redis pub/sub.
- **`await using` on a lock**: `IDistributedLock` is `IAsyncDisposable`; disposing of a lock releases it.
- **Simpler renewable locks**: `TryCreateRenewableLockHandleAsync(lockId, lockPeriod, cancellationToken)`, and an
  overload with `RenewableLockOptions`, whose pre-execute check is asynchronous.
- **Fencing tokens**: `RedisDistributedLockOptions.EnableFencingTokens` and `IDistributedLock.FencingToken`.
- **Is a lock held?**: `GetLockTimeToLiveAsync` and `IsLockedAsync`.
- **Metrics and traces** on the meter and activity source `RedisDistributedLock`, and logs generated at compile time.
- **Health check**: the new `RedisDistributedLock.HealthChecks` package, and
  `RedisDistributedLockManager.GetMastersStatusAsync`.
- **Registration**: keyed lock managers (`AddKeyedRedisDistributedLock`), options from other services
  (`Action<RedisDistributedLockOptions, IServiceProvider>`) and from configuration (`IConfiguration`).
- **Releasing a lock** tells those waiting for it with a `PUBLISH`, sent after the release and without waiting for an
  answer. A lock is released whether or not the server allows it.
- **Dependencies**: StackExchange.Redis 3.5.0, and Microsoft.Extensions.Options.ConfigurationExtensions, for the binding
  from configuration.

The members added to `IDistributedLockManager` and `IDistributedLock` have default implementations, so your own
implementations of these interfaces, if any, keep compiling. Those defaults poll for a lock, block on an asynchronous
pre-execute check, have no fencing token, don't release a lock when it is disposed of, and throw
`NotSupportedException` from `GetLockTimeToLiveAsync`; implement the members to do better.

## What's new in 3.1

3.1 is a drop-in update of 3.0, with no changes to the public API:

- **Fix**: a callback registered on `LockLost` that throws no longer breaks the handle. When the lock expired, such a
  callback used to keep the renewal running, so the handle could hold on to the lock again once the masters were back,
  and disposing of the handle threw and didn't release the lock. The callback's exception is now logged at `Warning`.
- **Dependencies**: Microsoft.Bcl.TimeProvider is no longer used, since .NET 10 has everything it provided. The
  Microsoft.Extensions dependencies stay on the 10.0 versions.
- **Documentation**: every public type and member has XML documentation, for IntelliSense.

## Upgrading from 2.x

3.0 changes the public API and some behavior:

- **Renewal retry strategy**: `TryCreateRenewableLockHandleAsync` takes a `RenewalRetryStrategy` instead of
  `bool linear`. Replace `false` with `RenewalRetryStrategy.ExponentialBackoff` and `true` with
  `RenewalRetryStrategy.Speedup`.
- **Lease period**: `leasePeriod` must not be longer than `lockPeriod` (an `ArgumentException` otherwise).
- **Renewable handle**: dispose of the handle (`await using`) to stop the renewal and release the lock, instead of
  stopping `LeaseRenewalTimer` and calling `ReleaseLockAsync`. `LeaseRenewalTimer` is gone.
- **Internal types**: `RenewableDistributedLockHandle`, `RenewableDistributedLockHandleFactory`, `RenewLeaseCommand`,
  `TaskSeriesTimer`, `LinearSpeedupStrategy` and the `ITaskSeriesTimer`, `ITaskSeriesCommand` and `IDelayStrategy`
  interfaces are no longer public.
- **Lock id**: `IDistributedLock.LockId` and `DistributedLockLostException.LockId` are the id you passed, without the
  prefix; the Redis key is `IDistributedLock.Key`. `IDistributedLock` also has `IsValid` and `RemainingValidity`, which
  your own implementations of the interface, if any, need to add.
- **Redis keys**: the prefix is always prepended. An id that already starts with it, such as `lock_orders`, used to be
  taken as the key itself and now gets the key `lock_lock_orders`: instances running 2.x and 3.x don't exclude each
  other for such ids, so don't mix the versions while such a lock is in use.
- **`LockLost`**: also canceled when `preExecuteCheck` returns `false`, and now at the moment the lock expires instead
  of at the next renewal attempt. No longer canceled when the lock is released through `ReleaseLockAsync` while the
  handle is still renewing.
- **Exceptions**: invalid options throw `OptionsValidationException`, a master configured twice throws
  `InvalidOperationException`, a disposed lock manager throws `ObjectDisposedException` (except from
  `ReleaseLockAsync`), `ReleaseLockAsync` throws `OperationCanceledException` when its token is canceled and
  `ArgumentException` for a lock of another manager.
- **Local bookkeeping**: the lock manager no longer remembers the locks it holds, so a lock that expired without being
  released can be acquired again.
- **Dependencies**: Polly is no longer used; Microsoft.Extensions.Logging.Abstractions and Microsoft.Bcl.TimeProvider
  are.

## Development

See [CONTRIBUTING.md](CONTRIBUTING.md) for how to build and test.
