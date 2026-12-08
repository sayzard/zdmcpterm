using System.Collections.Concurrent;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// A thread that runs posted work one item at a time, in order, through its own <see cref="SynchronizationContext"/>:
/// the app's UI thread in tests of objects that belong to it. Test bodies run on it with <see cref="RunAsync"/>;
/// their awaits come back to it, as they do on the UI thread.
/// </summary>
internal sealed class TestUIThread : IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
    private readonly Thread _thread;
    private readonly QueueContext _context;
    private readonly ConcurrentQueue<Exception> _failures = new();

    public TestUIThread()
    {
        _context = new QueueContext(this);
        _thread = new Thread(Pump) { IsBackground = true, Name = "test UI thread" };
        _thread.Start();
    }

    public SynchronizationContext Context => _context;

    /// <summary>Runs <paramref name="body"/> on the thread and completes when it does, with its exception if any.</summary>
    public Task RunAsync(Func<Task> body)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The test's context (TestContext.Current and the like) flows to the thread.
        var flow = ExecutionContext.Capture()!;
        _context.Post(_ => ExecutionContext.Run(flow, async _ =>
        {
            try
            {
                await body();
                done.SetResult();
            }
            catch (Exception error)
            {
                done.SetException(error);
            }
        }, null), null);
        return done.Task;
    }

    /// <summary>Runs <paramref name="action"/> on the thread and waits for it. Not from the thread itself.</summary>
    public void Invoke(Action action)
    {
        if (Environment.CurrentManagedThreadId == _thread.ManagedThreadId) throw new InvalidOperationException("Invoke from the UI thread itself");
        Exception? failure = null;
        using var done = new ManualResetEventSlim();
        _context.Post(_ =>
        {
            try
            {
                action();
            }
            catch (Exception error)
            {
                failure = error;
            }
            done.Set();
        }, null);
        if (!done.Wait(TimeSpan.FromSeconds(60))) throw new TimeoutException("the test UI thread did not run the action");
        if (failure is not null) throw new AggregateException(failure);
    }

    /// <summary>Stops the thread; throws what posted work threw, which would have reached the app's dispatcher.</summary>
    public void Dispose()
    {
        _queue.CompleteAdding();
        _thread.Join(TimeSpan.FromSeconds(10));
        _queue.Dispose();
        if (!_failures.IsEmpty) throw new AggregateException("work posted to the UI thread threw", _failures);
    }

    private void Pump()
    {
        SynchronizationContext.SetSynchronizationContext(_context);
        foreach (var (callback, state) in _queue.GetConsumingEnumerable())
        {
            try
            {
                callback(state);
            }
            catch (Exception error)
            {
                _failures.Enqueue(error);
            }
        }
    }

    private sealed class QueueContext(TestUIThread owner) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                owner._queue.Add((d, state));
            }
            catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
            {
                // The thread has stopped: work posted after the test is dropped, as when the app quits.
            }
        }

        public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException("the UI thread is never waited on");

        public override SynchronizationContext CreateCopy() => this;
    }
}
