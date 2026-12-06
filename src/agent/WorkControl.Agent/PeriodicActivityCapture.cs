namespace WorkControl.Agent;

/// <summary>One session-local capture worker, independent of the WPF dispatcher.
/// Slow storage coalesces ticks; it never creates fabricated past observations.</summary>
public sealed class PeriodicActivityCapture(TimeSpan interval, Action capture, Action<Exception> reportError)
{
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private Task? _worker;
    private bool _stopped;
    private Exception? _lastError;
    // Keep diagnostic evidence even when the window can no longer receive notifications.
    public Exception? LastError => Volatile.Read(ref _lastError);
    public Task Completion { get { lock (_gate) return _worker ?? Task.CompletedTask; } }

    public void Start()
    {
        lock (_gate)
        {
            if (_worker is not null || _stopped) throw new InvalidOperationException("Сбор уже запущен или остановлен.");
            _worker = Task.Run(RunAsync);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true;
            _stop.Cancel();
            if (_worker is null) _stop.Dispose();
        }
    }

    private async Task RunAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                if (_stop.IsCancellationRequested) break;
                try { capture(); }
                catch (Exception error)
                {
                    Volatile.Write(ref _lastError, error);
                    try { reportError(error); }
                    catch (Exception notificationError)
                    {
                        // UI teardown must not kill the independent capture worker.
                        Volatile.Write(ref _lastError, new AggregateException(error, notificationError));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally { lock (_gate) { _stopped = true; _stop.Dispose(); } }
    }
}
