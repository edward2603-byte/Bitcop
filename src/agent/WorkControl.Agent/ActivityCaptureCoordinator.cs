namespace WorkControl.Agent;

/// <summary>Persists every sample even while a prior delivery is in progress.</summary>
public sealed class ActivityCaptureCoordinator(LocalEventStore store)
{
    private int _busy;

    public bool IsBusy => Volatile.Read(ref _busy) != 0;

    public bool TryBeginExclusive() => Interlocked.CompareExchange(ref _busy, 1, 0) == 0;

    public bool QueueAndTryBeginDelivery(AgentControlEvent item)
    {
        store.Enqueue(item);
        return TryBeginExclusive();
    }

    public void Complete() => Volatile.Write(ref _busy, 0);
}
