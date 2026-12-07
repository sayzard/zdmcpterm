namespace ZDMCPTerm.Core.State;

/// <summary>Which half of a terminal row a dragged terminal is over (macOS <c>TerminalRowDropEdge</c>).</summary>
public enum RowDropEdge
{
    /// <summary>Insert before the row.</summary>
    Top,

    /// <summary>Insert after the row, so the end of a group can be reached too.</summary>
    Bottom,
}

public static class SidebarDrop
{
    /// <summary>
    /// The top half of the row inserts before it, the bottom half after it; a row not laid out yet (no height) takes
    /// the top, as on macOS.
    /// </summary>
    public static RowDropEdge Edge(double y, double rowHeight) =>
        rowHeight > 0 && y >= rowHeight / 2 ? RowDropEdge.Bottom : RowDropEdge.Top;
}
