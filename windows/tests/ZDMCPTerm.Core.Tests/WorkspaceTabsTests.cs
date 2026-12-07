using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// The tab bookkeeping of the macOS <c>AppCoordinator</c>, which has no Swift tests; the expectations follow its code.
/// Sessions are bare ids, so this runs on every system.
/// </summary>
public sealed class WorkspaceTabsTests
{
    private static readonly Guid GroupA = Guid.NewGuid();
    private static readonly Guid GroupB = Guid.NewGuid();

    /// <summary>A tab for each session in <paramref name="groupId"/>, in order.</summary>
    private static (WorkspaceTabs Tabs, List<Guid> TabIds) WithTabs(Guid groupId, params Guid[] sessions)
    {
        var tabs = new WorkspaceTabs();
        foreach (var session in sessions) tabs.EnsureShowing(session, groupId, focus: false);
        return (tabs, [.. tabs.TabsIn(groupId).Select(tab => tab.Id)]);
    }

    [Fact]
    public void ANewSessionGetsATabAndOnlyAFocusedOneTakesTheSelection()
    {
        Guid s1 = Guid.NewGuid(), s2 = Guid.NewGuid(), s3 = Guid.NewGuid();
        var tabs = new WorkspaceTabs();
        tabs.EnsureShowing(s1, GroupA, focus: false);
        var first = Assert.Single(tabs.TabsIn(GroupA));
        // The group's first tab is its selected one, but the group is not chosen.
        Assert.Equal(first.Id, tabs.SelectedTabId(GroupA));
        Assert.Null(tabs.SelectedGroupId);

        tabs.EnsureShowing(s2, GroupA, focus: false);
        Assert.Equal(first.Id, tabs.SelectedTabId(GroupA));

        tabs.EnsureShowing(s3, GroupB, focus: true);
        Assert.Equal(GroupB, tabs.SelectedGroupId);
        Assert.Equal(s3, tabs.SelectedTab(GroupB)!.FocusedSessionId);
        Assert.Equal([s1, s2], tabs.TabsIn(GroupA).Select(tab => tab.FocusedSessionId));
    }

    [Fact]
    public void AShownSessionIsFocusedInItsTabNotAddedAgain()
    {
        Guid s1 = Guid.NewGuid(), s2 = Guid.NewGuid(), s3 = Guid.NewGuid();
        var (tabs, ids) = WithTabs(GroupA, s1, s2);
        Assert.True(tabs.SplitSelectedTab(GroupA, SplitAxis.Horizontal, s3));
        var split = tabs.Tab(ids[0])!;
        Assert.Equal(s3, split.FocusedSessionId);

        var version = tabs.Version;
        tabs.EnsureShowing(s1, GroupB, focus: false);
        Assert.Equal(version, tabs.Version);
        Assert.Empty(tabs.TabsIn(GroupB));

        tabs.EnsureShowing(s1, GroupB, focus: true);
        Assert.Equal(GroupA, tabs.SelectedGroupId);
        Assert.Equal(ids[0], tabs.SelectedTabId(GroupA));
        Assert.Equal(s1, tabs.Tab(ids[0])!.FocusedSessionId);
        Assert.Equal(2, tabs.TabsIn(GroupA).Count);
    }

    [Fact]
    public void RemovingASessionCollapsesSplitsAndDropsEmptyTabs()
    {
        Guid s1 = Guid.NewGuid(), s2 = Guid.NewGuid(), s3 = Guid.NewGuid();
        var (tabs, ids) = WithTabs(GroupA, s1, s2);
        tabs.Select(ids[0]);
        tabs.SplitSelectedTab(GroupA, SplitAxis.Vertical, s3);

        // The focused pane goes: the first remaining pane takes focus.
        tabs.RemoveSession(s3);
        var collapsed = tabs.Tab(ids[0])!;
        Assert.IsType<SplitNode.Leaf>(collapsed.RootNode);
        Assert.Equal(s1, collapsed.FocusedSessionId);

        // The shown tab goes: the last remaining tab is shown.
        tabs.RemoveSession(s1);
        Assert.Equal([ids[1]], tabs.TabsIn(GroupA).Select(tab => tab.Id));
        Assert.Equal(ids[1], tabs.SelectedTabId(GroupA));

        tabs.RemoveSession(s2);
        Assert.True(tabs.IsEmpty);
        Assert.Null(tabs.SelectedTabId(GroupA));

        var version = tabs.Version;
        tabs.RemoveSession(s2);
        Assert.Equal(version, tabs.Version);
    }

