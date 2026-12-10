using System.Globalization;
using System.Text;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Terminal;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.SSH;

/// <summary>
/// Port of the macOS <c>RemoteFileUpload</c>: copies files from this computer to the host of an SSH session, so a
/// program running there (such as Claude Code) can open them by path.
/// </summary>
/// <remarks>
/// <para>An upload runs in two steps:</para>
/// <list type="number">
/// <item>A preparation command creates the target directory, prints its absolute path, and picks a free name for
/// each file there, so an upload never overwrites a remote file (<c>notes.txt</c> becomes <c>notes-1.txt</c>).</item>
/// <item><c>scp</c> copies each file to its picked name, one file per run so the dialog can count them.</item>
/// </list>
/// <para>Unlike macOS, the steps never reuse the terminal's login: Windows' OpenSSH has no <c>ControlMaster</c>
/// (it fails with "getsockname failed: Not a socket"). Both steps log in on their own in batch mode, so key and
/// agent logins work, and a host that asks for a password fails with OpenSSH's message instead of waiting
/// (docs/WINDOWS_PORT.ko.md, 55).</para>
/// </remarks>
public static class RemoteFileUpload
{
    public const string DefaultRemoteDirectory = "~/zdmcpterm-uploads";

    /// <summary>Printed by the preparation command before its results, so text a remote login prints first is skipped.</summary>
    internal const string ResultMarker = "ZDMCPTERM-UPLOAD-1";

    /// <summary>
    /// The preparation script, run by <c>sh</c> on the remote host (the same text as on macOS). It reads the
    /// directory and then one file name per line from stdin, and prints the marker, the directory's absolute path
    /// and one free name per file. Names picked for earlier files count as taken. The script is one line without
    /// single quotes, <c>!</c> or backslashes, so it reaches <c>sh</c> unchanged through any remote login shell.
    /// </summary>
    internal static readonly string PreparationScript = string.Join("; ",
        "IFS= read -r d || exit 3",
        "case $d in \"~\") d=$HOME ;; \"~/\"*) d=$HOME/${d#??} ;; esac",
        "mkdir -p -- \"$d\" || exit 4",
        "cd -- \"$d\" || exit 4",
        "echo ZDMCPTERM-UPLOAD-1",
        "pwd",
        "u=/",
        "while IFS= read -r n; do b=$n; e=; case $n in ?*.*) b=${n%.*}; e=.${n##*.} ;; esac; c=$n; i=1; while [ -e \"$c\" ] || [ -h \"$c\" ] || case $u in *\"/$c/\"*) true ;; *) false ;; esac; do c=$b-$i$e; i=$((i+1)); done; u=$u$c/; printf %s \"$c\"; echo; done");

    /// <summary>How the session reaches its host: the destination and the options <c>ssh</c> and <c>scp</c> both need.</summary>
    /// <param name="Destination"><c>host</c>, <c>user@host</c> or an <c>~/.ssh/config</c> alias.</param>
    /// <param name="Options">Options valid for both <c>ssh</c> and <c>scp</c>, such as <c>-o</c>, <c>-F</c>, <c>-i</c> and <c>-J</c>.</param>
    /// <param name="Port">The port as <c>scp</c> takes it (<c>-P</c>); <c>ssh</c> takes <c>-p</c>.</param>
    public sealed record Connection(string Destination, IReadOnlyList<string> Options, int? Port)
    {
        /// <summary>The connection of an SSH <paramref name="profile"/>'s session.</summary>
        public static Connection ForProfile(TerminalProfile profile)
        {
            var ssh = profile.Ssh ?? new SSHConfig { Host = profile.UniqueName, UseSSHConfigAlias = true };
            var translated = SharedOptions(ssh.ExtraArgs);
            List<string> options = [];
            var port = translated.Port;
            var user = translated.User;
            var host = SSHCommandBuilder.SanitizeDestinationToken(ssh.Host);
            if (!ssh.UseSSHConfigAlias)
            {
                if (ssh.Port > 0 && ssh.Port != 22) port ??= ssh.Port;
                if (SSHCommandBuilder.NonEmpty(ssh.IdentityFile) is { } identity && !identity.StartsWith('-'))
                {
                    options.AddRange(["-i", SSHCommandBuilder.ExpandTilde(identity)]);
                }
                if (SSHCommandBuilder.NonEmpty(ssh.ProxyJump) is { } jump && !jump.StartsWith('-')) options.AddRange(["-J", jump]);
                if (SSHCommandBuilder.NonEmpty(ssh.Username) is { } profileUser && !profileUser.StartsWith('-')) user = profileUser;
            }
            options.AddRange(translated.Options);
            return new Connection(user is null ? host : $"{user}@{host}", options, port);
        }

