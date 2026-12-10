using System.Diagnostics;
using System.Text;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Terminal;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.SSH;

/// <summary>
/// Runs an upload's commands (macOS <c>RemoteFileUploader</c>). Cancelling the token stops the command that is
/// running, with the <c>ssh</c> that <c>scp</c> starts.
/// </summary>
public sealed class RemoteFileUploader(string sshPath, string scpPath)
{
    public string SshPath { get; } = sshPath;
    public string ScpPath { get; } = scpPath;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// The OpenSSH the terminals use (<see cref="ExecutablePath.Ssh"/>) and the <c>scp</c> next to it, so both use
    /// the same configuration and agent.
    /// </summary>
    /// <exception cref="RemoteUploadException">No <c>ssh</c>, or no <c>scp</c> beside it.</exception>
    public static RemoteFileUploader ForTerminals()
    {
        var ssh = ExecutablePath.Ssh();
        var scp = ssh is null ? null : Path.Combine(Path.GetDirectoryName(ssh) ?? "", OperatingSystem.IsWindows() ? "scp.exe" : "scp");
        if (ssh is null || scp is null || !File.Exists(scp)) throw new RemoteUploadException(RemoteUploadError.NoScp, L10n.Tr("upload.error.no_scp"));
        return new RemoteFileUploader(ssh, scp);
    }

    /// <summary>
    /// Prepares the remote directory and copies <paramref name="localPaths"/> (files or folders) into it, calling
    /// <paramref name="progress"/> with the number copied so far. Returns the remote paths in the order given.
    /// </summary>
    /// <exception cref="RemoteUploadException">A step failed; the message says which and why.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public async Task<IReadOnlyList<string>> UploadAsync(
        IReadOnlyList<string> localPaths,
        string remoteDirectory,
        RemoteFileUpload.Connection connection,
        Action<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var names = localPaths.Select(RemoteFileUpload.LocalName).ToList();
        var input = RemoteFileUpload.PreparationInput(remoteDirectory, names);
        var prepared = await RunAsync(SshPath, RemoteFileUpload.PreparationArguments(connection), input, cancellationToken).ConfigureAwait(false);
        if (prepared.ExitCode != 0)
        {
            throw new RemoteUploadException(RemoteUploadError.PreparationFailed, L10n.Tr("upload.error.prepare", prepared.ErrorSummary));
        }
        var preparation = RemoteFileUpload.ParsePreparationOutput(prepared.Output, names.Count);

        List<string> remotePaths = [];
        for (var i = 0; i < localPaths.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var copy = new RemoteFileUpload.FileCopy(localPaths[i], preparation.RemoteNames[i], Directory.Exists(localPaths[i]));
            var result = await RunAsync(ScpPath, RemoteFileUpload.CopyArguments(connection, copy, preparation.RemoteDirectory), null, cancellationToken)
                .ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw new RemoteUploadException(RemoteUploadError.CopyFailed, L10n.Tr("upload.error.copy", names[i], result.ErrorSummary));
            }
            remotePaths.Add(RemoteFileUpload.RemotePath(preparation.RemoteNames[i], preparation.RemoteDirectory));
            progress?.Invoke(remotePaths.Count);
        }
        return remotePaths;
    }

    internal sealed record CommandResult(int ExitCode, string Output, string ErrorOutput)
    {
        /// <summary>OpenSSH's last lines, which name the problem, without the post-quantum key exchange notice.</summary>
        public string ErrorSummary
        {
            get
            {
                var lines = SwiftText.SplitNewlines(ErrorOutput)
                    .Select(SwiftText.TrimWhitespaces)
                    .Where(line => line.Length > 0 && !line.StartsWith("**", StringComparison.Ordinal))
                    .ToList();
                var summary = string.Join("\n", lines.TakeLast(3));
                return summary.Length == 0 ? $"exit {ExitCode}" : summary;
            }
        }
    }

    /// <summary>
    /// Runs a program without a console window, with UTF-8 in and out (the system code page would garble names),
    /// both outputs read at once so neither pipe fills, and stdin closed after <paramref name="input"/>.
    /// </summary>
    internal static async Task<CommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, byte[]? input, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = info };
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new RemoteUploadException(RemoteUploadError.NoScp, e.Message);
        }
        using var registration = cancellationToken.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already gone.
            }
        });
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errorOutput = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            var stdin = process.StandardInput.BaseStream;
            if (input is not null) await stdin.WriteAsync(input, CancellationToken.None).ConfigureAwait(false);
            stdin.Close();
        }
        catch (IOException)
        {
            // The program ended without reading its input; its exit code says why.
        }
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        var result = new CommandResult(process.ExitCode, await output.ConfigureAwait(false), await errorOutput.ConfigureAwait(false));
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }
}
