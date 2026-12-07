using ZDMCPTerm.Core.Models;

namespace ZDMCPTerm.Core.Tests;

/// <summary>Port of <c>Tests/ZDMCPTermCoreTests/SplitLayoutTests.swift</c>.</summary>
public sealed class SplitLayoutTests
{
    [Fact]
    public void SplitsResizesAndCollapsesCleanly()
    {
        Guid p1 = Guid.NewGuid(), s1 = Guid.NewGuid();
        Guid p2 = Guid.NewGuid(), s2 = Guid.NewGuid();
        Guid p3 = Guid.NewGuid(), s3 = Guid.NewGuid();

        SplitNode root = new SplitNode.Leaf(p1, s1);
        var horizontal = root.Splitting(p1, SplitAxis.Horizontal, s2, newPaneId: p2);
        Assert.Equal(2, horizontal.PaneCount);
        Assert.Equal([p1, p2], horizontal.AllPaneIds);
        Assert.Equal(s2, horizontal.SessionIdFor(p2));

        var nested = horizontal.Splitting(p2, SplitAxis.Vertical, s3, newPaneId: p3);
        Assert.Equal(3, nested.PaneCount);
        Assert.Equal([s1, s2, s3], nested.AllSessionIds);

        // Clamp ratio boundaries
        var resized = nested.UpdatingRatio(nested.Id, 0.99);
        var split = Assert.IsType<SplitNode.Split>(resized);
        Assert.Equal(0.85, split.Ratio);

        // Removing p2 collapses the right subtree back to leaf(p3)
        var afterRemove = nested.Removing(p2);
        Assert.Equal([p1, p3], afterRemove!.AllPaneIds);
        Assert.Equal(p3, afterRemove.NeighborPaneId(p1, 1));

        // Removing remaining leaves yields null
        var afterRemoveP3 = afterRemove.Removing(p3);
        Assert.Equal(new SplitNode.Leaf(p1, s1), afterRemoveP3);
        Assert.Null(afterRemoveP3!.Removing(p1));
    }

    [Fact]
    public void NeighborWrapsBothWaysAndTabFallsBackToFirstSession()
    {
        Guid p1 = Guid.NewGuid(), s1 = Guid.NewGuid(), p2 = Guid.NewGuid(), s2 = Guid.NewGuid();
        var tree = new SplitNode.Leaf(p1, s1).Splitting(p1, SplitAxis.Horizontal, s2, newPaneId: p2);
        Assert.Equal(p2, tree.NeighborPaneId(p1, -1));
        Assert.Equal(p1, tree.NeighborPaneId(p2, 1));
        Assert.Null(new SplitNode.Leaf(p1, s1).NeighborPaneId(p1, 1));

        var tab = new WorkspaceTab { RootNode = tree, FocusedPaneId = Guid.NewGuid() };
        Assert.Equal(s1, tab.FocusedSessionId);
        Assert.Equal(s2, (tab with { FocusedPaneId = p2 }).FocusedSessionId);
        Assert.Equal(s2, tab.RootNode.ReplacingSession(p1, s2).SessionIdFor(p1));
    }
}