        /// <summary>Arguments both steps share: the connection options and batch mode.</summary>
        internal List<string> CommonOptions() => [.. Options, "-o", "BatchMode=yes", "-o", "ConnectTimeout=10"];

        public bool Equals(Connection? other) =>
            other is not null && Destination == other.Destination && Port == other.Port && Options.SequenceEqual(other.Options);

        public override int GetHashCode() => HashCode.Combine(Destination, Port, Options.Count);
    }

    /// <summary>One file to copy: where it is here, and the name it gets on the remote host.</summary>
    public sealed record FileCopy(string LocalPath, string RemoteName, bool IsDirectory);

    /// <summary>The result of the preparation command.</summary>
    public sealed record Preparation(string RemoteDirectory, IReadOnlyList<string> RemoteNames)
    {
        public bool Equals(Preparation? other) =>
            other is not null && RemoteDirectory == other.RemoteDirectory && RemoteNames.SequenceEqual(other.RemoteNames);

        public override int GetHashCode() => HashCode.Combine(RemoteDirectory, RemoteNames.Count);
    }

    // ---- Commands ----

    /// <summary><c>ssh</c> arguments that run the preparation script; its input comes from <see cref="PreparationInput"/>.</summary>
    public static List<string> PreparationArguments(Connection connection)
    {
        var args = connection.CommonOptions();
        if (connection.Port is { } port) args.AddRange(["-p", port.ToString(CultureInfo.InvariantCulture)]);
        args.AddRange(["-T", "--", connection.Destination, "sh", "-c", $"'{PreparationScript}'"]);
        return args;
    }

