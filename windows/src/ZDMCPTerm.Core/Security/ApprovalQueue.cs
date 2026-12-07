namespace ZDMCPTerm.Core.Security;

/// <summary>
/// Requests waiting for the user, shared by <see cref="MCPApprovalManager"/> and
/// <see cref="SpecialKeyApprovalManager"/> (two separate queues; they only share this code).
/// </summary>
/// <remarks>
/// Each request is resolved exactly once: by the user, or with <c>timedOut</c> when its timeout passes, whichever
/// comes first. The waiter is registered before <see cref="Requested"/> is raised, so a handler may resolve the
/// request at once (on macOS that request would wait for its timeout). Events are raised after the lock is released,
/// on the thread that resolved the request (a timer thread for a timeout); the awaiting task continues afterwards,
/// never inline.
/// </remarks>
internal sealed class ApprovalQueue<TRequest, TDecision>
    where TRequest : class
{
    /// <summary>The longest timeout a timer accepts (about 49 days).</summary>
    private const int MaxTimeoutSeconds = 4_294_967;

    private readonly Lock _gate;
    private readonly TimeProvider _time;
    private readonly Func<TRequest, Guid> _idOf;
    private readonly Func<TRequest, int> _timeoutSecondsOf;
    private readonly TDecision _timedOut;
    private readonly Action _changed;
    private readonly List<Guid> _order = [];
    private readonly Dictionary<Guid, Waiter> _waiters = [];

    /// <param name="gate">The owner's lock, so <see cref="Resolve"/> can update the owner's grants atomically.</param>
    public ApprovalQueue(Lock gate, TimeProvider time, Func<TRequest, Guid> idOf, Func<TRequest, int> timeoutSecondsOf,
        TDecision timedOut, Action changed)
    {
        _gate = gate;
        _time = time;
        _idOf = idOf;
        _timeoutSecondsOf = timeoutSecondsOf;
        _timedOut = timedOut;
        _changed = changed;
    }

    public event Action<TRequest>? Requested;

    public event Action<TRequest, TDecision>? Resolved;

    /// <summary>The waiting requests, oldest first.</summary>
    public IReadOnlyList<TRequest> Pending
    {
        get
        {
            lock (_gate) return [.. _order.Select(id => _waiters[id].Request)];
        }
    }

    /// <exception cref="InvalidOperationException">A request with the same id is already waiting.</exception>
    public Task<TDecision> RequestAsync(TRequest request)
    {
        var id = _idOf(request);
        var completion = new TaskCompletionSource<TDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_waiters.ContainsKey(id))
            {
                throw new InvalidOperationException($"approval request {id} is already waiting");
            }
            var timeout = TimeSpan.FromSeconds(Math.Clamp(_timeoutSecondsOf(request), 1, MaxTimeoutSeconds));
            // The callback takes the lock, so it cannot run before the waiter below is stored.
            var timer = _time.CreateTimer(_ => Resolve(id, _timedOut), null, timeout, Timeout.InfiniteTimeSpan);
            _waiters[id] = new Waiter(request, completion, timer);
            _order.Add(id);
        }
        Requested?.Invoke(request);
        _changed();
        return completion.Task;
    }

    /// <summary>
    /// Resolves a waiting request. <paramref name="whileLocked"/> runs under the owner's lock before the request
    /// leaves the queue, and only if it was still waiting.
    /// </summary>
    /// <returns><c>false</c> if the request was not waiting (already resolved, timed out, or unknown).</returns>
    public bool Resolve(Guid id, TDecision decision, Action<TRequest>? whileLocked = null)
    {
        Waiter? waiter;
        lock (_gate)
        {
            if (!_waiters.Remove(id, out waiter)) return false;
            _order.Remove(id);
            whileLocked?.Invoke(waiter.Request);
        }
        waiter.Timer.Dispose();
        try
        {
            Resolved?.Invoke(waiter.Request, decision);
            _changed();
        }
        finally
        {
            waiter.Completion.TrySetResult(decision);
        }
        return true;
    }

    private sealed record Waiter(TRequest Request, TaskCompletionSource<TDecision> Completion, ITimer Timer);
}
