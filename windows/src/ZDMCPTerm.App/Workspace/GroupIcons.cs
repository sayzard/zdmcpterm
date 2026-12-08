namespace ZDMCPTerm.App.Workspace;

/// <summary>
/// A group's icon: the workspace stores an SF Symbols name (macOS <c>TerminalGroup.presetIcons</c>), shown here in
/// Segoe Fluent Icons (Segoe MDL2 Assets on Windows 10). A name without a glyph here, from a workspace made on
/// macOS with another symbol, shows the folder; it stays as it is in the workspace.
/// </summary>
internal static class GroupIcons
{
    public const string Fallback = ""; // Folder

    private static readonly Dictionary<string, string> Glyphs = new(StringComparer.Ordinal)
    {
        ["laptopcomputer"] = "", // DeviceLaptopNoPic
        ["server.rack"] = "", // HardDrive: neither font has a server
        ["network"] = "", // Network
        ["terminal.fill"] = "", // CommandPrompt
        ["cloud.fill"] = "", // Cloud
        ["cpu.fill"] = "", // CPU (Segoe Fluent Icons only)
        ["externaldrive.connected.to.line.below"] = "", // USB
        ["lock.shield.fill"] = "", // Shield
        ["wrench.and.screwdriver.fill"] = "", // Repair
        ["folder.fill"] = Fallback,
    };

    public static string Glyph(string iconName) => Glyphs.GetValueOrDefault(iconName, Fallback);
}

/// <summary>The sidebar's own glyphs, in the same icon fonts.</summary>
internal static class SidebarGlyphs
{
    public const string Search = "";
    public const string Clear = ""; // Cancel
    public const string ChevronDown = "";
    public const string ChevronRight = "";
    public const string Up = "";
    public const string Down = "";
    public const string Add = "";
    public const string Check = "";
    public const string Lock = "";
    public const string Clock = ""; // Segoe Fluent Icons only
    public const string Important = "";
    public const string Toggle = ""; // GlobalNavButton
    public const string Broadcast = ""; // NetworkTower
    public const string Appearance = "\uE790"; // Color
    public const string Warning = "";
    public const string CheckCircle = ""; // CompletedSolid
    public const string Ring = ""; // CircleRing
}