    [Fact]
    public void ClosingAPaneReturnsItsSessionOnlyWhenNothingElseShowsIt()
    {
        Guid s1 = Guid.NewGuid(), s2 = Guid.NewGuid();
        var (tabs, ids) = WithTabs(GroupA, s1, s2);
        tabs.Select(ids[0]);
        // The same session in a second pane, as a split of an existing session could show it.
        tabs.SplitSelectedTab(GroupA, SplitAxis.Horizontal, s1);
        var tab = tabs.Tab(ids[0])!;
        var (firstPane, secondPane) = (tab.RootNode.AllPaneIds[0], tab.RootNode.AllPaneIds[1]);

        Assert.Null(tabs.ClosePane(secondPane, ids[0]));
        Assert.Equal(firstPane, tabs.Tab(ids[0])!.FocusedPaneId);
        Assert.Equal(s1, tabs.ClosePane(firstPane, ids[0]));

        // The closed tab was shown: its right-hand neighbor is shown now.
        Assert.Equal([ids[1]], tabs.TabsIn(GroupA).Select(t => t.Id));
        Assert.Equal(ids[1], tabs.SelectedTabId(GroupA));
        Assert.Null(tabs.ClosePane(Guid.NewGuid(), Guid.NewGuid()));
    }

    [Fact]
    public void ClosingATabReturnsTheSessionsNoOtherTabShows()
    {
        Guid s1 = Guid.NewGuid(), s2 = Guid.NewGuid(), s3 = Guid.NewGuid();
        var (tabs, ids) = WithTabs(GroupA, s1, s2, s3);
        tabs.Select(ids[2]);
        tabs.SplitSelectedTab(GroupA, SplitAxis.Horizontal, s1);

        Assert.Equal([s3], tabs.CloseTab(ids[2]));
        // The last tab was shown: the new last one is.
        Assert.Equal(ids[1], tabs.SelectedTabId(GroupA));
        Assert.Equal([s1], tabs.CloseTab(ids[0]));
        Assert.Empty(tabs.CloseTab(ids[0]));
    }

    [Fact]
    public void SplittingNeedsAShownTabAndFocusesTheNewPane()
    {
        Guid s1 = Guid.NewGuid(), s2 = Guid.NewGuid(), s3 = Guid.NewGuid();
        var tabs = new WorkspaceTabs();
        Assert.False(tabs.SplitSelectedTab(GroupA, SplitAxis.Horizontal, s1));
        Assert.True(tabs.IsEmpty);

        var (withTabs, ids) = WithTabs(GroupA, s1, s2);
        Assert.True(withTabs.SplitSelectedTab(GroupA, SplitAxis.Vertical, s3));
        var tab = withTabs.Tab(ids[0])!;
        var split = Assert.IsType<SplitNode.Split>(tab.RootNode);
        Assert.Equal(SplitAxis.Vertical, split.Axis);
        Assert.Equal(0.5, split.Ratio);
        Assert.Equal([s1, s3], tab.RootNode.AllSessionIds);
        Assert.Equal(s3, tab.FocusedSessionId);

        withTabs.UpdateSplitRatio(split.SplitId, 0.99, ids[0]);
        Assert.Equal(0.85, Assert.IsType<SplitNode.Split>(withTabs.Tab(ids[0])!.RootNode).Ratio);
    }

    [Fact]
    public void FocusFromAViewFollowsOnlyInTheShownTab()
    {
        Guid s1 = Guid.NewGuid(), s2 = Guid.NewGuid(), s3 = Guid.NewGuid();
        var (tabs, ids) = WithTabs(GroupA, s1, s2);
        tabs.SplitSelectedTab(GroupA, SplitAxis.Horizontal, s3);

        tabs.SyncFocus(GroupA, s1);
        Assert.Equal(s1, tabs.Tab(ids[0])!.FocusedSessionId);
        var version = tabs.Version;
        tabs.SyncFocus(GroupA, s1);
        // A session in another tab, or a group without tabs: nothing changes.
        tabs.SyncFocus(GroupA, s2);
        tabs.SyncFocus(GroupB, s2);
        Assert.Equal(version, tabs.Version);

        var paneOfS3 = tabs.Tab(ids[0])!.RootNode.FirstPaneIdFor(s3)!.Value;
        Assert.Equal(s3, tabs.FocusPane(paneOfS3, ids[0]));
        Assert.Equal(GroupA, tabs.SelectedGroupId);
        Assert.Equal(s3, tabs.Tab(ids[0])!.FocusedSessionId);
    }

