using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WorkControl.Agent;
using Xunit;

namespace WorkControl.Api.Tests;

public sealed class ExplanationWindowTests
{
    [Fact]
    public Task Empty_answer_does_not_call_storage() => RunSta(async () =>
    {
        var calls = 0;
        var window = Create(_ => { calls++; return Task.FromResult(true); });
        var answer = (TextBox)window.FindName("AnswerBox"); answer.Text = "   ";
        Click(window);
        Assert.Equal(0, calls);
        Assert.NotEmpty(((TextBlock)window.FindName("ErrorText")).Text);
        await Task.CompletedTask;
    });

    [Fact]
    public Task Pending_transaction_prevents_duplicate_saves_and_failure_allows_retry() => RunSta(async () =>
    {
        var calls = 0;
        var transaction = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = Create(_ => { calls++; return transaction.Task; });
        var answer = (TextBox)window.FindName("AnswerBox"); answer.Text = "Синтетический ответ";
        var button = (Button)window.FindName("SaveButton");
        var closed = false; window.Closed += (_, _) => closed = true;
        Click(window); Click(window);
        Assert.Equal(1, calls); Assert.False(button.IsEnabled); Assert.False(answer.IsEnabled); Assert.False(closed);
        transaction.SetException(new IOException("Synthetic transaction failure"));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.False(closed); Assert.True(button.IsEnabled); Assert.True(answer.IsEnabled);
        Assert.NotEmpty(((TextBlock)window.FindName("ErrorText")).Text);
        transaction = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Click(window); Assert.Equal(2, calls); Assert.False(closed);
        transaction.SetResult(true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.True(closed);
    });

    [Fact]
    public Task Close_during_pending_transaction_does_not_discard_answer_or_submit_twice() => RunSta(async () =>
    {
        var calls = 0;
        var transaction = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = Create(_ => { calls++; return transaction.Task; });
        ((TextBox)window.FindName("AnswerBox")).Text = "Синтетический ответ";
        var closed = false;
        window.Closed += (_, _) => closed = true;

        Click(window);
        window.Close();
        Assert.False(closed);
        Assert.Equal(1, calls);

        transaction.SetResult(true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.True(closed);
        Assert.Equal(1, calls);
    });

    private static ExplanationWindow Create(Func<string, Task<bool>> save) => new(
        new IdlePeriod(Guid.NewGuid(), Guid.NewGuid(), "SYNTHETIC", "synthetic", null, null, true, null, null, "pending", null),
        save, () => false);

    private static void Click(ExplanationWindow window) => ((Button)window.FindName("SaveButton"))
        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task RunSta(Func<Task> test)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await test(); done.TrySetResult(); }
                catch (Exception error) { done.TrySetException(error); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Send); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
    }
}
