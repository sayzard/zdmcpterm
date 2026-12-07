using ZDMCPTerm.Core.Models;

namespace ZDMCPTerm.Core.State;

/// <summary>
/// The tabs of each group, their pane trees and which tab each group shows: the bookkeeping half of the macOS
/// <c>AppCoordinator</c> (<c>tabsByGroup</c>, <c>selectedTabIdByGroup</c>, <c>selectedGroupId</c>). Sessions are only
/// ids here; <see cref="AppCoordinator"/> starts and closes them. Tabs live in memory only, as on macOS.
/// </summary>
/// <remarks>Not thread-safe: its owner calls it from one thread.</remarks>
public sealed class WorkspaceTabs
{
    private readonly Dictionary<Guid, List<WorkspaceTab>> _tabsByGroup = [];
    private readonly Dictionary<Guid, Guid> _selectedTabIdByGroup = [];
    private Guid? _selectedGroupId;

    /// <summary>Goes up with every change, so an owner can tell whether an operation changed anything.</summary>
    public long Version { get; private set; }

    /// <summary>The group the user last chose; it may no longer exist.</summary>
    public Guid? SelectedGroupId
    {
        get => _selectedGroupId;
        set
        {
            if (_selectedGroupId == value) return;
            _selectedGroupId = value;
            Version++;
        }
    }

    public IReadOnlyCollection<Guid> GroupIds => _tabsByGroup.Keys;

    /// <summary>No group has a tab.</summary>
    public bool IsEmpty => _tabsByGroup.Values.All(tabs => tabs.Count == 0);

    public IReadOnlyList<WorkspaceTab> TabsIn(Guid groupId) => _tabsByGroup.TryGetValue(groupId, out var tabs) ? [.. tabs] : [];

    public Guid? SelectedTabId(Guid groupId) => _selectedTabIdByGroup.TryGetValue(groupId, out var tabId) ? tabId : null;

    /// <summary>The group's selected tab, else its first; <c>null</c> when it has none.</summary>
    public WorkspaceTab? SelectedTab(Guid groupId) => SelectedTabIndex(groupId) is { } index ? _tabsByGroup[groupId][index] : null;

    public int? SelectedTabIndex(Guid groupId)
    {
        if (!_tabsByGroup.TryGetValue(groupId, out var tabs) || tabs.Count == 0) return null;
        if (_selectedTabIdByGroup.TryGetValue(groupId, out var selected))
        {
            var index = tabs.FindIndex(tab => tab.Id == selected);
            if (index >= 0) return index;
        }
        return 0;
    }

    public WorkspaceTab? Tab(Guid tabId) => Locate(tabId) is { } at ? _tabsByGroup[at.GroupId][at.Index] : null;

    public (Guid GroupId, int Index)? Locate(Guid tabId)
    {
        foreach (var (groupId, tabs) in _tabsByGroup)
        {
            var index = tabs.FindIndex(tab => tab.Id == tabId);
            if (index >= 0) return (groupId, index);
        }
        return null;
    }

    /// <summary>Some pane of some tab shows the session.</summary>
    public bool IsShown(Guid sessionId) =>
        _tabsByGroup.Values.Any(tabs => tabs.Any(tab => tab.RootNode.AllSessionIds.Contains(sessionId)));

    /// <summary>
    /// A tab for the session (macOS <c>ensureTabShowing</c>): the one that shows it already, chosen when
    /// <paramref name="focus"/>, or a new tab at the end of <paramref name="groupId"/>.
    /// </summary>
    public void EnsureShowing(Guid sessionId, Guid groupId, bool focus)
    {
        foreach (var (existingGroupId, tabs) in _tabsByGroup)
        {
            var index = tabs.FindIndex(tab => tab.RootNode.AllSessionIds.Contains(sessionId));
            if (index < 0) continue;
            if (focus)
            {
                SelectedGroupId = existingGroupId;
                SetSelectedTab(existingGroupId, tabs[index].Id);
                if (tabs[index].RootNode.FirstPaneIdFor(sessionId) is { } paneId) Replace(tabs, index, tabs[index] with { FocusedPaneId = paneId });
            }
            return;
        }

        var added = WorkspaceTab.ForSession(sessionId);
        TabsFor(groupId).Add(added);
        Version++;
        if (focus)
        {
            SelectedGroupId = groupId;
            SetSelectedTab(groupId, added.Id);
        }
        else if (!_selectedTabIdByGroup.ContainsKey(groupId))
        {
            SetSelectedTab(groupId, added.Id);
        }
    }