    [Fact]
    public void TabsMoveWithinTheirGroupAndNeighborsWrap()
    {
        Guid s1 = Guid.NewGuid(), s2 = Guid.NewGuid(), s3 = Guid.NewGuid(), s4 = Guid.NewGuid();
        var (tabs, ids) = WithTabs(GroupA, s1, s2, s3);
        tabs.EnsureShowing(s4, GroupB, focus: false);
        var other = tabs.TabsIn(GroupB)[0].Id;

        tabs.MoveTab(ids[2], ids[0]);
        Assert.Equal([ids[2], ids[0], ids[1]], tabs.TabsIn(GroupA).Select(tab => tab.Id));
        var version = tabs.Version;
        tabs.MoveTab(ids[0], other);
        tabs.MoveTab(ids[0], ids[0]);
        Assert.Equal(version, tabs.Version);

        // ids[0] is selected, second in order now.
        Assert.Equal(ids[1], tabs.AdjacentTabId(GroupA, 1));
        Assert.Equal(ids[2], tabs.AdjacentTabId(GroupA, -1));
        Assert.Equal(ids[0], tabs.AdjacentTabId(GroupA, 3));
        Assert.Null(tabs.AdjacentTabId(GroupB, 1));
        Assert.Equal(ids[1], tabs.TabIdAt(GroupA, 2));
        Assert.Null(tabs.TabIdAt(GroupA, 3));
        Assert.Null(tabs.TabIdAt(GroupA, -1));
    }

    [Fact]
    public void ATerminalsTabsFollowItToAnotherGroup()
    {
        Guid mine1 = Guid.NewGuid(), mine2 = Guid.NewGuid(), other = Guid.NewGuid();
        var (tabs, ids) = WithTabs(GroupA, mine1, other, mine2);
        tabs.Select(ids[2]);
        // A tab mixing the terminal's sessions with another's stays.
        tabs.Select(ids[1]);
        tabs.SplitSelectedTab(GroupA, SplitAxis.Horizontal, mine1);
        tabs.Select(ids[2]);
        HashSet<Guid> mine = [mine1, mine2];

        tabs.MoveTabsOfProfile(GroupA, GroupB, mine.Contains);
        Assert.Equal([ids[1]], tabs.TabsIn(GroupA).Select(tab => tab.Id));
        Assert.Equal(ids[1], tabs.SelectedTabId(GroupA));
        Assert.Equal([ids[0], ids[2]], tabs.TabsIn(GroupB).Select(tab => tab.Id));
        Assert.Equal(ids[0], tabs.SelectedTabId(GroupB));

        var version = tabs.Version;
        tabs.MoveTabsOfProfile(GroupA, GroupB, mine.Contains);
        tabs.MoveTabsOfProfile(GroupB, GroupB, mine.Contains);
        Assert.Equal(version, tabs.Version);

        tabs.RemoveGroup(GroupB);
        Assert.Empty(tabs.TabsIn(GroupB));
        Assert.Null(tabs.SelectedTabId(GroupB));
    }

    [Fact]
    public void ATabIsTitledByItsSessions()
    {
        Guid s1 = Guid.NewGuid(), s2 = Guid.NewGuid(), s3 = Guid.NewGuid();
        var (tabs, ids) = WithTabs(GroupA, s1);
        Dictionary<Guid, string> labels = new() { [s1] = "web", [s3] = "db" };
        string? Label(Guid session) => labels.GetValueOrDefault(session);

        Assert.Equal("web", WorkspaceTabs.Title(tabs.Tab(ids[0])!, Label));
        tabs.SplitSelectedTab(GroupA, SplitAxis.Horizontal, s2);
        Assert.Equal("web", WorkspaceTabs.Title(tabs.Tab(ids[0])!, Label));
        tabs.SplitSelectedTab(GroupA, SplitAxis.Horizontal, s3);
        Assert.Equal("web +1", WorkspaceTabs.Title(tabs.Tab(ids[0])!, Label));
        Assert.Equal("Terminal", WorkspaceTabs.Title(tabs.Tab(ids[0])!, _ => null));
        Assert.Equal("mine", WorkspaceTabs.Title(tabs.Tab(ids[0])! with { CustomTitle = "mine" }, Label));
        Assert.Equal("web +1", WorkspaceTabs.Title(tabs.Tab(ids[0])! with { CustomTitle = "" }, Label));
    }

    [Fact]
    public void SelectingWhatIsSelectedChangesNothing()
    {
        Guid s1 = Guid.NewGuid();
        var (tabs, ids) = WithTabs(GroupA, s1);
        Assert.True(tabs.Select(ids[0]));
        var version = tabs.Version;
        Assert.True(tabs.Select(ids[0]));
        tabs.SelectedGroupId = GroupA;
        Assert.Equal(version, tabs.Version);
        Assert.False(tabs.Select(Guid.NewGuid()));
    }
}
