using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Security;

namespace ZDMCPTerm.Core.State;

/// <summary>
/// The special keys (macOS <c>AppCoordinator</c>, "Special Keys"): three secrets kept in memory that the toolbar, a
/// shortcut or MCP types into a terminal, and the window that sets them.
/// </summary>
/// <remarks>
/// <para>A key goes to the focused session as raw input, as macOS <c>sendInput</c> does: live broadcast keys do not
/// mirror it to the other sessions (docs/WINDOWS_PORT.ko.md, 51).</para>
/// <para>The store raises its change on the thread that made it. A change made on the UI thread is passed on at once;
/// one made elsewhere is posted to the UI thread first, so the window sees <see cref="SpecialKeysChanged"/> only
/// there.</para>
/// </remarks>
public sealed partial class AppCoordinator
{
    /// <summary>The three keys and their MCP grants, in memory only.</summary>
    public SpecialKeyStore SpecialKeys { get; } = new();

    /// <summary>A key, or a grant, changed. UI thread.</summary>
    public event Action? SpecialKeysChanged;

    /// <summary>The special keys window should open, with the slot to bring forward (or none).</summary>
    public event Action<int?>? SpecialKeysRequested;

    /// <summary>A key was typed into a session, for the toolbar's button to flash.</summary>
    public event Action<int>? SpecialKeySent;

    /// <summary>The toolbar's settings button, Ctrl+Alt+Shift+K, a slot's Edit… (macOS
    /// <c>presentSpecialKeysSheet</c>).</summary>
    public void PresentSpecialKeys(int? slot = null)
    {
        _thread.Verify();
        ObjectDisposedException.ThrowIf(_disposed, this);
        SpecialKeysRequested?.Invoke(slot);
    }

    /// <summary>
    /// Types the slot's key into the focused session and gives that session the keys (macOS
    /// <c>triggerSpecialKey</c>). An empty slot opens the window on it instead; with no running session focused, the
    /// alert says so. True when the key was typed.
    /// </summary>
    public bool TriggerSpecialKey(int slot)
    {
        _thread.Verify();
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (SpecialKeys.Slot(slot) is not { IsConfigured: true } key)
        {
            PresentSpecialKeys(slot);
            return false;
        }
        var sent = false;
        Mutate(() =>
        {
            if (FocusedSessionId is not { } sessionId
                || Sessions.Controller(sessionId) is not { Status.IsActive: true } controller)
            {
                SetAlert(L10n.Tr("special_keys.no_active_session_alert", slot, key.DisplayName));
                return;
            }
            if (SpecialKeys.PayloadData(slot) is not { } payload) return;
            controller.SendRaw(payload);
            RequestFocus(sessionId);
            sent = true;
        });
        if (sent) SpecialKeySent?.Invoke(slot);
        return sent;
    }

    private void OnSpecialKeysChanged()
    {
        if (_thread.IsCurrentThread)
        {
            RaiseSpecialKeysChanged();
            return;
        }
        _thread.Post(RaiseSpecialKeysChanged);
    }

    private void RaiseSpecialKeysChanged()
    {
        if (!_disposed) SpecialKeysChanged?.Invoke();
    }
}