    /// <summary>Removes every pane that shows the session, and tabs left with none (macOS <c>removeAllPanes</c>).</summary>
    public void RemoveSession(Guid sessionId)
    {
        foreach (var groupId in _tabsByGroup.Keys.ToList())
        {
            var tabs = _tabsByGroup[groupId];
            List<WorkspaceTab> remaining = [];
            var changed = false;
            foreach (var original in tabs)
            {
                var tab = original;
                var dropped = false;
                foreach (var paneId in original.RootNode.AllPaneIds)
                {
                    if (tab.RootNode.SessionIdFor(paneId) != sessionId) continue;
                    if (tab.RootNode.Removing(paneId) is not { } updated)
                    {
                        dropped = true;
                        break;
                    }
                    tab = tab with
                    {
                        RootNode = updated,
                        FocusedPaneId = tab.FocusedPaneId == paneId ? updated.AllPaneIds[0] : tab.FocusedPaneId,
                    };
                    changed = true;
                }
                if (dropped) changed = true;
                else remaining.Add(tab);
            }
            if (changed)
            {
                _tabsByGroup[groupId] = remaining;
                Version++;
            }
            if (SelectedTabId(groupId) is { } selected && !remaining.Any(tab => tab.Id == selected)) SetSelectedTab(groupId, remaining.LastOrDefault()?.Id);
        }
    }

    /// <summary>
    /// Closes a pane, and its tab when it was the last one (macOS <c>closePane</c>). Returns the pane's session when no
    /// other pane shows it, for the caller to end.
    /// </summary>
    public Guid? ClosePane(Guid paneId, Guid tabId)
    {
        if (Locate(tabId) is not { } at) return null;
        var tabs = _tabsByGroup[at.GroupId];
        var tab = tabs[at.Index];
        var removedSessionId = tab.RootNode.SessionIdFor(paneId);
        if (tab.RootNode.Removing(paneId) is { } updated)
        {
            Replace(tabs, at.Index, tab with
            {
                RootNode = updated,
                FocusedPaneId = tab.FocusedPaneId == paneId ? updated.AllPaneIds[0] : tab.FocusedPaneId,
            });
        }
        else
        {
            RemoveTabAt(at.GroupId, at.Index);
        }
        return removedSessionId is { } sessionId && !IsShown(sessionId) ? sessionId : null;
    }

    /// <summary>Closes a tab (macOS <c>closeTab</c>). Returns its sessions that no other tab shows, for the caller to end.</summary>
    public IReadOnlyList<Guid> CloseTab(Guid tabId)
    {
        if (Locate(tabId) is not { } at) return [];
        var sessionIds = _tabsByGroup[at.GroupId][at.Index].RootNode.AllSessionIds;
        RemoveTabAt(at.GroupId, at.Index);
        return [.. sessionIds.Where(sessionId => !IsShown(sessionId))];
    }

    /// <summary>Shows the tab and its group. False when there is no such tab.</summary>
    public bool Select(Guid tabId)
    {
        if (Locate(tabId) is not { } at) return false;
        SelectedGroupId = at.GroupId;
        SetSelectedTab(at.GroupId, tabId);
        return true;
    }

    /// <summary>Shows the tab with <paramref name="paneId"/> focused (macOS <c>focusPane</c>). Returns the pane's session.</summary>
    public Guid? FocusPane(Guid paneId, Guid tabId)
    {
        if (Locate(tabId) is not { } at) return null;
        SelectedGroupId = at.GroupId;
        SetSelectedTab(at.GroupId, tabId);
        var tabs = _tabsByGroup[at.GroupId];
        Replace(tabs, at.Index, tabs[at.Index] with { FocusedPaneId = paneId });
        return tabs[at.Index].RootNode.SessionIdFor(paneId);
    }

    /// <summary>
    /// A terminal view got focus: its pane becomes the focused one of the group's shown tab (macOS
    /// <c>syncFocusFromTerminal</c>). Other tabs are left alone.
    /// </summary>
    public void SyncFocus(Guid groupId, Guid sessionId)
    {
        if (SelectedTabIndex(groupId) is not { } index) return;
        var tabs = _tabsByGroup[groupId];
        if (tabs[index].RootNode.FirstPaneIdFor(sessionId) is { } paneId) Replace(tabs, index, tabs[index] with { FocusedPaneId = paneId });
    }

    public void UpdateSplitRatio(Guid splitId, double ratio, Guid tabId)
    {
        if (Locate(tabId) is not { } at) return;
        var tabs = _tabsByGroup[at.GroupId];
        Replace(tabs, at.Index, tabs[at.Index] with { RootNode = tabs[at.Index].RootNode.UpdatingRatio(splitId, ratio) });
    }

    /// <summary>
    /// Splits the focused pane of the group's shown tab, the new pane showing <paramref name="sessionId"/> and focused
    /// (macOS <c>openProfileInSplit</c>). False when the group has no tab.
    /// </summary>
    public bool SplitSelectedTab(Guid groupId, SplitAxis axis, Guid sessionId)
    {
        if (SelectedTabIndex(groupId) is not { } index) return false;
        var tabs = _tabsByGroup[groupId];
        var tab = tabs[index];
        var paneId = Guid.NewGuid();
        Replace(tabs, index, tab with { RootNode = tab.RootNode.Splitting(tab.FocusedPaneId, axis, sessionId, paneId), FocusedPaneId = paneId });
        SetSelectedTab(groupId, tab.Id);
        return true;
    }

