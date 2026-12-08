using System.Runtime.Versioning;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Storage;
using ZDMCPTerm.Core.Terminal;
using ZDMCPTerm.Core.Threading;

namespace ZDMCPTerm.Core.State;

/// <summary>
/// Port of the macOS <c>AppCoordinator</c>'s tabs, panes, groups and terminals: what the window shows and what the
/// user's commands do to sessions and the workspace, the group broadcast (<c>AppCoordinator.Broadcast.cs</c>) and the
/// special keys (<c>AppCoordinator.SpecialKeys.cs</c>).
/// The MCP server and approvals have their own coordinator; sheets and other presentation state stay in the WPF
/// layer.
/// </summary>
/// <remarks>
/// <para>Belongs to the <see cref="SessionManager"/>'s thread (the UI thread), like the macOS <c>@MainActor</c>
/// class. Session manager events are handled at once, since they arrive inside router calls that read the tabs
/// next; they never throw.</para>
/// <para><see cref="Changed"/> is raised once per outermost operation that changed something, after it; an
/// operation that opens or closes sessions re-enters through the session manager's events.
/// <see cref="FocusRequested"/> follows it where macOS calls <c>focusInWindow</c>.</para>
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed partial class AppCoordinator : IDisposable
{
    private readonly ThreadAffinity _thread;
    private readonly WorkspaceTabs _tabs = new();
    private readonly Func<Guid?> _focusedSessionProvider;
    private int _depth;
    private long _notifiedTabsVersion;
    private bool _alertChanged;
    private Guid? _pendingFocus;
    private bool _disposed;

    /// <summary>Made on the session manager's thread.</summary>
    public AppCoordinator(WorkspaceStore store, SessionManager sessions)
    {
        _thread = sessions.Thread;
        _thread.Verify();
        Store = store;
        Sessions = sessions;
        _focusedSessionProvider = () => _disposed ? null : FocusedSessionId;
        sessions.FocusedSessionProvider = _focusedSessionProvider;
        sessions.OpenTabRequested += OnOpenTabRequested;
        sessions.CloseSessionRequested += OnCloseSessionRequested;
        sessions.SessionFocused += OnSessionFocused;
        sessions.UserKeystroke += OnUserKeystroke;
        SpecialKeys.Changed += OnSpecialKeysChanged;
        store.InventoryImported += OnInventoryImported;
        _notifiedTabsVersion = _tabs.Version;
        BroadcastTargetGroupId = store.Groups.FirstOrDefault()?.Id;
    }

    /// <summary>The tabs, the selection, the broadcast bar or <see cref="AlertMessage"/> changed.</summary>
    public event Action? Changed;

    /// <summary>The session's view should take keyboard focus (macOS <c>focusInWindow</c>).</summary>
    public event Action<Guid>? FocusRequested;

    public WorkspaceStore Store { get; }

    public SessionManager Sessions { get; }

    /// <summary>Why the last command failed, for the window to show; <see cref="DismissAlert"/> clears it.</summary>
    public string? AlertMessage { get; private set; }

    public Guid? SelectedGroupId
    {
        get
        {
            _thread.Verify();
            return _tabs.SelectedGroupId;
        }
    }

    /// <summary>The chosen group while it exists, else the first.</summary>
    public Guid? ActiveGroupId
    {
        get
        {
            _thread.Verify();
            return _tabs.SelectedGroupId is { } selected && Store.GroupById(selected) is not null
                ? selected
                : Store.Groups.FirstOrDefault()?.Id;
        }
    }

    public TerminalGroup? ActiveGroup => ActiveGroupId is { } id ? Store.GroupById(id) : null;

    public IReadOnlyList<WorkspaceTab> ActiveGroupTabs => ActiveGroupId is { } id ? _tabs.TabsIn(id) : [];

    public WorkspaceTab? SelectedTab => ActiveGroupId is { } id ? _tabs.SelectedTab(id) : null;

    /// <summary>The focused pane's session of the shown tab: what <c>read_focused_terminal</c> reads.</summary>
    public Guid? FocusedSessionId => SelectedTab?.FocusedSessionId;

    public IReadOnlyList<WorkspaceTab> TabsIn(Guid groupId)
    {
        _thread.Verify();
        return _tabs.TabsIn(groupId);
    }

    public Guid? SelectedTabId(Guid groupId)
    {
        _thread.Verify();
        return _tabs.SelectedTabId(groupId);
    }

    public WorkspaceTab? Tab(Guid tabId)
    {
        _thread.Verify();
        return _tabs.Tab(tabId);
    }

    /// <summary>The terminal a session belongs to; also accepts a terminal's own id.</summary>
    public TerminalProfile? ProfileForSession(Guid sessionId)
    {
        _thread.Verify();
        return Sessions.ProfileIdOf(sessionId) is { } profileId ? Store.ProfileById(profileId) : Store.ProfileById(sessionId);
    }

    public string TabTitle(WorkspaceTab tab)
    {
        _thread.Verify();
        return WorkspaceTabs.Title(tab, sessionId =>
        {
            if (ProfileForSession(sessionId) is not { } profile) return null;
            if (Sessions.Controller(sessionId) is not { } controller) return profile.UniqueName;
            return controller.CustomTitle ?? LiveSessionSummary.DefaultTitle(profile.UniqueName, controller.SessionIndex);
        });
    }

    public void DismissAlert() => Mutate(() => SetAlert(null));

    /// <summary>Shows a message from outside the coordinator's commands (the MCP server's).</summary>
    public void ShowAlert(string message) => Mutate(() => SetAlert(message));

    /// <summary>Opens the first local terminal so the user starts in a shell (macOS <c>bootstrapIfNeeded</c>).</summary>
    public void Bootstrap() => Mutate(() =>
    {
        if (_tabs.IsEmpty && (Store.Profiles.FirstOrDefault(profile => profile.Kind == TerminalKind.Local) ?? Store.Profiles.FirstOrDefault()) is { } initial)
        {
            OpenProfileInTab(initial);
        }
    });

    // ---- Groups and tabs ----

    /// <summary>The user chose the group in the sidebar; the broadcast bar follows it unless live keys are on.</summary>
    public void SelectGroup(Guid groupId) => Mutate(() =>
    {
        _tabs.SelectedGroupId = groupId;
        if (!IsLiveKeystrokeBroadcastEnabled) RetargetBroadcast(groupId);
        RequestFocus(SelectedTab?.FocusedSessionId);
    });

    public void SelectTab(Guid tabId) => Mutate(() =>
    {
        if (_tabs.Select(tabId)) RequestFocus(_tabs.Tab(tabId)?.FocusedSessionId);
    });

    public void SelectAdjacentTab(int offset) => Mutate(() =>
    {
        if (ActiveGroupId is { } groupId && _tabs.AdjacentTabId(groupId, offset) is { } tabId) SelectTab(tabId);
    });

    public void SelectTabAt(int index) => Mutate(() =>
    {
        if (ActiveGroupId is { } groupId && _tabs.TabIdAt(groupId, index) is { } tabId) SelectTab(tabId);
    });

    public void MoveTab(Guid sourceId, Guid beforeId) => Mutate(() => _tabs.MoveTab(sourceId, beforeId));

    public void MoveSelectedGroup(int offset) => Mutate(() =>
    {
        if (ActiveGroupId is { } groupId) Store.MoveGroupBy(groupId, offset);
    });

    /// <summary>Moves a terminal into a group, before <paramref name="beforeProfileId"/> or at the end; its tabs follow.</summary>
    public void MoveProfile(Guid profileId, Guid toGroupId, Guid? beforeProfileId = null) =>
        MoveProfile(profileId, toGroupId, () => Store.MoveProfile(profileId, toGroupId, beforeProfileId));

    public void MoveProfileAfter(Guid profileId, Guid toGroupId, Guid afterProfileId) =>
        MoveProfile(profileId, toGroupId, () => Store.MoveProfileAfter(profileId, toGroupId, afterProfileId));

    private void MoveProfile(Guid profileId, Guid toGroupId, Action move) => Mutate(() =>
    {
        var oldGroupId = Store.ProfileById(profileId)?.GroupId;
        move();
        if (oldGroupId is { } old && old != toGroupId) ReconcileProfileGroupChange(profileId, old, toGroupId);
    });

    /// <summary>A terminal changed group: its tabs follow it.</summary>
    public void ReconcileProfileGroupChange(Guid profileId, Guid oldGroupId, Guid newGroupId) => Mutate(() =>
        _tabs.MoveTabsOfProfile(oldGroupId, newGroupId, sessionId => Sessions.ProfileIdOf(sessionId) == profileId));

    /// <summary>
    /// Deletes a group, moving its terminals and their tabs to another one. Unlike macOS, a delete the store refuses
    /// leaves the tabs where they are.
    /// </summary>
    public void DeleteGroup(TerminalGroup group) => Mutate(() =>
    {
        var groups = Store.Groups;
        if (groups.Count <= 1 || groups.FirstOrDefault(other => other.Id != group.Id) is not { } fallback) return;
        var moving = Store.ProfilesIn(group.Id).Select(profile => profile.Id).ToList();
        try
        {
            Store.DeleteGroup(group.Id, fallback.Id);
        }
        catch (WorkspaceStoreException error)
        {
            SetAlert(error.Message);
            return;
        }
        foreach (var profileId in moving) ReconcileProfileGroupChange(profileId, group.Id, fallback.Id);
        _tabs.RemoveGroup(group.Id);
        if (_tabs.SelectedGroupId == group.Id) _tabs.SelectedGroupId = fallback.Id;
    });

    // ---- Opening ----

    /// <summary>Shows the terminal's session in a tab, starting one if none runs (or a new one).</summary>
    public void OpenProfileInTab(TerminalProfile profile, bool forceNew = false) => Mutate(() =>
    {
        _tabs.SelectedGroupId = profile.GroupId;
        try
        {
            RequestFocus(Sessions.OpenSession(profile, focusTab: true, forceNew));
        }
        catch (TerminalSessionException error)
        {
            SetAlert(error.Message);
        }
    });

    /// <summary>A new session of the terminal beside the focused pane of the group's shown tab, or in a new tab.</summary>
    public void OpenProfileInSplit(TerminalProfile profile, SplitAxis axis) => Mutate(() =>
    {
        var groupId = profile.GroupId;
        _tabs.SelectedGroupId = groupId;
        if (_tabs.SelectedTabIndex(groupId) is null)
        {
            OpenProfileInTab(profile, forceNew: true);
            return;
        }
        try
        {
            var controller = Sessions.CreateAndStartSession(profile);
            _tabs.SplitSelectedTab(groupId, axis, controller.SessionId);
            RequestFocus(controller.SessionId);
        }
        catch (TerminalSessionException error)
        {
            SetAlert(error.Message);
        }
    });

    /// <summary>Creates a local terminal named <c>local</c>, <c>local-2</c>, … in the shown group and opens it.</summary>
    public void QuickNewLocalTerminal() => Mutate(() =>
    {
        if ((ActiveGroup ?? Store.GroupNamed("Local") ?? Store.Groups.FirstOrDefault()) is not { } group) return;
        TerminalProfile profile;
        try
        {
            profile = Store.CreateProfile(NameValidator.SuggestUniqueName("local", Store.Profiles), group.Id, TerminalKind.Local);
        }
        catch (WorkspaceStoreException error)
        {
            SetAlert(error.Message);
            return;
        }
        OpenProfileInTab(profile);
    });

    /// <summary>A new session of the focused pane's terminal beside it; a new local terminal when nothing is shown.</summary>
    public void SplitFocusedPane(SplitAxis axis) => Mutate(() =>
    {
        if (FocusedSessionId is { } sessionId && ProfileForSession(sessionId) is { } profile) OpenProfileInSplit(profile, axis);
        else QuickNewLocalTerminal();
    });

    public void OpenAllInGroup(TerminalGroup group) => Mutate(() =>
    {
        foreach (var profile in Store.ProfilesIn(group.Id)) OpenProfileInTab(profile);
    });

    // ---- Panes ----

    public void FocusPane(Guid paneId, Guid tabId) => Mutate(() => RequestFocus(_tabs.FocusPane(paneId, tabId)));

    public void FocusNextPane() => NavigatePane(1);

    public void FocusPreviousPane() => NavigatePane(-1);

    private void NavigatePane(int offset) => Mutate(() =>
    {
        if (SelectedTab is { } tab && tab.RootNode.NeighborPaneId(tab.FocusedPaneId, offset) is { } paneId) FocusPane(paneId, tab.Id);
    });

    public void UpdateSplitRatio(Guid splitId, double ratio, Guid tabId) => Mutate(() => _tabs.UpdateSplitRatio(splitId, ratio, tabId));

    /// <summary>Closes a pane; its session ends when no other pane shows it.</summary>
    public void ClosePane(Guid paneId, Guid tabId, bool stopSessionIfUnreferenced = true) => Mutate(() =>
    {
        if (_tabs.ClosePane(paneId, tabId) is { } sessionId && stopSessionIfUnreferenced) Sessions.CloseSession(sessionId);
    });

    public void CloseFocusedPane() => Mutate(() =>
    {
        if (SelectedTab is { } tab) ClosePane(tab.FocusedPaneId, tab.Id);
    });

    /// <summary>Closes a tab; its sessions end unless another tab shows them.</summary>
    public void CloseTab(Guid tabId) => Mutate(() =>
    {
        foreach (var sessionId in _tabs.CloseTab(tabId)) Sessions.CloseSession(sessionId);
    });

    // ---- Sessions ----

    public void ClearFocusedTerminal() => Mutate(() =>
    {
        if (FocusedSessionId is { } sessionId) Sessions.Controller(sessionId)?.ClearScreen();
    });

    public void ReconnectFocusedSession() => Mutate(() =>
    {
        if (FocusedSessionId is { } sessionId) ReconnectSession(sessionId);
    });

    /// <summary>Starts the session's program again; for a closed session, the terminal's.</summary>
    public void ReconnectSession(Guid sessionId) => Mutate(() =>
    {
        if (Sessions.Controller(sessionId) is { } controller && Store.ProfileById(controller.ProfileId) is { } profile)
        {
            try
            {
                Sessions.Reconnect(sessionId, profile);
                RequestFocus(sessionId);
            }
            catch (TerminalSessionException error)
            {
                SetAlert(error.Message);
            }
            return;
        }
        if (ProfileForSession(sessionId) is { } owner) ReconnectProfile(owner);
    });

    /// <summary>Restarts the terminal's first disconnected session (else its first), or starts one, and shows it.</summary>
    public void ReconnectProfile(TerminalProfile profile) => Mutate(() =>
    {
        try
        {
            var sessionId = Sessions.Reconnect(profile);
            _tabs.EnsureShowing(sessionId, profile.GroupId, focus: true);
        }
        catch (TerminalSessionException error)
        {
            SetAlert(error.Message);
        }
    });

    public void StartAutoReconnect(Guid sessionId) => Mutate(() =>
    {
        if (Sessions.Controller(sessionId) is { } controller && Store.ProfileById(controller.ProfileId) is { } profile)
        {
            Sessions.StartAutoReconnect(sessionId, profile);
        }
    });

    public void CancelAutoReconnect(Guid sessionId) => Mutate(() => Sessions.CancelAutoReconnect(sessionId));

    /// <summary>Reconnects the terminal's disconnected session in the background, or reconnects it now.</summary>
    public void StartAutoReconnect(TerminalProfile profile) => Mutate(() =>
    {
        if (Sessions.Controllers(profile.Id).FirstOrDefault(controller => controller.Status.IsDisconnected) is { } disconnected)
        {
            Sessions.StartAutoReconnect(disconnected.SessionId, profile);
            _tabs.EnsureShowing(disconnected.SessionId, profile.GroupId, focus: true);
            return;
        }
        ReconnectProfile(profile);
    });

    public void DisconnectProfile(TerminalProfile profile) => Mutate(() => Sessions.CloseSessions(profile.Id));

    public void CloseAllInGroup(TerminalGroup group) => Mutate(() =>
    {
        foreach (var profile in Store.ProfilesIn(group.Id)) Sessions.CloseSessions(profile.Id);
    });

    public void DeleteProfile(TerminalProfile profile) => Mutate(() =>
    {
        Sessions.CloseSessions(profile.Id);
        Store.DeleteProfile(profile.Id);
    });

    /// <summary>
    /// Saves the terminal editor: an edit moves the terminal's tabs to its new group and renames its sessions; a new
    /// terminal is opened in a tab when asked.
    /// </summary>
    /// <returns>Why the store refused it, for the editor to show (also when the terminal or its group was deleted
    /// meanwhile); null when saved.</returns>
    public string? SaveProfile(ProfileDraft draft)
    {
        string? failure = null;
        Mutate(() =>
        {
            var previousGroupId = draft.ExistingId is { } id ? Store.ProfileById(id)?.GroupId : null;
            TerminalProfile saved;
            try
            {
                saved = draft.SaveTo(Store);
            }
            catch (WorkspaceStoreException error)
            {
                failure = error.Message;
                return;
            }
            if (!draft.IsNew)
            {
                if (previousGroupId is { } old && old != saved.GroupId) ReconcileProfileGroupChange(saved.Id, old, saved.GroupId);
                Sessions.UpdateProfileName(saved.UniqueName, saved.Id);
            }
            else if (draft.OpenAfterSave)
            {
                OpenProfileInTab(saved);
            }
        });
        return failure;
    }

    /// <summary>Sets a terminal's MCP access; nothing happens if it is gone.</summary>
    public void SetMCPAccess(MCPAccessLevel access, Guid profileId)
    {
        if (Store.ProfileById(profileId) is not { } profile) return;
        try
        {
            Store.UpdateProfile(profile with { McpAccess = access });
        }
        catch (WorkspaceStoreException)
        {
            // macOS: try?
        }
    }

    /// <summary>Sets a group's default MCP access; nothing happens if it is gone.</summary>
    public void SetGroupMCPAccess(MCPAccessLevel access, Guid groupId)
    {
        if (Store.GroupById(groupId) is not { } group) return;
        try
        {
            Store.UpdateGroup(group with { DefaultMCPAccess = access });
        }
        catch (WorkspaceStoreException)
        {
            // macOS: try?
        }
    }

    /// <summary>Renames a live session's tab; blank restores the default title.</summary>
    public void RenameSession(Guid sessionId, string title) => Mutate(() => Sessions.SetCustomTitle(title, sessionId));

    // ---- Session manager and store events ----

    private void OnOpenTabRequested(Guid sessionId, TerminalProfile profile, bool focusTab) =>
        Handle(() => _tabs.EnsureShowing(sessionId, profile.GroupId, focusTab));

    /// <summary>Also arrives for the coordinator's own closes, whose panes are gone by then: removing nothing is fine.</summary>
    private void OnCloseSessionRequested(Guid sessionId) => Handle(() => _tabs.RemoveSession(sessionId));

    /// <summary>A view took focus: only the model follows, so no focus request goes back to the view.</summary>
    private void OnSessionFocused(Guid sessionId) => Handle(() =>
    {
        if (ActiveGroupId is { } groupId) _tabs.SyncFocus(groupId, sessionId);
    });

    /// <summary>The store raises it on the thread that imported, which need not be this one.</summary>
    private void OnInventoryImported(WorkspaceImportResult result)
    {
        if (_thread.IsCurrentThread) Handle(() => ApplyImport(result));
        else _thread.Post(() => Handle(() => ApplyImport(result)));
    }

    private void ApplyImport(WorkspaceImportResult result)
    {
        foreach (var removedId in result.RemovedProfileIds) Sessions.CloseSessions(removedId);
        foreach (var moved in result.MovedProfiles) ReconcileProfileGroupChange(moved.ProfileId, moved.OldGroupId, moved.NewGroupId);
        foreach (var profile in Store.Profiles) Sessions.UpdateProfileName(profile.UniqueName, profile.Id);
        if (_tabs.SelectedGroupId is not { } selected || Store.GroupById(selected) is null) _tabs.SelectedGroupId = Store.Groups.FirstOrDefault()?.Id;
        if (_tabs.IsEmpty && (Store.ProfileNamed("local-main") ?? Store.Profiles.FirstOrDefault(profile => profile.Kind == TerminalKind.Local)) is { } initial)
        {
            OpenProfileInTab(initial);
        }
    }

    private void Handle(Action action)
    {
        if (_disposed) return;
        Mutate(action);
    }

    // ---- Change tracking ----

    private void Mutate(Action action)
    {
        _thread.Verify();
        ObjectDisposedException.ThrowIf(_disposed, this);
        _depth++;
        try
        {
            action();
        }
        finally
        {
            // Also after a failure: what changed before it is shown.
            if (--_depth == 0) Flush();
        }
    }

    private void Flush()
    {
        if (_tabs.Version != _notifiedTabsVersion || _alertChanged || _broadcastChanged)
        {
            _notifiedTabsVersion = _tabs.Version;
            _alertChanged = false;
            _broadcastChanged = false;
            Changed?.Invoke();
        }
        if (_pendingFocus is { } sessionId)
        {
            _pendingFocus = null;
            if (Sessions.Controller(sessionId) is not null) FocusRequested?.Invoke(sessionId);
        }
    }

    private void RequestFocus(Guid? sessionId)
    {
        if (sessionId is { } id) _pendingFocus = id;
    }

    private void SetAlert(string? message)
    {
        if (AlertMessage == message) return;
        AlertMessage = message;
        _alertChanged = true;
    }

    /// <summary>Lets go of the session manager and the store, which outlive the coordinator in tests.</summary>
    public void Dispose()
    {
        _thread.Verify();
        if (_disposed) return;
        _disposed = true;
        if (Sessions.FocusedSessionProvider == _focusedSessionProvider) Sessions.FocusedSessionProvider = null;
        Sessions.OpenTabRequested -= OnOpenTabRequested;
        Sessions.CloseSessionRequested -= OnCloseSessionRequested;
        Sessions.SessionFocused -= OnSessionFocused;
        Sessions.UserKeystroke -= OnUserKeystroke;
        SpecialKeys.Changed -= OnSpecialKeysChanged;
        Store.InventoryImported -= OnInventoryImported;
    }
}
