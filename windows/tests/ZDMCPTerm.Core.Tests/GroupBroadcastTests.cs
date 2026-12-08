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
/// The group broadcast of <see cref="AppCoordinator"/>: the bar's state, a command sent to the chosen terminals, and
/// live keys mirrored to them. The macOS code has no tests; these pin what it does. The sessions are real
/// <c>cmd.exe</c> consoles (Windows only), each judged by its own screen: a command <c>echo T^X</c> prints the line
/// <c>TX</c>, which its echoed input does not hold, so the number of such lines is the number of times it ran there.
/// What a session must not have received is checked after a fence, a later command sent to it alone has run.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(nameof(LanguageCollection))]
public sealed class GroupBroadcastTests : IDisposable
{
    private readonly AppLanguage _previousLanguage = L10n.Language;
    private readonly TestUIThread _ui = new();
    private readonly TempDirectory _temp = new();
    private int _fences;

    public GroupBroadcastTests() => L10n.SetLanguage(AppLanguage.English);

    public void Dispose()
    {
        _ui.Dispose();
        _temp.Dispose();
        L10n.SetLanguage(_previousLanguage);
    }

    private static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "needs Windows ConPTY");

    private Task OnUIThread(Func<AppCoordinator, List<string>, Task> body, bool seed = true) => _ui.RunAsync(async () =>
    {
        var store = new WorkspaceStore(_temp.NewStorePath(), seedDefaultsIfEmpty: seed);
        using var sessions = new SessionManager(SynchronizationContext.Current!);
        using var coordinator = new AppCoordinator(store, sessions);
        var log = new List<string>();
        coordinator.Changed += () => log.Add("changed");
        await body(coordinator, log);
    });

    private static TerminalProfile CmdProfile(AppCoordinator coordinator, string name, string groupName) =>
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

    /// <summary>How many lines of the session's screen and scrollback are <paramref name="line"/>.</summary>
    private static int Lines(AppCoordinator coordinator, Guid sessionId, string line) =>
        coordinator.Sessions.Controller(sessionId)!.Engine.ReadAllText().Split('\n').Count(text => text.TrimEnd() == line);

    private static byte[] Echo(string token) => Encoding.ASCII.GetBytes($"echo {token}^X\r");

    /// <summary>Sends each session, as raw input to it alone, a command and waits until it ran: what reached the
    /// session before it has run too.</summary>
    private async Task Fence(AppCoordinator coordinator, params Guid[] sessions)
    {
        var token = $"FENCE{++_fences}";
        foreach (var sessionId in sessions) coordinator.Sessions.Controller(sessionId)!.SendRaw(Echo(token));
        foreach (var sessionId in sessions) await Until(() => Lines(coordinator, sessionId, token + "X") == 1, $"{token} in {sessionId}");
    }

    /// <summary>Checks how many times <c>echo <paramref name="token"/>^X</c> ran in each session, in their order.</summary>
    private async Task Expect(AppCoordinator coordinator, string token, int[] expected, params Guid[] sessions)
    {
        await Fence(coordinator, sessions);
        Assert.Equal(expected, sessions.Select(sessionId => Lines(coordinator, sessionId, token + "X")));
    }

    /// <summary>
    /// Servers: <c>a</c>, <c>b</c> in two sessions (a split), <c>c</c> never opened, <c>x</c> left out with a chip;
    /// Local: <c>o</c>. The bar is shown for Servers. Waits for every prompt.
    /// </summary>
    private static async Task<(TerminalProfile A, TerminalProfile B, TerminalProfile X, Guid A1, Guid B1, Guid B2, Guid X1, Guid O1)> Open(AppCoordinator coordinator)
    {
        var a = CmdProfile(coordinator, "a", "Servers");
        var b = CmdProfile(coordinator, "b", "Servers");
        CmdProfile(coordinator, "c", "Servers");
        var x = CmdProfile(coordinator, "x", "Servers");
        var o = CmdProfile(coordinator, "o", "Local");
        Guid OpenTab(TerminalProfile profile)
        {
            coordinator.OpenProfileInTab(profile);
            return coordinator.FocusedSessionId!.Value;
        }
        var (a1, b1) = (OpenTab(a), OpenTab(b));
        coordinator.SplitFocusedPane(SplitAxis.Horizontal);
        var b2 = coordinator.FocusedSessionId!.Value;
        var (x1, o1) = (OpenTab(x), OpenTab(o));
        Assert.Equal([b1, b2], coordinator.Sessions.Controllers(b.Id).Select(controller => controller.SessionId));
        foreach (var sessionId in new[] { a1, b1, b2, x1, o1 })
        {
            await Until(() => coordinator.Sessions.Controller(sessionId)!.Engine.ReadAllText().Contains('>'), $"the prompt of {sessionId}");
        }
        var servers = coordinator.Store.GroupNamed("Servers")!.Id;
        coordinator.ToggleBroadcastBar(servers);
        coordinator.SetBroadcastExcluded(x.Id, excluded: true);
        Assert.Equal(["a", "b", "x"], coordinator.BroadcastEligibleProfiles.Select(profile => profile.UniqueName));
        Assert.Equal(["a", "b"], coordinator.BroadcastSelectedProfiles.Select(profile => profile.UniqueName));
        return (a, b, x, a1, b1, b2, x1, o1);
    }

    [Fact]
    public async Task TheBarFollowsTheGroupTheUserChoosesUnlessLiveKeysAreOn()
    {
        await OnUIThread((coordinator, log) =>
        {
            var store = coordinator.Store;
            var (local, ssh) = (store.GroupNamed("Local")!.Id, store.GroupNamed("SSH")!.Id);
            var servers = store.FindOrCreateGroup("Servers").Id;
            var web = store.CreateProfile("web", servers, TerminalKind.Local, localShell: Cmd);
            Assert.Equal(store.Groups[0].Id, coordinator.BroadcastTargetGroupId);
            Assert.False(coordinator.IsShowingBroadcastBar);

            // The toolbar shows it for the target it has; the picker keeps the chips.
            coordinator.ToggleBroadcastBar();
            Assert.True(coordinator.IsShowingBroadcastBar);
            Assert.Equal(local, coordinator.BroadcastTargetGroupId);
            coordinator.SetBroadcastExcluded(web.Id, excluded: true);
            coordinator.SetBroadcastTargetGroup(servers);
            Assert.Equal(web.Id, Assert.Single(coordinator.BroadcastExcludedProfileIds));
            // Nothing runs: nothing to choose, nothing sent.
            Assert.Empty(coordinator.BroadcastEligibleProfiles);
            Assert.False(coordinator.SendGroupBroadcastCommand("echo hi"));

            // Choosing a group in the sidebar retargets the bar and takes every terminal back.
            log.Clear();
            coordinator.SelectGroup(ssh);
            Assert.Equal(ssh, coordinator.BroadcastTargetGroupId);
            Assert.Empty(coordinator.BroadcastExcludedProfileIds);
            Assert.Equal(["changed"], log);

            // Not while live keys are on; a group's own button still retargets, and keeps live keys on.
            coordinator.SetLiveKeystrokeBroadcast(true);
            coordinator.SetBroadcastExcluded(web.Id, excluded: true);
            coordinator.SelectGroup(local);
            Assert.Equal(ssh, coordinator.BroadcastTargetGroupId);
            Assert.Equal(web.Id, Assert.Single(coordinator.BroadcastExcludedProfileIds));
            coordinator.ToggleBroadcastBar(servers);
            Assert.Equal(servers, coordinator.BroadcastTargetGroupId);
            Assert.Empty(coordinator.BroadcastExcludedProfileIds);
            Assert.True(coordinator.IsShowingBroadcastBar);
            Assert.True(coordinator.IsLiveKeystrokeBroadcastEnabled);

            // The banner's stop leaves the bar; hiding the bar, by the toolbar or its close button, ends live keys.
            coordinator.SetLiveKeystrokeBroadcast(false);
            Assert.True(coordinator.IsShowingBroadcastBar);
            coordinator.SetLiveKeystrokeBroadcast(true);
            coordinator.ToggleBroadcastBar();
            Assert.False(coordinator.IsShowingBroadcastBar);
            Assert.False(coordinator.IsLiveKeystrokeBroadcastEnabled);
            coordinator.ToggleBroadcastBar(servers);
            coordinator.SetLiveKeystrokeBroadcast(true);
            coordinator.CloseBroadcastBar();
            Assert.False(coordinator.IsShowingBroadcastBar);
            Assert.False(coordinator.IsLiveKeystrokeBroadcastEnabled);

            // A change is told once; the same state again is no change.
            log.Clear();
            coordinator.CloseBroadcastBar();
            coordinator.SetBroadcastExcluded(web.Id, excluded: false);
            coordinator.SetBroadcastTargetGroup(servers);
            Assert.Empty(log);
            coordinator.SetBroadcastExcluded(web.Id, excluded: true);
            Assert.Equal(["changed"], log);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ShownWithNoTargetTheBarTakesTheFirstGroup()
    {
        await OnUIThread((coordinator, _) =>
        {
            Assert.Null(coordinator.BroadcastTargetGroupId);
            var servers = coordinator.Store.FindOrCreateGroup("Servers").Id;
            coordinator.ToggleBroadcastBar();
            Assert.Equal(servers, coordinator.BroadcastTargetGroupId);

            // A deleted target stays the target, with nothing to send to.
            coordinator.DeleteGroup(coordinator.Store.GroupById(servers)!);
            Assert.Equal(servers, coordinator.BroadcastTargetGroupId);
            Assert.Empty(coordinator.BroadcastEligibleProfiles);
            return Task.CompletedTask;
        }, seed: false);
    }

    [Fact]
    public async Task ACommandRunsOnceInEachSessionOfTheChosenTerminals()
    {
        RequireWindows();
        await OnUIThread(async (coordinator, _) =>
        {
            var (a, b, _, a1, b1, b2, x1, o1) = await Open(coordinator);
            Assert.False(coordinator.SendGroupBroadcastCommand(" \t "));

            // Trimmed; Enter after it, and for a line feed inside it.
            Assert.True(coordinator.SendGroupBroadcastCommand("  echo C1^X\necho C2^X  "));
            await Expect(coordinator, "C1", [1, 1, 1, 0, 0], a1, b1, b2, x1, o1);
            await Expect(coordinator, "C2", [1, 1, 1, 0, 0], a1, b1, b2, x1, o1);

            // Every terminal left out: nothing is sent.
            coordinator.SetBroadcastExcluded(a.Id, excluded: true);
            coordinator.SetBroadcastExcluded(b.Id, excluded: true);
            Assert.Empty(coordinator.BroadcastSelectedProfiles);
            Assert.False(coordinator.SendGroupBroadcastCommand("echo C3^X"));
            await Expect(coordinator, "C3", [0, 0, 0, 0, 0], a1, b1, b2, x1, o1);
        });
    }

    [Fact]
    public async Task LiveKeysReachTheOtherChosenSessionsOnce()
    {
        RequireWindows();
        await OnUIThread(async (coordinator, _) =>
        {
            var (_, _, _, a1, b1, b2, x1, o1) = await Open(coordinator);
            void Type(Guid sessionId, string token) => coordinator.Sessions.Controller(sessionId)!.SendUserInput(Echo(token));

            // Off: what is typed stays where it was typed.
            Type(a1, "L1");
            await Expect(coordinator, "L1", [1, 0, 0, 0, 0], a1, b1, b2, x1, o1);

            coordinator.SetLiveKeystrokeBroadcast(true);
            Type(a1, "L2");
            await Expect(coordinator, "L2", [1, 1, 1, 0, 0], a1, b1, b2, x1, o1);
            // From one session of a terminal: its other session gets it too.
            Type(b1, "L3");
            await Expect(coordinator, "L3", [1, 1, 1, 0, 0], a1, b1, b2, x1, o1);
            // From a terminal left out, or of another group: not mirrored.
            Type(x1, "L4");
            await Expect(coordinator, "L4", [0, 0, 0, 1, 0], a1, b1, b2, x1, o1);
            Type(o1, "L5");
            await Expect(coordinator, "L5", [0, 0, 0, 0, 1], a1, b1, b2, x1, o1);
            // MCP input is not typed by the user.
            coordinator.Sessions.SendInput(a1, Echo("L6"));
            await Expect(coordinator, "L6", [1, 0, 0, 0, 0], a1, b1, b2, x1, o1);

            // Live keys end with the banner's stop and with the bar.
            coordinator.SetLiveKeystrokeBroadcast(false);
            Type(a1, "L7");
            await Expect(coordinator, "L7", [1, 0, 0, 0, 0], a1, b1, b2, x1, o1);
            coordinator.SetLiveKeystrokeBroadcast(true);
            coordinator.CloseBroadcastBar();
            coordinator.ToggleBroadcastBar();
            Assert.False(coordinator.IsLiveKeystrokeBroadcastEnabled);
            Type(a1, "L8");
            await Expect(coordinator, "L8", [1, 0, 0, 0, 0], a1, b1, b2, x1, o1);
        });
    }
}
