using RedisDistributedLock.Abstractions;
using System;

namespace RedisDistributedLock;

/// <summary>
///     Uses the maximum interval while executions succeed. After a failure, retries at the minimum interval and backs
///     off exponentially (randomized) up to the maximum interval.
/// </summary>
internal class RandomizedExponentialBackoffStrategy : IDelayStrategy
{
    private const double RandomizationFactor = 0.2;
    private readonly TimeSpan _deltaBackoff;
    private readonly TimeSpan _maximumInterval;
    private readonly TimeSpan _minimumInterval;
    private uint _backoffExponent;
    private TimeSpan _currentInterval;

    public RandomizedExponentialBackoffStrategy(TimeSpan minimumInterval, TimeSpan maximumInterval)
        : this(minimumInterval, maximumInterval, minimumInterval)
    {
    }

    private RandomizedExponentialBackoffStrategy(
        TimeSpan minimumInterval,
        TimeSpan maximumInterval,
        TimeSpan deltaBackoff
    )
    {
        if (minimumInterval.Ticks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minimumInterval), "The TimeSpan must not be negative.");
        }

        if (maximumInterval.Ticks < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumInterval), "The TimeSpan must not be negative.");
        }

        if (minimumInterval.Ticks > maximumInterval.Ticks)
        {
            throw new ArgumentException(
                "The minimumInterval must not be greater than the maximumInterval.",
                nameof(minimumInterval)
            );
        }

        _minimumInterval = minimumInterval;
        _maximumInterval = maximumInterval;
        _deltaBackoff = deltaBackoff;
    }

    public TimeSpan GetNextDelay(bool executionSucceeded)
    {
        if (executionSucceeded)
        {
            // Back to the normal (maximum) interval
            _currentInterval = _maximumInterval;
            _backoffExponent = 0;
        }
        else if (_backoffExponent == 0)
        {
            // First failure after a success: retry as soon as possible
            _currentInterval = _minimumInterval;
            _backoffExponent = 1;
        }
        else if (_currentInterval != _maximumInterval)
        {
            var incrementMsec = RandomNext(1.0 - RandomizationFactor, 1.0 + RandomizationFactor) *
                                Math.Pow(2.0, _backoffExponent - 1) *
                                _deltaBackoff.TotalMilliseconds;
            var backoffInterval = _minimumInterval + TimeSpan.FromMilliseconds(incrementMsec);

            if (backoffInterval < _maximumInterval)
            {
                _currentInterval = backoffInterval;
                _backoffExponent++;
            }
            else
            {
                _currentInterval = _maximumInterval;
            }
        }
        // else do nothing and keep current interval equal to max

        return _currentInterval;
    }

    private static double RandomNext(double minimum, double maximum) =>
        (Random.Shared.NextDouble() * (maximum - minimum)) + minimum;
}