    /// <summary>Moves a tab before another of the same group (macOS <c>moveTab</c>).</summary>
    public void MoveTab(Guid sourceId, Guid beforeId)
    {
        if (sourceId == beforeId || Locate(sourceId) is not { } source || Locate(beforeId) is not { } target || source.GroupId != target.GroupId) return;
        var tabs = _tabsByGroup[source.GroupId];
        var moving = tabs[source.Index];
        tabs.RemoveAt(source.Index);
        tabs.Insert(Math.Min(target.Index, tabs.Count), moving);
        Version++;
    }

    /// <summary>The tab <paramref name="offset"/> places from the shown one, wrapping; <c>null</c> with fewer than two tabs.</summary>
    public Guid? AdjacentTabId(Guid groupId, int offset)
    {
        if (!_tabsByGroup.TryGetValue(groupId, out var tabs) || tabs.Count <= 1 || SelectedTabIndex(groupId) is not { } index) return null;
        return tabs[((index + offset) % tabs.Count + tabs.Count) % tabs.Count].Id;
    }

    public Guid? TabIdAt(Guid groupId, int index) =>
        _tabsByGroup.TryGetValue(groupId, out var tabs) && index >= 0 && index < tabs.Count ? tabs[index].Id : null;

    /// <summary>
    /// A terminal moved to another group: its tabs (those whose every session is the terminal's) go along to the
    /// end of the new group (macOS <c>reconcileProfileGroupChange</c>).
    /// </summary>
    public void MoveTabsOfProfile(Guid oldGroupId, Guid newGroupId, Func<Guid, bool> isProfileSession)
    {
        if (oldGroupId == newGroupId || !_tabsByGroup.TryGetValue(oldGroupId, out var oldTabs)) return;
        List<WorkspaceTab> moved = [];
        oldTabs.RemoveAll(tab =>
        {
            var sessions = tab.RootNode.AllSessionIds;
            if (sessions.Count == 0 || !sessions.All(isProfileSession)) return false;
            moved.Add(tab);
            return true;
        });
        if (moved.Count == 0) return;
        Version++;
        if (SelectedTabId(oldGroupId) is { } selected && !oldTabs.Any(tab => tab.Id == selected)) SetSelectedTab(oldGroupId, oldTabs.LastOrDefault()?.Id);
        TabsFor(newGroupId).AddRange(moved);
        if (!_selectedTabIdByGroup.ContainsKey(newGroupId)) SetSelectedTab(newGroupId, moved[0].Id);
    }

    /// <summary>Forgets a deleted group's tabs.</summary>
    public void RemoveGroup(Guid groupId)
    {
        if (_tabsByGroup.Remove(groupId)) Version++;
        if (_selectedTabIdByGroup.Remove(groupId)) Version++;
    }

    /// <summary>
    /// A tab's title (macOS <c>tabTitle</c>): its own, else its sessions' labels: one, or the first and how many more.
    /// </summary>
    /// <param name="label">A session's label; <c>null</c> to leave it out.</param>
    public static string Title(WorkspaceTab tab, Func<Guid, string?> label)
    {
        if (tab.CustomTitle is { Length: > 0 } custom) return custom;
        var labels = tab.RootNode.AllSessionIds.Select(label).OfType<string>().ToList();
        return labels.Count switch
        {
            0 => "Terminal",
            1 => labels[0],
            _ => $"{labels[0]} +{labels.Count - 1}",
        };
    }

    private List<WorkspaceTab> TabsFor(Guid groupId)
    {
        if (!_tabsByGroup.TryGetValue(groupId, out var tabs)) _tabsByGroup[groupId] = tabs = [];
        return tabs;
    }

    private void Replace(List<WorkspaceTab> tabs, int index, WorkspaceTab tab)
    {
        if (tabs[index] == tab) return;
        tabs[index] = tab;
        Version++;
    }

    /// <summary>Removes a tab; when it was shown, its neighbor to the right (else the last) is shown instead.</summary>
    private void RemoveTabAt(Guid groupId, int index)
    {
        var tabs = _tabsByGroup[groupId];
        var removedId = tabs[index].Id;
        tabs.RemoveAt(index);
        Version++;
        if (SelectedTabId(groupId) == removedId) SetSelectedTab(groupId, index < tabs.Count ? tabs[index].Id : tabs.LastOrDefault()?.Id);
    }

    private void SetSelectedTab(Guid groupId, Guid? tabId)
    {
        if (SelectedTabId(groupId) == tabId) return;
        if (tabId is { } id) _selectedTabIdByGroup[groupId] = id;
        else _selectedTabIdByGroup.Remove(groupId);
        Version++;
    }
}
