using RedisDistributedLock.Abstractions;
using System;

namespace RedisDistributedLock;

/// <summary>
///     Uses the normal interval while executions succeed. Each failure divides the interval by the speedup divisor,
///     down to the minimum interval.
/// </summary>
internal class LinearSpeedupStrategy : IDelayStrategy
{
    private readonly int _failureSpeedupDivisor;
    private readonly TimeSpan _minimumInterval;
    private readonly TimeSpan _normalInterval;
    private TimeSpan _currentInterval;

    public LinearSpeedupStrategy(TimeSpan normalInterval, TimeSpan minimumInterval, int failureSpeedupDivisor = 2)
    {
        if (normalInterval.Ticks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(normalInterval), "The TimeSpan must not be negative.");
        }

        if (minimumInterval.Ticks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumInterval), "The TimeSpan must not be negative.");
        }

        if (minimumInterval.Ticks > normalInterval.Ticks)
        {
            throw new ArgumentException(
                "The minimumInterval must not be greater than the normalInterval.",
                nameof(minimumInterval)
            );
        }

        if (failureSpeedupDivisor < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(failureSpeedupDivisor),
                "The failureSpeedupDivisor must not be less than 1."
            );
        }

        _normalInterval = normalInterval;
        _minimumInterval = minimumInterval;
        _failureSpeedupDivisor = failureSpeedupDivisor;
        _currentInterval = normalInterval;
    }

    public TimeSpan GetNextDelay(bool executionSucceeded)
    {
        if (executionSucceeded)
        {
            _currentInterval = _normalInterval;
        }
        else
        {
            var speedupInterval = new TimeSpan(_currentInterval.Ticks / _failureSpeedupDivisor);
            _currentInterval = Max(speedupInterval, _minimumInterval);
        }

        return _currentInterval;
    }

    private static TimeSpan Max(TimeSpan x, TimeSpan y) => x.Ticks > y.Ticks ? x : y;
}
