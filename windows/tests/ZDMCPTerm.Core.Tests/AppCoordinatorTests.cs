using System.Diagnostics;
using System.Runtime.Versioning;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;
using ZDMCPTerm.Core.Storage;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// The coordinator's paths that start and end sessions, with real <c>cmd.exe</c> consoles on a stand-in UI thread.
/// The macOS <c>AppCoordinator</c> has no tests; these pin what its code does. The tab bookkeeping alone is in
/// <see cref="WorkspaceTabsTests"/>. Windows only.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(nameof(LanguageCollection))]
public sealed class AppCoordinatorTests : IDisposable
{
    private readonly AppLanguage _previousLanguage = L10n.Language;
    private readonly TestUIThread _ui = new();
    private readonly TempDirectory _temp = new();

    public AppCoordinatorTests() => L10n.SetLanguage(AppLanguage.English);

    public void Dispose()
    {
        _ui.Dispose();
        _temp.Dispose();
        L10n.SetLanguage(_previousLanguage);
    }

    private static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows ConPTY");

    /// <summary>What the coordinator told the window, in order.</summary>
    private sealed class Log
    {
        public List<string> Events { get; } = [];

        public void Clear() => Events.Clear();
    }

    /// <summary>Runs a test body on the UI thread with a coordinator over a new workspace (the default groups).</summary>
    private Task OnUIThread(Func<AppCoordinator, Log, Task> body) => _ui.RunAsync(async () =>
    {
        var store = new WorkspaceStore(_temp.NewStorePath(), seedDefaultsIfEmpty: true);
        using var sessions = new SessionManager(SynchronizationContext.Current!);
        using var coordinator = new AppCoordinator(store, sessions);
        var log = new Log();
        coordinator.Changed += () => log.Events.Add("changed");
        coordinator.FocusRequested += session => log.Events.Add($"focus {session}");
        await body(coordinator, log);
    });

    private static TerminalProfile CmdProfile(AppCoordinator coordinator, string name, string groupName = "Local") =>
        coordinator.Store.CreateProfile(name, coordinator.Store.FindOrCreateGroup(groupName).Id, TerminalKind.Local, localShell: Cmd);

