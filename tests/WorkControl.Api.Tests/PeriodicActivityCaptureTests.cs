using System.Collections.Concurrent;
using WorkControl.Agent;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class PeriodicActivityCaptureTests
{
    [Fact]
    public async Task Capture_does_not_depend_on_callers_synchronization_context_and_keeps_real_timestamps()
    {
        var timestamps = new ConcurrentQueue<DateTimeOffset>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new ConcurrentQueue<Exception>();
        var sampler = new PeriodicActivityCapture(TimeSpan.FromMilliseconds(20), () =>
        {
            timestamps.Enqueue(DateTimeOffset.UtcNow);
            if (timestamps.Count >= 3) ready.TrySetResult();
        }, errors.Enqueue);
        var previous = SynchronizationContext.Current;
        var blockedUi = new BlockedUi();
        try
        {
            SynchronizationContext.SetSynchronizationContext(blockedUi);
            sampler.Start();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        try { await ready.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { sampler.Stop(); await sampler.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
        Assert.Empty(errors); Assert.Equal(0, blockedUi.Posts);
        var values = timestamps.ToArray(); Assert.True(values.Length >= 3);
        Assert.True(values.Zip(values.Skip(1), (a, b) => b >= a).All(x => x));
        var count = timestamps.Count;
        await Task.Delay(60);
        Assert.Equal(count, timestamps.Count);
    }

    [Fact]
    public async Task Slow_storage_has_one_worker_no_backlog_and_stop_does_not_replay_missed_ticks()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var sampler = new PeriodicActivityCapture(TimeSpan.FromMilliseconds(10), () =>
        {
            Interlocked.Increment(ref calls); entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Synthetic storage gate");
        }, _ => {});
        sampler.Start();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100);
            Assert.Equal(1, Volatile.Read(ref calls));
            sampler.Stop();
        }
        finally { sampler.Stop(); release.Set(); await sampler.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Failed_sample_is_reported_and_next_real_sample_is_still_collected()
    {
        var calls = 0; var errors = new ConcurrentQueue<Exception>();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sampler = new PeriodicActivityCapture(TimeSpan.FromMilliseconds(10), () =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw new IOException("Synthetic storage failure");
            ready.TrySetResult();
        }, errors.Enqueue);
        sampler.Start();
        try { await ready.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { sampler.Stop(); await sampler.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
        Assert.IsType<IOException>(Assert.Single(errors));
    }

    [Fact]
    public async Task Broken_error_notification_does_not_stop_capture_and_keeps_diagnostic_evidence()
    {
        var calls = 0;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sampler = new PeriodicActivityCapture(TimeSpan.FromMilliseconds(10), () =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw new IOException("Synthetic storage failure");
            ready.TrySetResult();
        }, _ => throw new InvalidOperationException("Synthetic closed window"));
        sampler.Start();
        try { await ready.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { sampler.Stop(); await sampler.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
        var error = Assert.IsType<AggregateException>(sampler.LastError);
        Assert.Collection(error.InnerExceptions, x => Assert.IsType<IOException>(x), x => Assert.IsType<InvalidOperationException>(x));
    }

    private sealed class BlockedUi : SynchronizationContext
    {
        public int Posts;
        public override void Post(SendOrPostCallback d, object? state) => Interlocked.Increment(ref Posts);
    }
}
