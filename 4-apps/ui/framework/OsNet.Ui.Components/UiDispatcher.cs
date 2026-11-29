using Microsoft.AspNetCore.Components;

namespace OsNet.Ui.Components;

/// <summary>
/// Razor's dispatcher on the UI thread (Components-Plan.md §4.1): work from the UI thread runs at once; work from any other
/// thread (an async handler's continuation) waits in a queue that <see cref="Drain"/> runs on the UI thread, before a frame.
/// </summary>
/// <remarks>
/// While the dispatcher runs components' work (<see cref="Enter"/>), its synchronization context is current, so an await in
/// a handler or lifecycle method continues through the queue on the UI thread, as Blazor's own dispatcher arranges.
/// </remarks>
public sealed class UiDispatcher : Dispatcher
{
    private readonly Thread _thread = Thread.CurrentThread;
    private readonly Queue<Action> _queue = new Queue<Action>();
    private readonly SynchronizationContext _context;

    public UiDispatcher() => _context = new QueueContext(this);

    private sealed class QueueContext(UiDispatcher dispatcher) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object state) => dispatcher.Enqueue(() => callback(state));

        public override void Send(SendOrPostCallback callback, object state)
        {
            if (dispatcher.CheckAccess())
                callback(state);
            else
                dispatcher.InvokeAsync(() => callback(state)).Wait();
        }

        public override SynchronizationContext CreateCopy() => this;
    }

    /// <summary>Makes the dispatcher's synchronization context current until the returned scope is disposed.</summary>
    public Scope Enter()
    {
        SynchronizationContext previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(_context);
        return new Scope(previous);
    }

    public readonly struct Scope(SynchronizationContext previous) : IDisposable
    {
        public void Dispose() => SynchronizationContext.SetSynchronizationContext(previous);
    }

    public override bool CheckAccess() => Thread.CurrentThread == _thread;

    /// <summary>Runs what other threads queued; on the UI thread.</summary>
    public void Drain()
    {
        using Scope scope = Enter();
        while (true)
        {
            Action work;
            lock (_queue)
            {
                if (_queue.Count == 0)
                    return;
                work = _queue.Dequeue();
            }
            work();
        }
    }

    public override Task InvokeAsync(Action workItem)
    {
        if (CheckAccess())
        {
            workItem();
            return Task.CompletedTask;
        }
        var done = new TaskCompletionSource();
        Enqueue(() =>
        {
            try
            {
                workItem();
                done.SetResult();
            }
            catch (Exception e)
            {
                done.SetException(e);
            }
        });
        return done.Task;
    }

    public override Task InvokeAsync(Func<Task> workItem)
    {
        if (CheckAccess())
            return workItem();
        var done = new TaskCompletionSource();
        Enqueue(() => workItem().ContinueWith(t => Complete(t, done), TaskScheduler.Default));
        return done.Task;
    }

    public override Task<TResult> InvokeAsync<TResult>(Func<TResult> workItem)
    {
        if (CheckAccess())
            return Task.FromResult(workItem());
        var done = new TaskCompletionSource<TResult>();
        Enqueue(() =>
        {
            try
            {
                done.SetResult(workItem());
            }
            catch (Exception e)
            {
                done.SetException(e);
            }
        });
        return done.Task;
    }

    public override Task<TResult> InvokeAsync<TResult>(Func<Task<TResult>> workItem)
    {
        if (CheckAccess())
            return workItem();
        var done = new TaskCompletionSource<TResult>();
        Enqueue(() => workItem().ContinueWith(t =>
        {
            if (t.IsFaulted)
                done.SetException(t.Exception!.InnerExceptions);
            else if (t.IsCanceled)
                done.SetCanceled();
            else
                done.SetResult(t.Result);
        }, TaskScheduler.Default));
        return done.Task;
    }

    private void Enqueue(Action work)
    {
        lock (_queue)
            _queue.Enqueue(work);
    }

    private static void Complete(Task task, TaskCompletionSource done)
    {
        if (task.IsFaulted)
            done.SetException(task.Exception!.InnerExceptions);
        else if (task.IsCanceled)
            done.SetCanceled();
        else
            done.SetResult();
    }
}
