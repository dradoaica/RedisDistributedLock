using RedisDistributedLock.Abstractions;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace RedisDistributedLock;

/// <summary>Represents a timer that executes one task after another in a series.</summary>
internal sealed class TaskSeriesTimer(
    ITaskSeriesCommand? command,
    Task? initialWait,
    Func<CancellationToken, ValueTask<bool>>? preExecuteCheck = null
) : ITaskSeriesTimer
{
    private readonly CancellationTokenSource _cancellationTokenSource = new();
    private readonly ITaskSeriesCommand _command = command ?? throw new ArgumentNullException(nameof(command));
    private readonly Task _initialWait = initialWait ?? throw new ArgumentNullException(nameof(initialWait));
    private bool _disposed;
    private Task? _run;
    private bool _started;
    private bool _stopped;

    public void Start()
    {
        ThrowIfDisposed();

        if (_started)
        {
            throw new InvalidOperationException("The timer has already been started; it cannot be restarted.");
        }

        _run = RunAsync(_cancellationTokenSource.Token);
        _started = true;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();

        if (!_started || _run is null)
        {
            throw new InvalidOperationException("The timer has not yet been started.");
        }

        if (_stopped)
        {
            throw new InvalidOperationException("The timer has already been stopped.");
        }

        _cancellationTokenSource.Cancel();
        return StopAsyncCore(_run, cancellationToken);
    }

    public void Cancel()
    {
        ThrowIfDisposed();
        _cancellationTokenSource.Cancel();
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            // Running callers might still be using the cancellation token.
            // Mark it canceled but don't dispose of the source while the callers are running.
            // Otherwise, callers would receive ObjectDisposedException when calling token.Register.
            // For now, rely on finalization to clean up cancellationTokenSource's wait handle (if allocated).
            _cancellationTokenSource.Cancel();

            _disposed = true;
        }
    }

    private async Task StopAsyncCore(Task running, CancellationToken cancellationToken)
    {
        await Task.Delay(0, cancellationToken).ConfigureAwait(false);
        var cancellationTaskSource = new TaskCompletionSource<object>();

        await using (cancellationToken.Register(() => cancellationTaskSource.TrySetCanceled(cancellationToken)))
        {
            // Wait for all pending command tasks to complete (or cancellation of the token) before returning.
            await Task.WhenAny(running, cancellationTaskSource.Task).ConfigureAwait(false);
        }

        _stopped = true;
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Allow Start to return immediately without waiting for any initial iteration work to start.
            await Task.Yield();

            var wait = _initialWait;

            // Execute tasks one at a time (in a series) until stopped.
            while (!cancellationToken.IsCancellationRequested)
            {
                var cancellationTaskSource = new TaskCompletionSource<object>();

                await using (cancellationToken.Register(() => cancellationTaskSource.TrySetCanceled(cancellationToken)))
                {
                    try
                    {
                        await Task.WhenAny(wait, cancellationTaskSource.Task).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // When Stop fires, don't make it wait for wait before it can return.
                    }
                }

                try
                {
                    if (preExecuteCheck != null &&
                        !cancellationToken.IsCancellationRequested &&
                        !await preExecuteCheck(cancellationToken).ConfigureAwait(false))
                    {
                        // Not StopAsync: it waits for this very task to complete.
                        await _cancellationTokenSource.CancelAsync().ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Ignored: the check logs its own failures
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    var result = await _command.ExecuteAsync(cancellationToken).ConfigureAwait(false);
                    wait = result.Wait;
                }
                catch (OperationCanceledException)
                {
                    // Don't fail the task, throw a background exception, or stop looping when a task cancels.
                }
            }
        }
        catch (Exception)
        {
            // Don't capture the exception as a fault of this Task; that would delay any exception reporting until
            // Stop is called, which might never happen.
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(null);
        }
    }
}
