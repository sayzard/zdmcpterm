using System.Text;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Security;

/// <summary>
/// One special key slot (1, 2 or 3). The value lives in memory only and is never written anywhere; this record's
/// <see cref="ToString"/> leaves it out so it cannot reach a log or a test report.
/// </summary>
public sealed record SpecialKeySlot
{
    public SpecialKeySlot(int slot, string label = "", string value = "", bool appendEnter = false)
    {
        Slot = slot;
        Label = label;
        Value = value;
        AppendEnter = appendEnter;
    }

    public int Slot { get; }
    public string Label { get; init; }
    public string Value { get; init; }
    public bool AppendEnter { get; init; }

    public int Id => Slot;

    public bool IsConfigured => Value.Length > 0;

    public string TrimmedLabel => SwiftText.Trim(Label);

    public string DisplayName => TrimmedLabel is { Length: > 0 } name ? name : L10n.Tr("special_keys.default_name", Slot);

    /// <summary>"Key #1 · sudo  [•••• · 12 chars · +Enter]": the length, never the value.</summary>
    public string MaskedSummary(bool? pressEnterOverride = null)
    {
        var willEnter = pressEnterOverride ?? AppendEnter;
        var namePart = TrimmedLabel.Length == 0 ? "" : $" · {TrimmedLabel}";
        var enterPart = willEnter ? $" · {L10n.Tr("toolbar.special_key.enter_tag")}" : "";
        var length = SwiftText.Count(Value);
        var dots = new string('•', Math.Clamp(length, 4, 12));
        return L10n.Tr("special_keys.masked_summary", Slot, namePart, dots, length, enterPart);
    }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Slot = {Slot}, Label = {Label}, IsConfigured = {IsConfigured}, AppendEnter = {AppendEnter}");
        return true;
    }
}

/// <summary>How long MCP may type one special key slot without asking again.</summary>
public abstract record SpecialKeyGrant
{
    private SpecialKeyGrant()
    {
    }

    public sealed record SingleUse : SpecialKeyGrant;

    public sealed record Until(DateTimeOffset Expiry) : SpecialKeyGrant;

    public sealed record UntilAppExit : SpecialKeyGrant;

    public bool IsActive(DateTimeOffset now) => this is not Until until || until.Expiry > now;

    public DateTimeOffset? ExpiresAt => this is Until until ? until.Expiry : null;

    /// <summary>Whole seconds left, rounded up (0 once expired), or <c>null</c> for a grant without an end.</summary>
    public long? RemainingSeconds(DateTimeOffset now) => this is Until until ? Math.Max(0, CeilingSeconds(until.Expiry - now)) : null;

    /// <summary>The <c>mcp_grant</c> value MCP tools report.</summary>
    public string McpGrantKind => this switch
    {
        SingleUse => "once",
        Until => "temporary",
        _ => "until_exit",
    };

    public string StatusDescription(DateTimeOffset now)
    {
        switch (this)
        {
            case SingleUse:
                return L10n.Tr("special_keys.grant.once");
            case UntilAppExit:
                return L10n.Tr("special_keys.grant.until_quit");
        }

        var remaining = CeilingSeconds(((Until)this).Expiry - now);
        if (remaining <= 0) return L10n.Tr("special_keys.grant.expired");
        if (remaining >= 3600)
        {
            var hours = remaining / 3600;
            var minutes = remaining % 3600 / 60;
            return minutes > 0
                ? L10n.Tr("special_keys.grant.hours_mins_left", hours, minutes)
                : L10n.Tr("special_keys.grant.hours_left", hours);
        }
        if (remaining >= 60) return L10n.Tr("special_keys.grant.mins_left", (remaining + 59) / 60);
        return L10n.Tr("special_keys.grant.secs_left", remaining);
    }

    private static long CeilingSeconds(TimeSpan span) => (long)Math.Ceiling(span.TotalSeconds);
}

/// <summary>
/// Port of the macOS <c>SpecialKeyStore</c>: the three special keys and their MCP grants, in memory only (never
/// in <c>workspace.json</c>, the registry, Credential Manager or a log). Thread-safe; <see cref="Changed"/> is
/// raised after the lock is released, on the thread that made the change.
/// </summary>
public sealed class SpecialKeyStore
{
    public static readonly IReadOnlyList<int> ValidSlots = [1, 2, 3];

    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private readonly Dictionary<int, SpecialKeyGrant> _grants = [];
    private SpecialKeySlot[] _slots;

    public SpecialKeyStore(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _slots = EmptySlots();
    }

    public event Action? Changed;

    public IReadOnlyList<SpecialKeySlot> Slots
    {
        get
        {
            lock (_gate) return [.. _slots];
        }
    }

    /// <summary>Every grant by slot, active or not (see <see cref="ActiveGrant"/>).</summary>
    public IReadOnlyDictionary<int, SpecialKeyGrant> McpGrants
    {
        get
        {
            lock (_gate) return new Dictionary<int, SpecialKeyGrant>(_grants);
        }
    }

