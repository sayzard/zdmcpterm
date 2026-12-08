using System.IO;
using System.Windows;

namespace ZDMCPTerm.Tools.ImeProbe;

/// <summary>
/// <c>ImeProbe [--mode wpf|imm32] [--drive] [--log path]</c>
/// <list type="bullet">
/// <item><c>--mode</c>: how the IME reaches the element (see <see cref="ImeMode"/>); default wpf.</item>
/// <item><c>--drive</c>: type the scenarios with SendInput, then exit. Without it, type by hand and close the window.</item>
/// <item><c>--log</c>: default %LOCALAPPDATA%\zdmcpterm-probe\ime-&lt;mode&gt;.log</item>
/// </list>
/// </summary>
internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var mode = ImeMode.Wpf;
        var drive = false;
        string? logPath = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--mode" when i + 1 < args.Length:
                    mode = Enum.Parse<ImeMode>(args[++i], ignoreCase: true);
                    break;
                case "--drive":
                    drive = true;
                    break;
                case "--log" when i + 1 < args.Length:
                    logPath = args[++i];
                    break;
                default:
                    return 2;
            }
        }
        logPath ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "zdmcpterm-probe", $"ime-{mode.ToString().ToLowerInvariant()}.log");

        using var log = new ProbeLog(logPath);
        log.Write("app", $"ImeProbe mode={mode} drive={drive} os={Environment.OSVersion.Version} arch={System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");

        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        var surface = new ProbeSurface(log, mode);
        var content = new System.Windows.Controls.Grid();
        content.Children.Add(surface);
        System.Windows.Controls.TextBox? box = null;
        if (mode is ImeMode.TextBox or ImeMode.TextBoxClear)
        {
            box = new System.Windows.Controls.TextBox
            {
                Width = 240,
                Height = 28,
                FontSize = 16,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(12),
            };
            _ = new TextBoxSink(log, box, clearCommitted: mode == ImeMode.TextBoxClear);
            content.Children.Add(box);
        }
        var window = new Window
        {
            Title = $"zdmcpterm IME probe ({mode})",
            Width = 1000,
            Height = 700,
            Content = content,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
        };
        window.ContentRendered += (_, _) =>
        {
            window.Activate();
            if (box is not null) System.Windows.Input.Keyboard.Focus(box);
            if (!drive) return;
            var driver = new InputDriver(log, surface, window.Dispatcher);
            var thread = new Thread(() =>
            {
                driver.Run();
                window.Dispatcher.BeginInvoke(window.Close);
            }) { IsBackground = true, Name = "input driver" };
            thread.Start();
        };
        app.Run(window);
        log.Write("app", "exit");
        return 0;
    }
}
