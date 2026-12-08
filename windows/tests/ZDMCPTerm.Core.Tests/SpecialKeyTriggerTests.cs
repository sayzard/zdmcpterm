using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;
using ZDMCPTerm.Core.Storage;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// The special keys of <see cref="AppCoordinator"/> as the toolbar and the shortcuts type them (macOS
/// <c>triggerSpecialKey</c>, which has no tests). The typing ones use real <c>cmd.exe</c> consoles (Windows only),
/// judged as in <see cref="GroupBroadcastTests"/>: <c>echo T^X</c> prints <c>TX</c>, which its echoed input does not
/// hold.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(nameof(LanguageCollection))]
public sealed class SpecialKeyTriggerTests : IDisposable
{
    private readonly AppLanguage _previousLanguage = L10n.Language;
    private readonly TestUIThread _ui = new();
    private readonly TempDirectory _temp = new();

    public SpecialKeyTriggerTests() => L10n.SetLanguage(AppLanguage.English);

    public void Dispose()
    {
        _ui.Dispose();
        _temp.Dispose();
        L10n.SetLanguage(_previousLanguage);
    }

    private static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows ConPTY");

    private Task OnUIThread(Func<AppCoordinator, string, Task> body) => _ui.RunAsync(async () =>
    {
        var path = _temp.NewStorePath();
        var store = new WorkspaceStore(path, seedDefaultsIfEmpty: false);
        using var sessions = new SessionManager(SynchronizationContext.Current!);
        using var coordinator = new AppCoordinator(store, sessions);
        await body(coordinator, path);
    });

    private static async Task Until(Func<bool> done, string what, double seconds = 20)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(seconds)) Assert.Fail($"timed out waiting for {what}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>How many lines of the session's screen and scrollback are <paramref name="line"/>.</summary>
    private static int Lines(AppCoordinator coordinator, Guid sessionId, string line) =>
        coordinator.Sessions.Controller(sessionId)!.Engine.ReadAllText().Split('\n').Count(text => text.TrimEnd() == line);

    private static Guid OpenCmd(AppCoordinator coordinator, string name)
    {
        var group = coordinator.Store.FindOrCreateGroup("Servers");
        coordinator.OpenProfileInTab(coordinator.Store.CreateProfile(name, group.Id, TerminalKind.Local, localShell: Cmd));
        return coordinator.FocusedSessionId!.Value;
    }

    [Fact]
    public Task AnEmptySlotOpensTheWindowOnItAndTypesNothing() => OnUIThread((coordinator, _) =>
    {
        var requested = new List<int?>();
        var sent = new List<int>();
        coordinator.SpecialKeysRequested += requested.Add;
        coordinator.SpecialKeySent += sent.Add;

        Assert.False(coordinator.TriggerSpecialKey(2));

        Assert.Equal([2], requested);
        Assert.Empty(sent);
        Assert.Null(coordinator.AlertMessage);
        return Task.CompletedTask;
    });

    [Fact]
    public Task WithNoSessionTheAlertNamesTheKey() => OnUIThread((coordinator, _) =>
    {
        coordinator.SpecialKeys.Update(1, "sudo", "not-a-real-secret", appendEnter: true);
        var requested = new List<int?>();
        coordinator.SpecialKeysRequested += requested.Add;

        Assert.False(coordinator.TriggerSpecialKey(1));

        Assert.Empty(requested);
        Assert.Equal(L10n.Tr("special_keys.no_active_session_alert", 1, "sudo"), coordinator.AlertMessage);
        return Task.CompletedTask;
    });

    [Fact]
    public Task AChangeMadeOnAnotherThreadReachesTheWindowOnItsThread() => OnUIThread(async (coordinator, _) =>
    {
        var uiThread = Environment.CurrentManagedThreadId;
        var changedOn = new List<int>();
        coordinator.SpecialKeysChanged += () => changedOn.Add(Environment.CurrentManagedThreadId);

        // On the UI thread a change is passed on at once.
        coordinator.SpecialKeys.Update(1, "", "abc", appendEnter: false);
        Assert.Equal([uiThread], changedOn);
        changedOn.Clear();

        // An MCP grant made elsewhere arrives on the UI thread.
        await Task.Run(() => coordinator.SpecialKeys.GrantMCPAccess(1, 10), TestContext.Current.CancellationToken);
        await Until(() => changedOn.Count > 0, "SpecialKeysChanged");

        Assert.Equal([uiThread], changedOn);
        Assert.True(coordinator.SpecialKeys.HasActiveMCPGrant(1));
    });

    [Fact]
    public async Task AFocusedSessionThatEndedTakesNothing()
    {
        RequireWindows();
        await OnUIThread(async (coordinator, _) =>
        {
            var sessionId = OpenCmd(coordinator, "a");
            var controller = coordinator.Sessions.Controller(sessionId)!;
            await Until(() => controller.Status is TerminalSessionStatus.Running, "the session to run");
            controller.Stop();
            // Still the focused session, and still there: only its state keeps the key out.
            Assert.Equal(sessionId, coordinator.FocusedSessionId);
            Assert.Same(controller, coordinator.Sessions.Controller(sessionId));
            Assert.False(controller.Status.IsActive);
            coordinator.SpecialKeys.Update(3, "", "echo SK^X", appendEnter: true);
            var sent = new List<int>();
            coordinator.SpecialKeySent += sent.Add;

            Assert.False(coordinator.TriggerSpecialKey(3));

            Assert.Empty(sent);
            Assert.Equal(L10n.Tr("special_keys.no_active_session_alert", 3, L10n.Tr("special_keys.default_name", 3)), coordinator.AlertMessage);
        });
    }

    [Fact]
    public async Task AKeyRunsOnceInTheFocusedSessionAndLiveKeysDoNotMirrorIt()
    {
        RequireWindows();
        await OnUIThread(async (coordinator, storePath) =>
        {
            var other = OpenCmd(coordinator, "b");
            var focused = OpenCmd(coordinator, "a");
            Assert.NotEqual(other, focused);
            coordinator.ToggleBroadcastBar(coordinator.Store.FindOrCreateGroup("Servers").Id);
            coordinator.SetLiveKeystrokeBroadcast(true);
            Assert.Equal(2, coordinator.BroadcastSelectedProfiles.Count);
            const string Secret = "echo SK^X";
            coordinator.SpecialKeys.Update(1, "", Secret, appendEnter: true);
            var focusedBy = new List<Guid>();
            var sent = new List<int>();
            coordinator.FocusRequested += focusedBy.Add;
            coordinator.SpecialKeySent += sent.Add;

            Assert.True(coordinator.TriggerSpecialKey(1));

            Assert.Equal([focused], focusedBy);
            Assert.Equal([1], sent);
            await Until(() => Lines(coordinator, focused, "SKX") == 1, "the key in the focused session");
            // A fence: the other session ran a later command, so a mirrored key would have run before it.
            coordinator.Sessions.Controller(other)!.SendRaw(Encoding.ASCII.GetBytes("echo FENCE^X\r"));
            await Until(() => Lines(coordinator, other, "FENCEX") == 1, "the fence");
            Assert.Equal(0, Lines(coordinator, other, "SKX"));
            coordinator.Sessions.Controller(focused)!.SendRaw(Encoding.ASCII.GetBytes("echo FENCE^X\r"));
            await Until(() => Lines(coordinator, focused, "FENCEX") == 1, "the fence");
            Assert.Equal(1, Lines(coordinator, focused, "SKX"));
            Assert.DoesNotContain(Secret, await File.ReadAllTextAsync(storePath, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        });
    }
}
