using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;

namespace ZDMCPTerm.App.Workspace;

/// <summary>
/// One split of a tab (macOS <c>SplitPaneView</c>'s split case): two hosts and a splitter. The window keeps one per
/// split id and only swaps what the hosts show, so panes are not rebuilt when the tree changes around them.
/// </summary>
internal sealed class SplitView : Grid
{
    private const double SplitterThickness = 5;
    private readonly AppCoordinator _coordinator;
    private readonly Border _first = new();
    private readonly Border _second = new();
    private readonly GridSplitter _splitter = new() { Background = Palette.Separator, ShowsPreview = false, Focusable = false };
    private SplitAxis? _axis;
    private Guid _tabId;
    private bool _dragging;

    public SplitView(AppCoordinator coordinator, Guid splitId)
    {
        _coordinator = coordinator;
        SplitId = splitId;
        Children.Add(_first);
        Children.Add(_splitter);
        Children.Add(_second);
        _splitter.DragStarted += (_, _) => _dragging = true;
        _splitter.DragCompleted += OnDragCompleted;
    }

    public Guid SplitId { get; }

    public void Update(Guid tabId, SplitAxis axis, double ratio, UIElement first, UIElement second)
    {
        _tabId = tabId;
        if (_axis != axis) SetAxis(axis, ratio);
        // The model's ratio comes back after a drag; the grid already has it, so it is not written while dragging.
        else if (!_dragging && Math.Abs(CurrentRatio() - ratio) > 0.001) SetRatio(ratio);
        Host(_first, first);
        Host(_second, second);
    }

    private static void Host(Border host, UIElement element)
    {
        if (ReferenceEquals(host.Child, element)) return;
        WorkspaceTree.Detach(element);
        host.Child = element;
    }

    private void SetAxis(SplitAxis axis, double ratio)
    {
        _axis = axis;
        RowDefinitions.Clear();
        ColumnDefinitions.Clear();
        var horizontal = axis == SplitAxis.Horizontal;
        for (var i = 0; i < 3; i++)
        {
            if (horizontal) ColumnDefinitions.Add(new ColumnDefinition());
            else RowDefinitions.Add(new RowDefinition());
        }
        foreach (var (element, index) in new (UIElement, int)[] { (_first, 0), (_splitter, 1), (_second, 2) })
        {
            SetColumn(element, horizontal ? index : 0);
            SetRow(element, horizontal ? 0 : index);
        }
        _splitter.ResizeDirection = horizontal ? GridResizeDirection.Columns : GridResizeDirection.Rows;
        _splitter.ResizeBehavior = GridResizeBehavior.PreviousAndNext;
        _splitter.HorizontalAlignment = HorizontalAlignment.Stretch;
        _splitter.VerticalAlignment = VerticalAlignment.Stretch;
        _splitter.Cursor = horizontal ? System.Windows.Input.Cursors.SizeWE : System.Windows.Input.Cursors.SizeNS;
        if (horizontal) ColumnDefinitions[1].Width = new GridLength(SplitterThickness);
        else RowDefinitions[1].Height = new GridLength(SplitterThickness);
        SetRatio(ratio);
    }

    private void SetRatio(double ratio)
    {
        var first = new GridLength(ratio, GridUnitType.Star);
        var second = new GridLength(1 - ratio, GridUnitType.Star);
        if (_axis == SplitAxis.Horizontal)
        {
            ColumnDefinitions[0].Width = first;
            ColumnDefinitions[2].Width = second;
        }
        else
        {
            RowDefinitions[0].Height = first;
            RowDefinitions[2].Height = second;
        }
    }

    private double CurrentRatio()
    {
        var (first, second) = _axis == SplitAxis.Horizontal
            ? (ColumnDefinitions[0].Width, ColumnDefinitions[2].Width)
            : (RowDefinitions[0].Height, RowDefinitions[2].Height);
        return first.IsStar && second.IsStar && first.Value + second.Value > 0 ? first.Value / (first.Value + second.Value) : -1;
    }

    private void OnDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _dragging = false;
        var (first, second) = _axis == SplitAxis.Horizontal
            ? (_first.ActualWidth, _second.ActualWidth)
            : (_first.ActualHeight, _second.ActualHeight);
        if (first + second <= 0) return;
        var ratio = first / (first + second);
        SetRatio(ratio);
        _coordinator.UpdateSplitRatio(SplitId, ratio, _tabId);
    }
}

/// <summary>Moving the window's elements between the hosts that show them.</summary>
internal static class WorkspaceTree
{
    /// <summary>Takes <paramref name="element"/> out of the border or other decorator showing it.</summary>
    public static void Detach(UIElement element)
    {
        switch (VisualTreeHelper.GetParent(element) ?? LogicalTreeHelper.GetParent(element))
        {
            case Decorator decorator when ReferenceEquals(decorator.Child, element):
                decorator.Child = null;
                break;
            case Panel panel:
                panel.Children.Remove(element);
                break;
            case ContentControl content when ReferenceEquals(content.Content, element):
                content.Content = null;
                break;
        }
    }
}
