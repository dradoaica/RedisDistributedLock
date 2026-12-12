using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;

namespace RedisDistributedLock;

/// <summary>
///     The metrics of a lock manager, on the meter <see cref="Name" />, and its traces, on the activity source of the
///     same name.
/// </summary>
internal sealed class LockMetrics : IDisposable
{
    private const string Name = "RedisDistributedLock";
    private const string ManagerTag = "redis_distributed_lock.manager";
    private const string LockIdTag = "redis_distributed_lock.lock_id";
    public const string ResultTag = "redis_distributed_lock.result";

    private static readonly string? Version = typeof(LockMetrics).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion;

    private static readonly ActivitySource ActivitySource = new(Name, Version);
    private readonly Histogram<double> _acquisitionDuration;

    private readonly Counter<long> _acquisitions;
    private readonly Counter<long> _losses;
    private readonly KeyValuePair<string, object?>[] _managerTags;
    private readonly Meter _meter;
    private readonly bool _ownsMeter;
    private readonly Counter<long> _renewals;

    /// <param name="meterFactory">Creates the meter; null for a meter of the lock manager's own.</param>
    /// <param name="managerName">The name the lock manager was registered with, if it was registered with one.</param>
    public LockMetrics(IMeterFactory? meterFactory, string? managerName)
    {
        _managerTags = managerName == null ? [] : [new KeyValuePair<string, object?>(ManagerTag, managerName),];
        if (meterFactory == null)
        {
            _meter = new Meter(Name, Version);
            _ownsMeter = true;
        }
        else
        {
            _meter = meterFactory.Create(
                new MeterOptions(Name)
                {
                    Version = Version,
                }
            );
        }

        _acquisitions = _meter.CreateCounter<long>(
            "redis_distributed_lock.acquisitions",
            "{acquisition}",
            "Attempts to acquire a lock, by result: acquired, or not_acquired when it is held by someone else or a majority of the instances couldn't be reached."
        );
        _acquisitionDuration = _meter.CreateHistogram<double>(
            "redis_distributed_lock.acquisition.duration",
            "s",
            "How long acquiring a lock took, including waiting for it, by result."
        );
        _renewals = _meter.CreateCounter<long>(
            "redis_distributed_lock.renewals",
            "{renewal}",
            "Renewals of a lock, by result: extended, failed (the lock is still valid; retried), or lost."
        );
        _losses = _meter.CreateCounter<long>(
            "redis_distributed_lock.losses",
            "{loss}",
            "Renewable locks lost before they were released: taken by someone else, expired, or stopped by the pre-execute check."
        );
    }

    public void Dispose()
    {
        if (_ownsMeter)
        {
            _meter.Dispose();
        }
    }

    public Activity? StartActivity(string operation, string lockId)
    {
        var activity = ActivitySource.StartActivity($"{Name}.{operation}");
        if (activity != null)
        {
            activity.SetTag(LockIdTag, lockId);
            foreach (var tag in _managerTags)
            {
                activity.SetTag(tag.Key, tag.Value);
            }
        }

        return activity;
    }

    public void RecordAcquisition(bool acquired, TimeSpan duration)
    {
        var tags = CreateTags(ResultTag, acquired ? "acquired" : "not_acquired");
        _acquisitions.Add(1, tags);
        _acquisitionDuration.Record(duration.TotalSeconds, tags);
    }

    public void RecordRenewal(string result) => _renewals.Add(1, CreateTags(ResultTag, result));

    public void RecordLoss() => _losses.Add(1, CreateTags());

    private TagList CreateTags(string? key = null, object? value = null)
    {
        var tags = new TagList(_managerTags);
        if (key != null)
        {
            tags.Add(key, value);
        }

        return tags;
    }
}
