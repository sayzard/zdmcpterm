using System.IO;

namespace ZDMCPTerm.App;

/// <summary>
/// Command-line options of the GUI spike.
/// </summary>
/// <remarks>
/// <c>--command "&lt;command line&gt;"</c> the program to run (default: PowerShell 7 if installed, else Windows PowerShell);
/// <c>--font &lt;family&gt;</c>, <c>--font-size &lt;dip&gt;</c>; <c>--size &lt;width&gt;x&lt;height&gt;</c> the window in DIPs;
/// <c>--log &lt;path&gt;</c> render timings; <c>--trace</c> also keyboard and IME events;
/// <c>--exit-on-end</c> close when the program exits (benchmarks);
/// <c>--headless &lt;cols&gt;x&lt;rows&gt;</c> run the program in the terminal engine with no window and log how long it took;
/// <c>--text-rendering auto|aliased|grayscale|cleartype</c>, <c>--text-hinting auto|fixed|animated</c> WPF text options, for
/// comparing render-thread cost.
/// </remarks>
internal sealed record AppOptions
{
    public string CommandLine { get; init; } = DefaultShell();
    public string? FontFamily { get; init; }
    public double FontSize { get; init; } = 14;
    public double Width { get; init; } = 960;
    public double Height { get; init; } = 600;
    public string LogPath { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "zdmcpterm-spike", "render.log");
    public bool ExitOnEnd { get; init; }

    /// <summary>Log keyboard and IME events (<c>--trace</c>), for checking real typing.</summary>
    public bool Trace { get; init; }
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
                "--command" => options with { CommandLine = Next() },
                "--font" => options with { FontFamily = Next() },
                "--font-size" => options with { FontSize = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture) },
                "--size" => ParseSize(options, Next()),
                "--log" => options with { LogPath = Next() },
                "--exit-on-end" => options with { ExitOnEnd = true },
                "--trace" => options with { Trace = true },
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

    private static string DefaultShell()
    {
        var pwsh = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir.Trim(), "pwsh.exe"))
            .FirstOrDefault(File.Exists);
        var program = pwsh ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
            @"WindowsPowerShell\v1.0\powershell.exe");
        return $"\"{program}\" -NoLogo";
    }
}
