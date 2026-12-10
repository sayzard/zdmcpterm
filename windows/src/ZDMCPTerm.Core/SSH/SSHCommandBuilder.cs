using System.Collections;
using System.Globalization;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Terminal;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.SSH;

/// <summary>
/// The program a terminal runs: <paramref name="Executable"/> is an absolute path to an existing file (see
/// <see cref="ExecutablePath.Resolve"/>), and <paramref name="Environment"/> is the whole environment (names ignore
/// case on Windows).
/// </summary>
public sealed record ProcessLaunchSpec(
    string Executable,
    ValueList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    string? WorkingDirectory);

/// <summary>Builds and checks the programs terminals run: the local shell, or <c>ssh</c>.</summary>
public static partial class SSHCommandBuilder
{
    /// <summary>
    /// Port of the macOS <c>buildLaunchSpec</c>. The environment gets <c>TERM=xterm-256color</c>,
    /// <c>COLORTERM=truecolor</c>, <c>TERM_PROGRAM=zdmcpterm</c> and, when unset, <c>LANG=en_US.UTF-8</c>.
    /// <list type="bullet">
    /// <item>Local: the profile's shell, else <see cref="DefaultShell"/>, in the working directory or the home
    /// folder. The shell is one program path, never a command line. On Windows it gets no arguments (macOS
    /// starts a login shell with <c>-l</c>).</item>
    /// <item>SSH: OpenSSH (<see cref="ExecutablePath.Ssh"/>) with the same options as on macOS, then <c>--</c> and
    /// the destination, so a host can never be read as an option.</item>
    /// </list>
    /// </summary>
    /// <exception cref="FileNotFoundException">The shell or <c>ssh</c> is not an existing file found as
    /// <see cref="ExecutablePath.Resolve"/> finds one.</exception>
    public static ProcessLaunchSpec BuildLaunchSpec(TerminalProfile profile, IReadOnlyDictionary<string, string>? baseEnvironment = null)
    {
        var env = new Dictionary<string, string>(ExecutablePath.PathComparer);
        foreach (var (name, value) in baseEnvironment ?? CurrentEnvironment()) env[name] = value;
        env["TERM"] = "xterm-256color";
        env["COLORTERM"] = "truecolor";
        env["TERM_PROGRAM"] = "zdmcpterm";
        env.TryAdd("LANG", "en_US.UTF-8");

        if (profile.Kind == TerminalKind.Local)
        {
            var shell = NonEmpty(profile.LocalShell)
                ?? (OperatingSystem.IsWindows() ? DefaultShell.Path() : NonEmpty(env.GetValueOrDefault("SHELL")) ?? "/bin/zsh");
            var executable = ExecutablePath.Resolve(shell)
                ?? throw new FileNotFoundException($"The shell '{shell}' is not an existing program.", shell);
            return new ProcessLaunchSpec(
                executable,
                OperatingSystem.IsWindows() ? [] : ["-l"],
                env,
                ExpandTilde(NonEmpty(profile.WorkingDirectory) ?? HomeDirectory));
        }

        var ssh = profile.Ssh ?? new SSHConfig { Host = profile.UniqueName, UseSSHConfigAlias = true };
        List<string> args = ["-o", "ConnectTimeout=10", "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3"];
        if (ssh.UseSSHConfigAlias)
        {
            args.AddRange(ssh.ExtraArgs);
            args.Add("--");
            args.Add(SanitizeDestinationToken(ssh.Host));
        }
        else
        {
            if (ssh.Port > 0 && ssh.Port != 22) args.AddRange(["-p", ssh.Port.ToString(CultureInfo.InvariantCulture)]);
            if (NonEmpty(ssh.IdentityFile) is { } identity && !identity.StartsWith('-')) args.AddRange(["-i", ExpandTilde(identity)]);
            if (NonEmpty(ssh.ProxyJump) is { } jump && !jump.StartsWith('-')) args.AddRange(["-J", jump]);
            args.AddRange(ssh.ExtraArgs);
            args.Add("--");
            var safeHost = SanitizeDestinationToken(ssh.Host);
            args.Add(NonEmpty(ssh.Username) is { } user && !user.StartsWith('-') ? $"{user}@{safeHost}" : safeHost);
        }
        var sshPath = ExecutablePath.Ssh() ?? throw new FileNotFoundException("No OpenSSH client (ssh) was found.", "ssh");
        return new ProcessLaunchSpec(
            sshPath,
            [.. args],
            env,
            NonEmpty(profile.WorkingDirectory) is { } directory ? ExpandTilde(directory) : HomeDirectory);
    }

