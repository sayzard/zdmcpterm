using System.Text;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.State;

/// <summary>
/// The group broadcast (macOS <c>AppCoordinator</c>, "Group Broadcast"): a command sent to the chosen running
/// terminals of one group and, with live keys on, what the user types into one of them sent to the others.
/// </summary>
/// <remarks>
/// <para>Only what the user types into a session's view is mirrored (<see cref="TerminalSessionController.SendUserInput"/>:
/// keys and the IME's text). Focus reports, the arrow keys the wheel sends a full-screen program, the engine's
/// answers to queries, MCP input, broadcasts and startup commands are not. macOS mirrors everything its terminal
/// view writes, those answers included (docs/WINDOWS_PORT.ko.md, 50).</para>
/// <para>Mirrored bytes and the command go to the sessions as raw input, which raises no keystroke: nothing is
/// mirrored twice.</para>
/// </remarks>
public sealed partial class AppCoordinator
{
    private readonly HashSet<Guid> _broadcastExcluded = [];
    private bool _broadcastChanged;

    public bool IsShowingBroadcastBar { get; private set; }

    /// <summary>The group the bar sends to; it may have been deleted since, and then nothing is sent.</summary>
    public Guid? BroadcastTargetGroupId { get; private set; }

    public bool IsLiveKeystrokeBroadcastEnabled { get; private set; }

    /// <summary>Terminals the user left out with the bar's chips (of any group).</summary>
    public IReadOnlySet<Guid> BroadcastExcludedProfileIds
    {
        get
        {
            _thread.Verify();
            return _broadcastExcluded;
        }
    }

    /// <summary>The target group's terminals with a running session, in the sidebar's order.</summary>
    public IReadOnlyList<TerminalProfile> BroadcastEligibleProfiles
    {
        get
        {
            _thread.Verify();
            return BroadcastTargetGroupId is { } groupId
                ? [.. Store.ProfilesIn(groupId).Where(profile => Sessions.ProfileStatus(profile.Id).IsActive)]
                : [];
        }
    }

    /// <summary>The terminals a command or a live key goes to: the eligible ones not left out.</summary>
    public IReadOnlyList<TerminalProfile> BroadcastSelectedProfiles =>
        [.. BroadcastEligibleProfiles.Where(profile => !_broadcastExcluded.Contains(profile.Id))];

    /// <summary>
    /// With a group (the sidebar's button and menu), shows the bar for it: the group becomes the target with no
    /// terminal left out, also while live keys are on. Without one (the toolbar, Ctrl+Alt+Shift+B), shows or hides
    /// the bar; shown with no target, it takes the first group, and hidden, it turns live keys off.
    /// </summary>
    public void ToggleBroadcastBar(Guid? groupId = null) => Mutate(() =>
    {
        if (groupId is { } id)
        {
            RetargetBroadcast(id);
            SetBroadcastShowing(true);
            return;
        }
        SetBroadcastShowing(!IsShowingBroadcastBar);
        if (IsShowingBroadcastBar && BroadcastTargetGroupId is null) SetBroadcastTarget(Store.Groups.FirstOrDefault()?.Id);
        if (!IsShowingBroadcastBar) SetLiveKeystrokes(false);
    });

    /// <summary>The bar's close button: hides it and turns live keys off.</summary>
    public void CloseBroadcastBar() => Mutate(() =>
    {
        SetBroadcastShowing(false);
        SetLiveKeystrokes(false);
    });

    /// <summary>The bar's group picker; the terminals left out stay so.</summary>
    public void SetBroadcastTargetGroup(Guid groupId) => Mutate(() => SetBroadcastTarget(groupId));

    /// <summary>A chip of the bar: leaves the terminal out of the broadcast or takes it back.</summary>
    public void SetBroadcastExcluded(Guid profileId, bool excluded) => Mutate(() =>
    {
        if (excluded ? _broadcastExcluded.Add(profileId) : _broadcastExcluded.Remove(profileId)) _broadcastChanged = true;
    });

    /// <summary>The bar's switch, and the banner's stop button (which leaves the bar shown).</summary>
    public void SetLiveKeystrokeBroadcast(bool enabled) => Mutate(() => SetLiveKeystrokes(enabled));

    /// <summary>
    /// Sends the trimmed command and Enter to every running session of the chosen terminals (macOS
    /// <c>sendGroupBroadcastCommand</c>). A line feed inside it is sent as Enter, as MCP's <c>broadcast_to_group</c>
    /// does (<see cref="ConsoleLineEnds"/>). False when nothing was sent, for a blank command or no terminal chosen;
    /// the bar then keeps the text.
    /// </summary>
    public bool SendGroupBroadcastCommand(string text)
    {
        _thread.Verify();
        ObjectDisposedException.ThrowIf(_disposed, this);
        var command = text.Trim();
        if (command.Length == 0) return false;
        var targets = BroadcastSelectedProfiles;
        if (targets.Count == 0) return false;
        var payload = Encoding.UTF8.GetBytes(ConsoleLineEnds.EnterForLineFeeds(command) + "\r");
        foreach (var profile in targets) SendToRunningSessions(profile.Id, payload, except: null);
        return true;
    }

    /// <summary>
    /// What the user typed into a session, while live keys are on and its terminal is chosen, goes to the chosen
    /// terminals' other running sessions, the same terminal's other sessions too (macOS
    /// <c>mirrorLiveBroadcastKeystroke</c>). Called from inside the view's key handling: it never throws.
    /// </summary>
    private void OnUserKeystroke(Guid sourceSessionId, byte[] data)
    {
        if (_disposed || !IsShowingBroadcastBar || !IsLiveKeystrokeBroadcastEnabled) return;
        var targets = BroadcastSelectedProfiles;
        if (Sessions.ProfileIdOf(sourceSessionId) is not { } source || !targets.Any(profile => profile.Id == source)) return;
        foreach (var profile in targets) SendToRunningSessions(profile.Id, data, except: sourceSessionId);
    }

    /// <summary>Raw input, which a session that ended drops; no keystroke is raised for it.</summary>
    private void SendToRunningSessions(Guid profileId, byte[] data, Guid? except)
    {
        foreach (var controller in Sessions.Controllers(profileId))
        {
            if (controller.Status.IsActive && controller.SessionId != except) controller.SendRaw(data);
        }
    }

    /// <summary>The bar follows the group the user chose (<see cref="SelectGroup"/>, a group's button).</summary>
    private void RetargetBroadcast(Guid groupId)
    {
        SetBroadcastTarget(groupId);
        if (_broadcastExcluded.Count == 0) return;
        _broadcastExcluded.Clear();
        _broadcastChanged = true;
    }

    private void SetBroadcastTarget(Guid? groupId)
    {
        if (BroadcastTargetGroupId == groupId) return;
        BroadcastTargetGroupId = groupId;
        _broadcastChanged = true;
    }

    private void SetBroadcastShowing(bool showing)
    {
        if (IsShowingBroadcastBar == showing) return;
        IsShowingBroadcastBar = showing;
        _broadcastChanged = true;
    }

    private void SetLiveKeystrokes(bool enabled)
    {
        if (IsLiveKeystrokeBroadcastEnabled == enabled) return;
        IsLiveKeystrokeBroadcastEnabled = enabled;
        _broadcastChanged = true;
    }
}
