using System.IO;

namespace ZDMCPTerm.App;

/// <summary>
/// Command-line options of the window.
/// </summary>
/// <remarks>
/// <c>--store &lt;path&gt;</c> the workspace file (default: <c>%LOCALAPPDATA%\zdmcpterm\workspace.json</c>), so a test run
/// starts from a new workspace; <c>--shell &lt;program&gt;</c> and <c>--startup "&lt;command&gt;"</c> make the first
/// terminal a new local terminal named <c>spike</c> in the workspace with this shell (one program path; default: the
/// default shell) and startup command, instead of the workspace's first terminal;
/// <c>--font &lt;family&gt;</c>, <c>--font-size &lt;dip&gt;</c>; <c>--size &lt;width&gt;x&lt;height&gt;</c> the window in DIPs;
/// <c>--log &lt;path&gt;</c> render timings; <c>--trace</c> also keyboard and IME events; <c>--trace-ui</c> also the tabs,
/// panes, focus and grid sizes after each change, and sessions' titles;
/// <c>--exit-on-end</c> close when the first terminal's program exits (benchmarks);
/// <c>--mcp-port &lt;port&gt;</c> the MCP server listens there instead of on the saved port, which stays as it is (a test
/// run beside the app); with <c>--trace-ui</c> the log also has the server's state and the approval cards;
/// <c>--headless &lt;cols&gt;x&lt;rows&gt;</c> run <c>--command "&lt;command line&gt;"</c> (default: the default shell) in the
/// terminal engine with no window and log how long it took;
/// <c>--text-rendering auto|aliased|grayscale|cleartype</c>, <c>--text-hinting auto|fixed|animated</c> WPF text options, for
/// comparing render-thread cost.
/// </remarks>
internal sealed record AppOptions
{
    /// <summary>The workspace file; <c>null</c> for the app's own.</summary>
    public string? StorePath { get; init; }
    /// <summary>The first terminal's shell; <c>null</c> for the default one.</summary>
    public string? Shell { get; init; }
    public string? StartupCommand { get; init; }
    /// <summary>What <c>--headless</c> runs.</summary>
    public string CommandLine { get; init; } = DefaultShell();
    /// <summary><c>--font</c>; null uses the workspace's look.</summary>
    public string? FontFamily { get; init; }
    /// <summary><c>--font-size</c>; null uses the workspace's look (13 in a new workspace, as on macOS).</summary>
    public double? FontSize { get; init; }
    public double Width { get; init; } = 960;
    public double Height { get; init; } = 620;
    public string LogPath { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "zdmcpterm-spike", "render.log");
    public bool ExitOnEnd { get; init; }
    /// <summary>The MCP port for this run; <c>null</c> for the saved one.</summary>
    public ushort? McpPort { get; init; }

    /// <summary>Log keyboard and IME events (<c>--trace</c>), for checking real typing.</summary>
    public bool Trace { get; init; }
    /// <summary>Log the window's tabs, panes and focus (<c>--trace-ui</c>), for checking them without looking.</summary>
    public bool TraceUI { get; init; }
    public (ushort Cols, ushort Rows)? Headless { get; init; }
    /// <summary>
    /// Grayscale by default, as in Windows Terminal: WPF rasterizes every changed GlyphRun again on its render
    /// thread, and ClearType took twice as long for a full screen (docs/WINDOWS_PORT.ko.md section 7).
    /// </summary>
    public System.Windows.Media.TextRenderingMode TextRendering { get; init; } = System.Windows.Media.TextRenderingMode.Grayscale;
    public System.Windows.Media.TextHintingMode TextHinting { get; init; }

    public static AppOptions Parse(string[] args)
    {
        var options = new AppOptions();
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            options = args[i] switch
            {
                "--store" => options with { StorePath = Next() },
                "--shell" => options with { Shell = Next() },
                "--startup" => options with { StartupCommand = Next() },
                "--command" => options with { CommandLine = Next() },
                "--font" => options with { FontFamily = Next() },
                "--font-size" => options with { FontSize = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture) },
                "--size" => ParseSize(options, Next()),
                "--log" => options with { LogPath = Next() },
                "--exit-on-end" => options with { ExitOnEnd = true },
                "--mcp-port" => options with { McpPort = ushort.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture) },
                "--trace" => options with { Trace = true },
                "--trace-ui" => options with { TraceUI = true },
                "--headless" => options with { Headless = ParseGrid(Next()) },
                "--text-rendering" => options with { TextRendering = Enum.Parse<System.Windows.Media.TextRenderingMode>(Next(), ignoreCase: true) },
                "--text-hinting" => options with { TextHinting = Enum.Parse<System.Windows.Media.TextHintingMode>(Next(), ignoreCase: true) },
                var other => throw new ArgumentException($"unknown option {other}"),
            };
        }
        return options;
    }

    private static AppOptions ParseSize(AppOptions options, string value)
    {
        var parts = value.Split('x');
        return options with { Width = double.Parse(parts[0]), Height = double.Parse(parts[1]) };
    }

    private static (ushort, ushort) ParseGrid(string value)
    {
        var parts = value.Split('x');
        return (ushort.Parse(parts[0]), ushort.Parse(parts[1]));
    }

    private static string DefaultShell() => $"\"{ZDMCPTerm.Core.Terminal.DefaultShell.Path()}\" -NoLogo";
}
