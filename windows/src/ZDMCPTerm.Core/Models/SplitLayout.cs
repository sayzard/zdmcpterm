namespace ZDMCPTerm.Core.Models;

public enum SplitAxis
{
    /// <summary>Left / right.</summary>
    Horizontal,
    /// <summary>Top / bottom.</summary>
    Vertical,
}

/// <summary>A tab's pane tree: a leaf shows one session, a split holds two subtrees. Immutable; edits return a new tree.</summary>
public abstract record SplitNode
{
    private SplitNode() { }

    public sealed record Leaf(Guid PaneId, Guid SessionId) : SplitNode;

    public sealed record Split(Guid SplitId, SplitAxis Axis, double Ratio, SplitNode First, SplitNode Second) : SplitNode;

    public Guid Id => this switch
    {
        Leaf leaf => leaf.PaneId,
        Split split => split.SplitId,
        _ => throw new InvalidOperationException(),
    };

    public IReadOnlyList<Guid> AllPaneIds => this switch
    {
        Leaf leaf => [leaf.PaneId],
        Split split => [.. split.First.AllPaneIds, .. split.Second.AllPaneIds],
        _ => [],
    };

    public IReadOnlyList<Guid> AllSessionIds => this switch
    {
        Leaf leaf => [leaf.SessionId],
        Split split => [.. split.First.AllSessionIds, .. split.Second.AllSessionIds],
        _ => [],
    };

    public int PaneCount => AllPaneIds.Count;

    public Guid? SessionIdFor(Guid paneId) => this switch
    {
        Leaf leaf => leaf.PaneId == paneId ? leaf.SessionId : null,
        Split split => split.First.SessionIdFor(paneId) ?? split.Second.SessionIdFor(paneId),
        _ => null,
    };

    public Guid? FirstPaneIdFor(Guid sessionId) => this switch
    {
        Leaf leaf => leaf.SessionId == sessionId ? leaf.PaneId : null,
        Split split => split.First.FirstPaneIdFor(sessionId) ?? split.Second.FirstPaneIdFor(sessionId),
        _ => null,
    };

    public SplitNode Splitting(Guid paneId, SplitAxis axis, Guid newSessionId, Guid? newPaneId = null, double ratio = 0.5)
    {
        var clamped = ClampRatio(ratio);
        var addedPane = newPaneId ?? Guid.NewGuid();
        return this switch
        {
            Leaf leaf when leaf.PaneId == paneId => new Split(Guid.NewGuid(), axis, clamped, this, new Leaf(addedPane, newSessionId)),
            Split split => split with
            {
                First = split.First.Splitting(paneId, axis, newSessionId, addedPane, clamped),
                Second = split.Second.Splitting(paneId, axis, newSessionId, addedPane, clamped),
            },
            _ => this,
        };
    }

    /// <summary>The tree without <paramref name="paneId"/>; a split left with one side collapses into it. Null when nothing is left.</summary>
    public SplitNode? Removing(Guid paneId)
    {
        switch (this)
        {
            case Leaf leaf:
                return leaf.PaneId == paneId ? null : this;
            case Split split:
                var first = split.First.Removing(paneId);
                var second = split.Second.Removing(paneId);
                if (first is null) return second;
                if (second is null) return first;
                return split with { First = first, Second = second };
            default:
                return this;
        }
    }

    public SplitNode UpdatingRatio(Guid splitId, double ratio)
    {
        var clamped = ClampRatio(ratio);
        return this switch
        {
            Split split => split with
            {
                Ratio = split.SplitId == splitId ? clamped : split.Ratio,
                First = split.First.UpdatingRatio(splitId, clamped),
                Second = split.Second.UpdatingRatio(splitId, clamped),
            },
            _ => this,
        };
    }

    public SplitNode ReplacingSession(Guid paneId, Guid newSessionId) => this switch
    {
        Leaf leaf => leaf.PaneId == paneId ? leaf with { SessionId = newSessionId } : leaf,
        Split split => split with
        {
            First = split.First.ReplacingSession(paneId, newSessionId),
            Second = split.Second.ReplacingSession(paneId, newSessionId),
        },
        _ => this,
    };

    /// <summary>The pane <paramref name="offset"/> places away in reading order, wrapping around; null with one pane.</summary>
    public Guid? NeighborPaneId(Guid currentPaneId, int offset)
    {
        var panes = AllPaneIds;
        if (panes.Count <= 1) return null;
        var index = panes.ToList().IndexOf(currentPaneId);
        if (index < 0) return null;
        var next = ((index + offset) % panes.Count + panes.Count) % panes.Count;
        return panes[next];
    }

    public static double ClampRatio(double value) => Math.Min(Math.Max(value, 0.15), 0.85);
}

public sealed record WorkspaceTab
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string? CustomTitle { get; init; }
    public required SplitNode RootNode { get; init; }
    public required Guid FocusedPaneId { get; init; }

    /// <summary>A tab with one pane showing <paramref name="sessionId"/>.</summary>
    public static WorkspaceTab ForSession(Guid sessionId, Guid? paneId = null, string? customTitle = null)
    {
        var pane = paneId ?? Guid.NewGuid();
        return new WorkspaceTab { CustomTitle = customTitle, RootNode = new SplitNode.Leaf(pane, sessionId), FocusedPaneId = pane };
    }

    public Guid? FocusedSessionId
    {
        get
        {
            if (RootNode.SessionIdFor(FocusedPaneId) is { } focused) return focused;
            var sessions = RootNode.AllSessionIds;
            return sessions.Count > 0 ? sessions[0] : null;
        }
    }
}