    /// <summary><c>~</c> and a leading <c>~/</c> (on Windows also <c>~\</c>) mean the home folder.</summary>
    public static string ExpandTilde(string path)
    {
        if (path == "~") return HomeDirectory;
        if (path.StartsWith("~/", StringComparison.Ordinal)
            || (OperatingSystem.IsWindows() && path.StartsWith(@"~\", StringComparison.Ordinal)))
        {
            return HomeDirectory + path[1..];
        }
        return path;
    }

    /// <summary>
    /// Whether a terminal may start <paramref name="shellPath"/> without asking, as a standard shell: no shell (the
    /// default) is standard; otherwise the file it resolves to (<see cref="ExecutablePath.Resolve"/>, the file a
    /// launch would run) must be one of <see cref="StandardShells"/>, compared as full paths ignoring case on
    /// Windows. Anything else asks: another spelling of a standard shell (an 8.3 name, a link) only costs a prompt.
    /// </summary>
    public static bool IsStandardTrustedShell(string? shellPath)
    {
        if (NonEmpty(shellPath) is not { } trimmed) return true;
        return ExecutablePath.Resolve(trimmed) is { } resolved
            && StandardShells().Contains(resolved, ExecutablePath.PathComparer);
    }

    /// <summary>
    /// Windows: cmd, Windows PowerShell (64- and 32-bit), WSL, PowerShell 7 and Git Bash in their install folders,
    /// all writable only by administrators. Elsewhere (tests on macOS): the macOS list with <c>/etc/shells</c>.
    /// </summary>
    public static IReadOnlyList<string> StandardShells()
    {
        if (OperatingSystem.IsWindows())
        {
            var system = Environment.SystemDirectory;
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return
            [
                Path.Combine(system, "cmd.exe"),
                Path.Combine(system, @"WindowsPowerShell\v1.0\powershell.exe"),
                Path.Combine(system, "wsl.exe"),
                Path.Combine(system, "bash.exe"),
                Path.Combine(windows, @"SysWOW64\cmd.exe"),
                Path.Combine(windows, @"SysWOW64\WindowsPowerShell\v1.0\powershell.exe"),
                Path.Combine(programFiles, @"PowerShell\7\pwsh.exe"),
                Path.Combine(programFiles, @"PowerShell\7-preview\pwsh.exe"),
                Path.Combine(programFiles, @"Git\bin\bash.exe"),
                Path.Combine(programFiles, @"Git\usr\bin\bash.exe"),
            ];
        }
        List<string> allowed =
        [
            "/bin/sh", "/bin/zsh", "/bin/bash", "/bin/dash", "/bin/ksh", "/bin/csh", "/bin/tcsh",
            "/usr/bin/sh", "/usr/bin/zsh", "/usr/bin/bash",
            "/opt/homebrew/bin/bash", "/opt/homebrew/bin/zsh", "/opt/homebrew/bin/fish", "/opt/homebrew/bin/nu",
            "/usr/local/bin/bash", "/usr/local/bin/zsh", "/usr/local/bin/fish", "/usr/local/bin/nu",
        ];
        try
        {
            foreach (var line in SwiftText.SplitNewlines(File.ReadAllText("/etc/shells")))
            {
                var entry = SwiftText.Trim(line);
                if (entry.Length > 0 && !entry.StartsWith('#')) allowed.Add(entry);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return allowed;
    }

    private static string HomeDirectory => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static Dictionary<string, string> CurrentEnvironment()
    {
        var current = new Dictionary<string, string>(ExecutablePath.PathComparer);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string name && entry.Value is string value) current[name] = value;
        }
        return current;
    }

    /// <summary>Strips leading <c>-</c> so a destination can never be read as an OpenSSH option.</summary>
    internal static string SanitizeDestinationToken(string raw) => SwiftText.Trim(raw).TrimStart('-');

    /// <summary>
    /// Why <paramref name="ssh"/> is unsafe or unusable (prefixed <c>INVALID_SSH_CONFIG:</c>, the text MCP clients see),
    /// or null when it is fine.
    /// </summary>
    public static string? ValidateSSHConfig(SSHConfig ssh)
    {
        var host = SwiftText.Trim(ssh.Host);
        if (host.Length == 0) return "INVALID_SSH_CONFIG: 'ssh_host' cannot be empty.";
        if (host.StartsWith('-')) return "INVALID_SSH_CONFIG: 'ssh_host' must not start with '-'.";
        if (SwiftText.ContainsWhitespaceOrControl(host))
        {
            return "INVALID_SSH_CONFIG: 'ssh_host' must not contain spaces or control characters.";
        }
        if (ssh.Port is < 1 or > 65535) return "INVALID_SSH_CONFIG: 'ssh_port' must be between 1 and 65535.";
        if (NonEmpty(ssh.Username) is { } user && (user.StartsWith('-') || SwiftText.ContainsWhitespaceOrControl(user)))
        {
            return "INVALID_SSH_CONFIG: 'ssh_user' must not start with '-' or contain spaces/control characters.";
        }
        if (NonEmpty(ssh.ProxyJump) is { } jump && (jump.StartsWith('-') || SwiftText.ContainsControl(jump)))
        {
            return "INVALID_SSH_CONFIG: 'ssh_proxy_jump' must not start with '-' or contain control characters.";
        }
        if (NonEmpty(ssh.IdentityFile) is { } identity && (identity.StartsWith('-') || SwiftText.ContainsControl(identity)))
        {
            return "INVALID_SSH_CONFIG: 'ssh_identity_file' must not start with '-' or contain control characters.";
        }
        foreach (var arg in ssh.ExtraArgs)
        {
            if (SwiftText.ContainsControl(arg)) return "INVALID_SSH_CONFIG: 'extraArgs' must not contain control characters.";
            var lowered = SwiftText.Lower(arg).Replace(" ", "", StringComparison.Ordinal);
            if (lowered.Contains("proxycommand=", StringComparison.Ordinal)
                || lowered.Contains("localcommand=", StringComparison.Ordinal)
                || lowered.Contains("permitlocalcommand=", StringComparison.Ordinal))
            {
                return $"INVALID_SSH_CONFIG: Disallowed command-execution SSH option in 'extraArgs': {arg}";
            }
        }
        return null;
    }

    /// <summary>The value trimmed, or null when nothing is left.</summary>
    internal static string? NonEmpty(string? value) =>
        value is null || SwiftText.Trim(value) is not { Length: > 0 } trimmed ? null : trimmed;
}
