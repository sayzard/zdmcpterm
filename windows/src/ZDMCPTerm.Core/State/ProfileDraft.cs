using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Storage;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.State;

/// <summary>
/// The fields of the terminal editor (macOS <c>ProfileEditorSheet</c>), as typed, and what saving them does to the
/// workspace. The window binds to it; <see cref="AppCoordinator.SaveProfile"/> saves it.
/// </summary>
/// <remarks>
/// Unlike macOS, an empty shell stays empty, which means the default shell at launch
/// (<see cref="Terminal.DefaultShell"/>); macOS fills in <c>$SHELL</c> and pins it. Saving an edit applies the fields
/// to the terminal as it is now, not as it was when the editor opened, so a change made meanwhile to a field the
/// editor does not show (its order in the group) is kept.
/// </remarks>
public sealed class ProfileDraft
{
    private ProfileDraft(Guid? existingId) => ExistingId = existingId;

    /// <summary>The terminal being edited, or null for a new one.</summary>
    public Guid? ExistingId { get; }

    public bool IsNew => ExistingId is null;

    public string UniqueName { get; set; } = "";
    public Guid GroupId { get; set; }
    public TerminalKind Kind { get; set; } = TerminalKind.Local;
    public string LocalShell { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
    public string StartupCommand { get; set; } = "";
    public string SshHost { get; set; } = "";
    public string SshPort { get; set; } = "22";
    public string SshUsername { get; set; } = "";
    public string SshIdentityFile { get; set; } = "";
    public string SshProxyJump { get; set; } = "";
    public string SshExtraArgs { get; set; } = "";
    public bool UseSSHConfigAlias { get; set; }
    public MCPAccessLevel McpAccess { get; set; } = MCPAccessLevel.InheritPolicy;

    /// <summary>A new terminal is opened in a tab once created.</summary>
    public bool OpenAfterSave { get; set; } = true;

    /// <summary>
    /// A new terminal in <paramref name="defaultGroupId"/>, else the first group: SSH when the group's name contains
    /// "ssh" or all its terminals are SSH ones, named <c>ssh-server</c> or <c>local-shell</c> with a suffix if taken.
    /// </summary>
    public static ProfileDraft ForNew(WorkspaceStore store, Guid? defaultGroupId)
    {
        var groupId = defaultGroupId ?? store.Groups.FirstOrDefault()?.Id ?? Guid.NewGuid();
        var members = store.ProfilesIn(groupId);
        var isSSHGroup = (store.GroupById(groupId) is { } group && SwiftText.Lower(group.Name).Contains("ssh", StringComparison.Ordinal))
            || (members.Count > 0 && members.All(profile => profile.Kind == TerminalKind.Ssh));
        var kind = isSSHGroup ? TerminalKind.Ssh : TerminalKind.Local;
        return new ProfileDraft(null)
        {
            GroupId = groupId,
            Kind = kind,
            UniqueName = NameValidator.SuggestUniqueName(kind == TerminalKind.Ssh ? "ssh-server" : "local-shell", store.Profiles),
        };
    }

    public static ProfileDraft ForEdit(TerminalProfile profile)
    {
        var draft = new ProfileDraft(profile.Id)
        {
            UniqueName = profile.UniqueName,
            GroupId = profile.GroupId,
            Kind = profile.Kind,
            LocalShell = profile.LocalShell ?? "",
            WorkingDirectory = profile.WorkingDirectory ?? "",
            StartupCommand = profile.StartupCommand ?? "",
            McpAccess = profile.McpAccess,
        };
        if (profile.Ssh is { } ssh)
        {
            draft.SshHost = ssh.Host;
            draft.SshPort = ssh.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            draft.SshUsername = ssh.Username ?? "";
            draft.SshIdentityFile = ssh.IdentityFile ?? "";
            draft.SshProxyJump = ssh.ProxyJump ?? "";
            draft.SshExtraArgs = string.Join(' ', ssh.ExtraArgs);
            draft.UseSSHConfigAlias = ssh.UseSSHConfigAlias;
        }
        return draft;
    }

    /// <summary>Why the name cannot be used, shown under the field; null when it can.</summary>
    public string? NameError(WorkspaceStore store) =>
        NameValidator.Validate(UniqueName, store.Profiles, excludingId: ExistingId).Error?.Message;

    /// <summary>The name is usable and an SSH terminal has a host.</summary>
    public bool CanSubmit(WorkspaceStore store) =>
        NameError(store) is null && (Kind != TerminalKind.Ssh || SwiftText.Trim(SshHost).Length > 0);

    /// <summary>
    /// Creates the terminal or updates it. Throws <see cref="WorkspaceStoreException"/> when the store refuses it,
    /// also when the terminal or its group was deleted while the editor was open.
    /// </summary>
    public TerminalProfile SaveTo(WorkspaceStore store)
    {
        var ssh = Kind == TerminalKind.Ssh ? Ssh() : null;
        var localShell = Kind == TerminalKind.Local ? NilIfEmpty(LocalShell) : null;
        if (ExistingId is not { } id)
        {
            return store.CreateProfile(UniqueName, GroupId, Kind, localShell, NilIfEmpty(WorkingDirectory),
                NilIfEmpty(StartupCommand), ssh, McpAccess);
        }
        var current = store.ProfileById(id)
            ?? throw new WorkspaceStoreException(new WorkspaceStoreError.ProfileNotFound(SwiftText.UuidString(id)));
        store.UpdateProfile(current with
        {
            UniqueName = UniqueName,
            GroupId = GroupId,
            Kind = Kind,
            LocalShell = localShell,
            WorkingDirectory = NilIfEmpty(WorkingDirectory),
            StartupCommand = NilIfEmpty(StartupCommand),
            Ssh = ssh,
            McpAccess = McpAccess,
        });
        return store.ProfileById(id)!;
    }

    private SSHConfig Ssh() => new()
    {
        Host = SwiftText.Trim(SshHost),
        Port = Port(SshPort),
        Username = NilIfEmpty(SshUsername),
        IdentityFile = NilIfEmpty(SshIdentityFile),
        ProxyJump = NilIfEmpty(SshProxyJump),
        ExtraArgs = [.. SwiftText.SplitWhitespace(SshExtraArgs)],
        UseSSHConfigAlias = UseSSHConfigAlias,
    };

    /// <summary>
    /// Swift's <c>Int(sshPort) ?? 22</c>: no spaces, an optional sign, digits. A number past what the workspace file
    /// holds on Windows (32 bits) also gives 22.
    /// </summary>
    internal static int Port(string text) =>
        MCPHTTPRequestReader.TryParseSwiftInt(text, out var value) && value is >= int.MinValue and <= int.MaxValue ? (int)value : 22;

    private static string? NilIfEmpty(string text)
    {
        var trimmed = SwiftText.Trim(text);
        return trimmed.Length == 0 ? null : trimmed;
    }
}