    /// <summary>The preparation script's input as UTF-8 with LF line ends: the directory, then one name per file.</summary>
    /// <exception cref="RemoteUploadException">The directory is empty or has control characters, or a name is not a plain file name.</exception>
    public static byte[] PreparationInput(string remoteDirectory, IReadOnlyList<string> fileNames)
    {
        var directory = SwiftText.TrimWhitespaces(remoteDirectory);
        if (directory.Length == 0 || SwiftText.ContainsControl(directory))
        {
            throw new RemoteUploadException(RemoteUploadError.InvalidRemoteDirectory, L10n.Tr("upload.error.invalid_directory"));
        }
        foreach (var name in fileNames)
        {
            if (!IsValidFileName(name))
            {
                throw new RemoteUploadException(RemoteUploadError.InvalidFileName, L10n.Tr("upload.error.invalid_name", name));
            }
        }
        var text = new StringBuilder();
        foreach (var line in fileNames.Prepend(directory)) text.Append(line).Append('\n');
        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text.ToString());
    }

    /// <summary>
    /// Reads the preparation output: the directory and one free name per requested name. Anything printed before
    /// the marker is ignored, and the results must be a usable absolute path and plain file names, since they are
    /// pasted into the terminal. A CR before a line end (a login that adds one) is dropped.
    /// </summary>
    public static Preparation ParsePreparationOutput(string output, int expectedCount)
    {
        var lines = output.Split('\n').Select(line => line.EndsWith('\r') ? line[..^1] : line).ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        var markerIndex = lines.LastIndexOf(ResultMarker);
        if (markerIndex < 0) throw UnexpectedOutput();
        var results = lines.GetRange(markerIndex + 1, lines.Count - markerIndex - 1);
        if (results.Count != expectedCount + 1 || !IsUsableDirectory(results[0])) throw UnexpectedOutput();
        var names = results.GetRange(1, expectedCount);
        if (!names.All(IsValidFileName)) throw UnexpectedOutput();
        return new Preparation(results[0], names);
    }

    private static RemoteUploadException UnexpectedOutput() =>
        new(RemoteUploadError.UnexpectedPreparationOutput, L10n.Tr("upload.error.unexpected_output"));

    /// <summary>
    /// <c>scp</c> arguments that copy one file. Current <c>scp</c> speaks SFTP, so the remote path is taken
    /// literally and is not shell-escaped.
    /// </summary>
    public static List<string> CopyArguments(Connection connection, FileCopy copy, string remoteDirectory)
    {
        List<string> args = ["-p"];
        if (copy.IsDirectory) args.Add("-r");
        args.AddRange(connection.CommonOptions());
        if (connection.Port is { } port) args.AddRange(["-P", port.ToString(CultureInfo.InvariantCulture)]);
        args.AddRange(["--", copy.LocalPath, $"{connection.Destination}:{RemotePath(copy.RemoteName, remoteDirectory)}"]);
        return args;
    }

    public static string RemotePath(string name, string directory) =>
        directory.EndsWith('/') ? directory + name : directory + "/" + name;

    /// <summary>The remote paths as typed at a POSIX shell prompt, space-separated, the way a dropped local file pastes on macOS.</summary>
    public static string PasteText(IEnumerable<string> remotePaths) =>
        string.Join(" ", remotePaths.Select(PastedImageStaging.ShellEscaped));

    /// <summary>The name a local file or folder gets: its last path part, without a trailing separator.</summary>
    public static string LocalName(string localPath) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(localPath));

    internal static bool IsValidFileName(string name) =>
        name.Length > 0 && name != "." && name != ".." && !name.Contains('/') && !SwiftText.ContainsControl(name);

    // ---- The remote shell's directory ----

    /// <summary>
    /// The directory an OSC 7 report names (macOS <c>OSC7WorkingDirectoryParser.path(fromReport:)</c>):
    /// <c>file://host/path</c> (percent-decoded), <c>kitty-shell-cwd://host/path</c> or a bare <c>/path</c>; null for
    /// anything else or a path that is not a usable directory.
    /// </summary>
    public static string? DirectoryFromReport(string? report)
    {
        if (string.IsNullOrEmpty(report)) return null;
        string? path = null;
        if (report.StartsWith('/'))
        {
            path = report;
        }
        else if (report.StartsWith("kitty-shell-cwd://", StringComparison.OrdinalIgnoreCase))
        {
            var rest = report["kitty-shell-cwd://".Length..];
            path = rest.IndexOf('/') is var slash and >= 0 ? rest[slash..] : null;
        }
        else if (report.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            var rest = report["file://".Length..];
            path = rest.IndexOf('/') is var slash and >= 0 ? PercentDecoded(rest[slash..]) : null;
        }
        return path is not null && IsUsableDirectory(path) ? path : null;
    }

    /// <summary>Whether <paramref name="path"/> is absolute and free of control characters, so it can be shown and pasted as is.</summary>
    public static bool IsUsableDirectory(string path) => path.StartsWith('/') && !SwiftText.ContainsControl(path);

    /// <summary>Percent escapes decoded as UTF-8; null when an escape is malformed or the bytes are not UTF-8 (as Foundation).</summary>
    private static string? PercentDecoded(string text)
    {
        // '%' and hex digits are ASCII, so escapes can be decoded in the UTF-8 bytes.
        var source = Encoding.UTF8.GetBytes(text);
        var bytes = new List<byte>(source.Length);
        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] != (byte)'%')
            {
                bytes.Add(source[i]);
                continue;
            }
            if (i + 2 >= source.Length
                || !byte.TryParse(Encoding.ASCII.GetString(source, i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
            {
                return null;
            }
            bytes.Add(value);
            i += 2;
        }
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString([.. bytes]);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    // ---- ssh to scp options ----

    /// <summary>
    /// The options from a profile's <c>ssh</c> arguments that <c>scp</c> understands too. <c>-p</c> (port) and
    /// <c>-l</c> (login) change meaning in <c>scp</c>, so they come back as <c>Port</c> and <c>User</c>; options only
    /// an interactive login uses, such as <c>-t</c>, <c>-A</c> or <c>-L</c>, are dropped.
    /// </summary>
    public static (List<string> Options, int? Port, string? User) SharedOptions(IReadOnlyList<string> arguments)
    {
        const string TakesValue = "BbcDEeFIiJLlmOoPpQRSWw";
        const string KeptWithValue = "cFiJo";
        const string KeptFlags = "46Cqv";
        List<string> options = [];
        int? port = null;
        string? user = null;
        var index = 0;
        while (index < arguments.Count)
        {
            var token = arguments[index];
            index++;
            if (!token.StartsWith('-') || token.Length <= 1 || token == "--") continue;
            var flags = token[1..];
            var plainFlags = new StringBuilder();
            while (flags.Length > 0)
            {
                var flag = flags[0];
                flags = flags[1..];
                if (!TakesValue.Contains(flag))
                {
                    if (KeptFlags.Contains(flag)) plainFlags.Append(flag);
                    continue;
                }
                var value = flags;
                if (value.Length == 0 && index < arguments.Count)
                {
                    value = arguments[index];
                    index++;
                }
                if (KeptWithValue.Contains(flag)) options.AddRange([$"-{flag}", value]);
                else if (flag == 'p') port = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
                else if (flag == 'l') user = value;
                break;
            }
            if (plainFlags.Length > 0) options.Add("-" + plainFlags);
        }
        return (options, port, user);
    }
}

public enum RemoteUploadError
{
    InvalidRemoteDirectory,
    InvalidFileName,
    PreparationFailed,
    UnexpectedPreparationOutput,
    CopyFailed,
    /// <summary>No <c>scp</c> next to the <c>ssh</c> the terminals use.</summary>
    NoScp,
}

/// <summary>Why an upload stopped; <see cref="Exception.Message"/> is the localized text the dialog shows.</summary>
public sealed class RemoteUploadException(RemoteUploadError error, string message) : Exception(message)
{
    public RemoteUploadError Error { get; } = error;
}
