namespace ZDMCPTerm.Core.Threading;

/// <summary>
/// The one thread an object belongs to, as the macOS app's session objects belong to the main actor: every member
/// is called there, so the object needs no locks, and work from other threads (a program's output, its exit) is
/// posted to that thread's <see cref="SynchronizationContext"/>.
/// </summary>
/// <remarks>
/// The check runs in release builds too. A call from another thread is a bug that would otherwise corrupt state
/// silently: an MCP server started without the UI thread's scheduler, or an <c>await</c> that left the UI thread.
/// </remarks>
public sealed class ThreadAffinity
{
    private readonly int _threadId = Environment.CurrentManagedThreadId;
    private readonly SynchronizationContext _context;

    /// <param name="context">The context of the calling thread, such as the UI thread's dispatcher context.</param>
    public ThreadAffinity(SynchronizationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    public bool IsCurrentThread => Environment.CurrentManagedThreadId == _threadId;

    /// <exception cref="InvalidOperationException">Called from another thread.</exception>
    public void Verify()
    {
        if (!IsCurrentThread)
        {
            throw new InvalidOperationException(
                $"called on thread {Environment.CurrentManagedThreadId}; this object belongs to thread {_threadId}");
        }
    }

    /// <summary>Runs <paramref name="action"/> later on the owning thread. Any thread.</summary>
    public void Post(Action action) => _context.Post(static state => ((Action)state!)(), action);
}