    private static async Task Until(Func<bool> done, string what, double seconds = 20)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(seconds)) Assert.Fail($"timed out waiting for {what}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task OpeningShowsATabThenAsksForFocus()
    {
        RequireWindows();
        await OnUIThread((coordinator, log) =>
        {
            var profile = CmdProfile(coordinator, "web", "Servers");
            coordinator.OpenProfileInTab(profile);
            var sessionId = Assert.Single(coordinator.Sessions.Controllers(profile.Id)).SessionId;
            Assert.Equal(["changed", $"focus {sessionId}"], log.Events);
            Assert.Equal(profile.GroupId, coordinator.ActiveGroupId);
            Assert.Equal(sessionId, coordinator.FocusedSessionId);
            // What read_focused_terminal reads.
            Assert.Equal(sessionId, coordinator.Sessions.FocusedSessionId);
            Assert.Equal("web", coordinator.TabTitle(coordinator.SelectedTab!));

            // Shown already: focus only, no change.
            log.Clear();
            coordinator.OpenProfileInTab(profile);
            Assert.Equal([$"focus {sessionId}"], log.Events);
            Assert.Single(coordinator.ActiveGroupTabs);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ClosingPanesAndTabsEndsTheSessionsNoPaneShows()
    {
        RequireWindows();
        await OnUIThread((coordinator, log) =>
        {
            var profile = CmdProfile(coordinator, "web");
            coordinator.OpenProfileInTab(profile);
            var first = coordinator.FocusedSessionId!.Value;
            coordinator.SplitFocusedPane(SplitAxis.Horizontal);
            var second = coordinator.FocusedSessionId!.Value;
            Assert.NotEqual(first, second);
            Assert.Equal(2, coordinator.Sessions.Controllers(profile.Id).Count);
            Assert.Equal("web +1", coordinator.TabTitle(coordinator.SelectedTab!));

            // The close re-enters through the session manager's event: still one change.
            log.Clear();
            coordinator.CloseFocusedPane();
            Assert.Equal(["changed"], log.Events);
            Assert.Null(coordinator.Sessions.Controller(second));
            Assert.IsType<SplitNode.Leaf>(coordinator.SelectedTab!.RootNode);
            Assert.Equal(first, coordinator.FocusedSessionId);

            coordinator.CloseTab(coordinator.SelectedTab!.Id);
            Assert.Null(coordinator.Sessions.Controller(first));
            Assert.Empty(coordinator.ActiveGroupTabs);
            Assert.Null(coordinator.FocusedSessionId);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ASessionClosedElsewhereLeavesItsPane()
    {
        RequireWindows();
        await OnUIThread((coordinator, log) =>
        {
            var profile = CmdProfile(coordinator, "web");
            coordinator.OpenProfileInTab(profile);
            var first = coordinator.FocusedSessionId!.Value;
            coordinator.SplitFocusedPane(SplitAxis.Vertical);
            var second = coordinator.FocusedSessionId!.Value;

            // As MCP close_terminal does.
            log.Clear();
            coordinator.Sessions.CloseSession(first);
            Assert.Equal(["changed"], log.Events);
            var tab = Assert.Single(coordinator.ActiveGroupTabs);
            Assert.Equal([second], tab.RootNode.AllSessionIds);

            coordinator.Sessions.CloseSessions(profile.Id);
            Assert.Empty(coordinator.ActiveGroupTabs);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task AViewTakingFocusMovesThePaneFocusWithoutAskingBack()
    {
        RequireWindows();
        await OnUIThread((coordinator, log) =>
        {
            var profile = CmdProfile(coordinator, "web");
            coordinator.OpenProfileInTab(profile);
            var first = coordinator.FocusedSessionId!.Value;
            coordinator.SplitFocusedPane(SplitAxis.Horizontal);

            log.Clear();
            coordinator.Sessions.Controller(first)!.NotifyFocused();
            Assert.Equal(["changed"], log.Events);
            Assert.Equal(first, coordinator.FocusedSessionId);

            // Pane navigation does ask the view for focus.
            log.Clear();
            coordinator.FocusNextPane();
            Assert.Equal(["changed", $"focus {coordinator.FocusedSessionId}"], log.Events);
            Assert.NotEqual(first, coordinator.FocusedSessionId);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task TabsFollowATerminalToAnotherGroupAndOutOfADeletedOne()
    {
        RequireWindows();
        await OnUIThread((coordinator, log) =>
        {
            var store = coordinator.Store;
            var profile = CmdProfile(coordinator, "web");
            var servers = store.FindOrCreateGroup("Servers");
            coordinator.OpenProfileInTab(profile);
            var sessionId = coordinator.FocusedSessionId!.Value;

            coordinator.MoveProfile(profile.Id, servers.Id);
            Assert.Empty(coordinator.TabsIn(profile.GroupId));
            Assert.Equal([sessionId], coordinator.TabsIn(servers.Id).Single().RootNode.AllSessionIds);

            coordinator.SelectGroup(servers.Id);
            coordinator.DeleteGroup(servers);
            var fallback = store.Groups.First();
            Assert.Equal(fallback.Id, store.ProfileById(profile.Id)!.GroupId);
            Assert.Equal(fallback.Id, coordinator.SelectedGroupId);
            Assert.Equal([sessionId], coordinator.TabsIn(fallback.Id).Single().RootNode.AllSessionIds);
            Assert.Empty(coordinator.TabsIn(servers.Id));

            // A delete the store refuses shows the error and leaves the tabs (macOS drops the group's tabs anyway).
            // The store refuses only a group that is gone already: here one deleted behind the coordinator's back.
            var stale = store.FindOrCreateGroup("Stale");
            var other = CmdProfile(coordinator, "other", "Stale");
            coordinator.OpenProfileInTab(other);
            store.DeleteGroup(stale.Id, fallback.Id);
            log.Clear();
            coordinator.DeleteGroup(stale);
            Assert.Equal(["changed"], log.Events);
            Assert.NotNull(coordinator.AlertMessage);
            Assert.Single(coordinator.TabsIn(stale.Id));
            Assert.Equal(stale.Id, coordinator.SelectedGroupId);
            coordinator.DismissAlert();
            Assert.Null(coordinator.AlertMessage);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ReconnectingTheFocusedSessionRestartsItInItsPane()
    {
        RequireWindows();
        await OnUIThread(async (coordinator, log) =>
        {
            var profile = CmdProfile(coordinator, "web");
            coordinator.OpenProfileInTab(profile);
            var sessionId = coordinator.FocusedSessionId!.Value;
            var controller = coordinator.Sessions.Controller(sessionId)!;
            await Until(() => controller.Engine.ReadViewportText().TrimEnd().EndsWith('>'), "the prompt");
            controller.SendRaw("exit 3\r"u8);
            await Until(() => controller.Status.IsDisconnected, "the exit");

            log.Clear();
            coordinator.ReconnectFocusedSession();
            Assert.Equal([$"focus {sessionId}"], log.Events);
            Assert.True(controller.Status.IsActive);
            Assert.Same(controller, coordinator.Sessions.Controller(sessionId));
            Assert.Single(coordinator.ActiveGroupTabs);
        });
    }

    [Fact]
    public async Task AnImportFromAnotherThreadClosesRemovedTerminalsAndOpensTheDefaultOne()
    {
        RequireWindows();
        await OnUIThread(async (coordinator, log) =>
        {
            var profile = CmdProfile(coordinator, "web", "Servers");
            coordinator.OpenProfileInTab(profile);
            var sessionId = coordinator.FocusedSessionId!.Value;

            await Task.Run(() => coordinator.Store.ResetInventoryToDefaults(saveBackupSnapshot: false), TestContext.Current.CancellationToken);
            await Until(() => coordinator.Sessions.Controller(sessionId) is null && coordinator.FocusedSessionId is not null, "the import");
            Assert.Null(coordinator.Store.ProfileById(profile.Id));
            Assert.All(coordinator.Store.Groups, group => Assert.DoesNotContain(
                coordinator.TabsIn(group.Id), tab => tab.RootNode.AllSessionIds.Contains(sessionId)));
            var localMain = coordinator.Store.ProfileNamed("local-main")!;
            Assert.Equal(localMain.Id, coordinator.ProfileForSession(coordinator.FocusedSessionId!.Value)!.Id);
            Assert.Equal(localMain.GroupId, coordinator.ActiveGroupId);
        });
    }

    [Fact]
    public async Task ANewLocalTerminalGetsAFreeNameInTheShownGroup()
    {
        RequireWindows();
        await OnUIThread((coordinator, log) =>
        {
            var servers = coordinator.Store.FindOrCreateGroup("Servers");
            coordinator.SelectGroup(servers.Id);
            coordinator.QuickNewLocalTerminal();
            var created = coordinator.ProfileForSession(coordinator.FocusedSessionId!.Value)!;
            Assert.Equal(servers.Id, created.GroupId);
            Assert.Equal(TerminalKind.Local, created.Kind);
            Assert.StartsWith("local", created.UniqueName, StringComparison.Ordinal);

            coordinator.QuickNewLocalTerminal();
            var second = coordinator.ProfileForSession(coordinator.FocusedSessionId!.Value)!;
            Assert.NotEqual(created.UniqueName, second.UniqueName);
            Assert.Equal(2, coordinator.TabsIn(servers.Id).Count);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task SavingTheEditorMovesTabsRenamesSessionsAndOpensNewTerminals()
    {
        RequireWindows();
        await OnUIThread((coordinator, log) =>
        {
            var store = coordinator.Store;
            var profile = CmdProfile(coordinator, "web");
            var servers = store.FindOrCreateGroup("Servers");
            coordinator.OpenProfileInTab(profile);
            var sessionId = coordinator.FocusedSessionId!.Value;

            var edit = ProfileDraft.ForEdit(profile);
            edit.UniqueName = "web-renamed";
            edit.GroupId = servers.Id;
            Assert.Null(coordinator.SaveProfile(edit));
            Assert.Empty(coordinator.TabsIn(profile.GroupId));
            var tab = coordinator.TabsIn(servers.Id).Single();
            Assert.Equal([sessionId], tab.RootNode.AllSessionIds);
            Assert.Equal("web-renamed", coordinator.TabTitle(tab));

            var quiet = ProfileDraft.ForNew(store, servers.Id);
            quiet.LocalShell = Cmd;
            quiet.OpenAfterSave = false;
            Assert.Null(coordinator.SaveProfile(quiet));
            Assert.Empty(coordinator.Sessions.Controllers(store.ProfileNamed(quiet.UniqueName)!.Id));

            var opened = ProfileDraft.ForNew(store, servers.Id);
            opened.LocalShell = Cmd;
            log.Clear();
            Assert.Null(coordinator.SaveProfile(opened));
            var created = store.ProfileNamed(opened.UniqueName)!;
            var openedSession = Assert.Single(coordinator.Sessions.Controllers(created.Id)).SessionId;
            Assert.Equal(["changed", $"focus {openedSession}"], log.Events);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task SavingTheEditorAfterTheTerminalWentReturnsTheReason()
    {
        RequireWindows();
        await OnUIThread((coordinator, log) =>
        {
            var store = coordinator.Store;
            var profile = CmdProfile(coordinator, "web");
            coordinator.OpenProfileInTab(profile);
            var edit = ProfileDraft.ForEdit(profile);
            coordinator.DeleteProfile(profile);
            log.Clear();

            Assert.Equal($"Terminal not found: {Text.SwiftText.UuidString(profile.Id)}", coordinator.SaveProfile(edit));
            Assert.Null(store.ProfileById(profile.Id));
            Assert.Empty(log.Events);

            var gone = store.CreateGroup("Gone");
            var other = CmdProfile(coordinator, "other", "Gone");
            var move = ProfileDraft.ForEdit(other);
            store.DeleteGroup(gone.Id, store.GroupNamed("Local")!.Id);
            Assert.Equal($"Group not found: {Text.SwiftText.UuidString(gone.Id)}", coordinator.SaveProfile(move));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ADisposedCoordinatorLetsGoOfTheSessions()
    {
        RequireWindows();
        await _ui.RunAsync(() =>
        {
            var store = new WorkspaceStore(_temp.NewStorePath(), seedDefaultsIfEmpty: true);
            using var sessions = new SessionManager(SynchronizationContext.Current!);
            var coordinator = new AppCoordinator(store, sessions);
            var changes = 0;
            coordinator.Changed += () => changes++;
            var profile = store.CreateProfile("web", store.Groups[0].Id, TerminalKind.Local, localShell: Cmd);
            coordinator.Dispose();

            Assert.Null(sessions.FocusedSessionProvider);
            sessions.OpenSession(profile, focusTab: true, forceNew: false);
            Assert.Equal(0, changes);
            Assert.Throws<ObjectDisposedException>(() => coordinator.OpenProfileInTab(profile));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task OnlyItsOwnThreadMayUseIt()
    {
        RequireWindows();
        AppCoordinator? coordinator = null;
        SessionManager? sessions = null;
        _ui.Invoke(() =>
        {
            sessions = new SessionManager(SynchronizationContext.Current!);
            coordinator = new AppCoordinator(new WorkspaceStore(_temp.NewStorePath(), seedDefaultsIfEmpty: true), sessions);
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Task.Run(() => coordinator!.SelectedTab, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Task.Run(() => coordinator!.Bootstrap(), TestContext.Current.CancellationToken));
        _ui.Invoke(() =>
        {
            coordinator!.Dispose();
            sessions!.Dispose();
        });
    }
}