    public SpecialKeySlot? Slot(int number)
    {
        lock (_gate) return Array.Find(_slots, slot => slot.Slot == number);
    }

    /// <summary>
    /// Sets a slot. A new value (or clearing it) revokes that slot's MCP grant, so MCP must ask again; a new label or
    /// Enter setting keeps it.
    /// </summary>
    public void Update(int slot, string label, string value, bool appendEnter)
    {
        lock (_gate)
        {
            var index = Array.FindIndex(_slots, existing => existing.Slot == slot);
            if (index < 0) return;
            var previousValue = _slots[index].Value;
            _slots[index] = _slots[index] with { Label = SwiftText.Trim(label), Value = value, AppendEnter = appendEnter };
            if (!string.Equals(value, previousValue, StringComparison.Ordinal) || value.Length == 0)
            {
                _grants.Remove(slot);
            }
        }
        Changed?.Invoke();
    }

    public void Clear(int slot)
    {
        lock (_gate)
        {
            var index = Array.FindIndex(_slots, existing => existing.Slot == slot);
            if (index < 0) return;
            _slots[index] = new SpecialKeySlot(slot);
            _grants.Remove(slot);
        }
        Changed?.Invoke();
    }

    public void ClearAll()
    {
        lock (_gate)
        {
            _slots = EmptySlots();
            _grants.Clear();
        }
        Changed?.Invoke();
    }

    /// <summary>The slot's grant if it is still active (read-only; an expired grant stays until pruned).</summary>
    public SpecialKeyGrant? ActiveGrant(int slot, DateTimeOffset? at = null)
    {
        var now = at ?? _time.GetUtcNow();
        lock (_gate) return _grants.TryGetValue(slot, out var grant) && grant.IsActive(now) ? grant : null;
    }

    public bool HasActiveMCPGrant(int slot, DateTimeOffset? at = null) => ActiveGrant(slot, at) is not null;

    public void PruneExpiredGrants(DateTimeOffset? at = null)
    {
        var now = at ?? _time.GetUtcNow();
        List<int> expired;
        lock (_gate)
        {
            expired = [.. _grants.Where(entry => !entry.Value.IsActive(now)).Select(entry => entry.Key)];
            foreach (var slot in expired) _grants.Remove(slot);
        }
        if (expired.Count > 0) Changed?.Invoke();
    }

    public void GrantMCPSingleUse(int slot) => SetGrant(slot, new SpecialKeyGrant.SingleUse());

    public void ConsumeSingleUseGrantIfNeeded(int slot)
    {
        bool consumed;
        lock (_gate) consumed = _grants.TryGetValue(slot, out var grant) && grant is SpecialKeyGrant.SingleUse && _grants.Remove(slot);
        if (consumed) Changed?.Invoke();
    }

    /// <summary>Lets MCP type the slot for <paramref name="minutes"/> (at least 1) from <paramref name="from"/>.</summary>
    public void GrantMCPAccess(int slot, int minutes, DateTimeOffset? from = null) =>
        SetGrant(slot, new SpecialKeyGrant.Until((from ?? _time.GetUtcNow()).AddMinutes(Math.Max(1, minutes))));

    public void GrantMCPAccessUntilExit(int slot) => SetGrant(slot, new SpecialKeyGrant.UntilAppExit());

    public void RevokeMCPGrant(int slot)
    {
        bool removed;
        lock (_gate) removed = _grants.Remove(slot);
        if (removed) Changed?.Invoke();
    }

    public void RevokeAllMCPGrants()
    {
        lock (_gate) _grants.Clear();
        Changed?.Invoke();
    }

    /// <summary>The UTF-8 bytes to type: the value, then CR when Enter is pressed. <c>null</c> for an empty slot.</summary>
    public byte[]? PayloadData(int slot, bool? pressEnterOverride = null)
    {
        if (Slot(slot) is not { IsConfigured: true } key) return null;
        var text = (pressEnterOverride ?? key.AppendEnter) ? key.Value + "\r" : key.Value;
        return Encoding.UTF8.GetBytes(text);
    }

    /// <summary>
    /// Replaces every configured value of 3 or more characters with <c>[REDACTED_SPECIAL_KEY_#n]</c>, longest first,
    /// so screen and output text sent to MCP never carries a secret the terminal echoed.
    /// </summary>
    public string RedactSecrets(string text)
    {
        if (text.Length == 0) return text;
        var scrubbed = text;
        foreach (var slot in Slots.Where(slot => SwiftText.Count(slot.Value) >= 3).OrderByDescending(slot => SwiftText.Count(slot.Value)))
        {
            scrubbed = scrubbed.Replace(slot.Value, $"[REDACTED_SPECIAL_KEY_#{slot.Slot}]", StringComparison.Ordinal);
        }
        return scrubbed;
    }

    private void SetGrant(int slot, SpecialKeyGrant grant)
    {
        if (!ValidSlots.Contains(slot)) return;
        lock (_gate) _grants[slot] = grant;
        Changed?.Invoke();
    }

    private static SpecialKeySlot[] EmptySlots() => [.. ValidSlots.Select(slot => new SpecialKeySlot(slot))];
}
