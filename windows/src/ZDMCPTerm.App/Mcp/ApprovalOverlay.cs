using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ZDMCPTerm.Core.State;

namespace ZDMCPTerm.App.Mcp;

/// <summary>
/// The waiting requests' cards at the top right of the terminals (macOS <c>MainWindowView</c>'s overlay): special
/// key cards above MCP cards, oldest first, at most 465 wide. It holds no state of its own; <see cref="Refresh"/>
/// brings it to the queues, keeping the card of each request that still waits.
/// </summary>
internal sealed class ApprovalOverlay : StackPanel
{
    private readonly MCPCoordinator _mcp;
    private readonly Func<int> _defaultMinutes;
    private readonly Action<string> _trace;
    private readonly Dictionary<Guid, ApprovalCard> _cards = [];
    private readonly DispatcherTimer _clock;

    /// <param name="defaultMinutes">The policy's temporary grant, which an MCP card starts with.</param>
    public ApprovalOverlay(MCPCoordinator mcp, Func<int> defaultMinutes, Action<string> trace)
    {
        _mcp = mcp;
        _defaultMinutes = defaultMinutes;
        _trace = trace;
        MaxWidth = 465;
        Margin = new Thickness(16);
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Top;
        Visibility = Visibility.Collapsed;
        _clock = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Tick(), Dispatcher);
        _clock.Stop();
    }

    /// <returns>Whether a card came or went.</returns>
    public bool Refresh()
    {
        var wanted = new List<(Guid Id, Func<ApprovalCard> Make, string Trace)>();
        foreach (var request in _mcp.SpecialKeyApprovals.PendingRequests)
        {
            wanted.Add((request.Id, () => new SpecialKeyApprovalCard(_mcp, request),
                $"key {McpLook.ShortId(request.Id)} slot {request.Slot} {request.TargetName}"));
        }
        foreach (var request in _mcp.Approvals.PendingRequests)
        {
            wanted.Add((request.Id, () => new MCPApprovalCard(_mcp, request, _defaultMinutes()),
                $"mcp {McpLook.ShortId(request.Id)} {request.ToolName} {request.TargetName}{(request.IsPreApproval ? " pre" : "")}"));
        }

        var ids = wanted.Select(entry => entry.Id).ToHashSet();
        var changed = false;
        foreach (var id in _cards.Keys.Where(id => !ids.Contains(id)).ToList())
        {
            _cards.Remove(id);
            changed = true;
            _trace($"approval gone {McpLook.ShortId(id)}");
        }
        Children.Clear();
        foreach (var (id, make, trace) in wanted)
        {
            if (!_cards.TryGetValue(id, out var card))
            {
                card = make();
                _cards[id] = card;
                changed = true;
                _trace($"approval {trace}");
            }
            Children.Add(card);
        }

        Visibility = _cards.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_cards.Count > 0 && !_clock.IsEnabled) _clock.Start();
        else if (_cards.Count == 0) _clock.Stop();
        return changed;
    }

    public void Stop() => _clock.Stop();

    private void Tick()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var card in _cards.Values) card.Tick(now);
    }
}
