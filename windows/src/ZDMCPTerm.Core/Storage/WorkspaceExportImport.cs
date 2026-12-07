using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;

namespace ZDMCPTerm.Core.Storage;

[JsonConverter(typeof(StrictEnumConverter<WorkspaceImportMode>))]
public enum WorkspaceImportMode
{
    [JsonStringEnumMemberName("merge_update")] MergeUpdate,
    [JsonStringEnumMemberName("merge_skip")] MergeSkip,
    [JsonStringEnumMemberName("replace")] Replace,
}

public static class WorkspaceImportModeText
{
    extension(WorkspaceImportMode mode)
    {
        public string DisplayName => mode switch
        {
            WorkspaceImportMode.MergeUpdate => L10n.Tr("backup.mode.merge_update"),
            WorkspaceImportMode.MergeSkip => L10n.Tr("backup.mode.merge_skip"),
            _ => L10n.Tr("backup.mode.replace"),
        };

        public string RawValue => mode switch
        {
            WorkspaceImportMode.MergeUpdate => "merge_update",
            WorkspaceImportMode.MergeSkip => "merge_skip",
            _ => "replace",
        };
    }
}

/// <summary>A terminal in an inventory file. <c>uniqueName</c> and <c>kind</c> are required; the rest have defaults.</summary>
public sealed record ExportedTerminalEntry
{
    [JsonRequired, JsonPropertyName("uniqueName")] public string UniqueName { get; init; } = "";
    [JsonRequired, JsonPropertyName("kind")] public TerminalKind Kind { get; init; } = TerminalKind.Local;
    [JsonPropertyName("localShell")] public string? LocalShell { get; init; }
    [JsonPropertyName("workingDirectory")] public string? WorkingDirectory { get; init; }
    [JsonPropertyName("startupCommand")] public string? StartupCommand { get; init; }
    [JsonPropertyName("ssh")] public SSHConfig? Ssh { get; init; }
    [JsonPropertyName("mcpAccess")] public MCPAccessLevel McpAccess { get; init; } = MCPAccessLevel.InheritPolicy;
    [JsonPropertyName("colorTag")] public string? ColorTag { get; init; }

    public static ExportedTerminalEntry From(TerminalProfile profile) => new()
    {
        UniqueName = profile.UniqueName,
        Kind = profile.Kind,
        LocalShell = profile.LocalShell,
        WorkingDirectory = profile.WorkingDirectory,
        StartupCommand = profile.StartupCommand,
        Ssh = profile.Ssh,
        McpAccess = profile.McpAccess,
        ColorTag = profile.ColorTag,
    };
}

/// <summary>A group in an inventory file. Only <c>name</c> is required.</summary>
public sealed record ExportedGroupEntry
{
    [JsonRequired, JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("iconName")] public string IconName { get; init; } = "folder.fill";
    [JsonPropertyName("accentColor")] public string AccentColor { get; init; } = "#5E9EFF";
    [JsonPropertyName("isExpanded")] public bool IsExpanded { get; init; } = true;
    [JsonPropertyName("defaultMCPAccess")] public MCPAccessLevel DefaultMCPAccess { get; init; } = MCPAccessLevel.InheritPolicy;
    [JsonPropertyName("terminals")] public ValueList<ExportedTerminalEntry> Terminals { get; init; } = ValueList<ExportedTerminalEntry>.Empty;
}

/// <summary>An exported set of groups and terminals (<c>zdmcpterm-inventory</c> version 1), shared with macOS.</summary>
public sealed record WorkspaceInventoryBundle
{
    public const string CurrentFormat = "zdmcpterm-inventory";
    public const int CurrentVersion = 1;

    [JsonRequired, JsonPropertyName("format")] public string Format { get; init; } = CurrentFormat;
    [JsonRequired, JsonPropertyName("version")] public int Version { get; init; } = CurrentVersion;
    [JsonRequired, JsonPropertyName("exportedAt")] public string ExportedAt { get; init; } = Iso8601Now();
    [JsonRequired, JsonPropertyName("groups")] public ValueList<ExportedGroupEntry> Groups { get; init; } = ValueList<ExportedGroupEntry>.Empty;

    [JsonIgnore]
    public int TotalTerminalCount => Groups.Sum(group => group.Terminals.Count);

    public byte[] EncodedJson() => SwiftJson.Serialize(this);

    public string EncodedJsonString() => Encoding.UTF8.GetString(EncodedJson());

    /// <summary>
    /// Reads an inventory file, a minimal <c>{"groups": [...]}</c>, or a whole <c>workspace.json</c> (turned into an
    /// inventory in sort order).
    /// </summary>
    /// <exception cref="WorkspaceImportException">With <see cref="WorkspaceImportError.InvalidJSONFormat"/>.</exception>
    public static WorkspaceInventoryBundle DecodeFlexible(byte[] data)
    {
        if (TryDecodeWorkspace(data) is { } snapshot)
        {
            var groups = snapshot.Groups.OrderBy(group => group.SortOrder).Select(group => new ExportedGroupEntry
            {
                Name = group.Name,
                IconName = group.IconName,
                AccentColor = group.AccentColor,
                IsExpanded = group.IsExpanded,
                DefaultMCPAccess = group.DefaultMCPAccess,
                Terminals = snapshot.Profiles
                    .Where(profile => profile.GroupId == group.Id)
                    .OrderBy(profile => profile.SortOrder)
                    .Select(ExportedTerminalEntry.From)
                    .ToValueList(),
            });
            return new WorkspaceInventoryBundle { Groups = groups.ToValueList() };
        }

        try
        {
            var loose = SwiftJson.Deserialize<LooseBundle>(data);
            return new WorkspaceInventoryBundle
            {
                Format = loose.Format ?? CurrentFormat,
                Version = loose.Version ?? CurrentVersion,
                ExportedAt = loose.ExportedAt ?? Iso8601Now(),
                Groups = loose.Groups,
            };
        }
        catch (JsonException e)
        {
            throw new WorkspaceImportException(new WorkspaceImportError.InvalidJSONFormat(e.Message));
        }
    }

    private static WorkspaceSnapshot? TryDecodeWorkspace(byte[] data)
    {
        try
        {
            using var document = JsonDocument.Parse(data);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("profiles", out _))
            {
                return null;
            }
            return SwiftJson.Deserialize<WorkspaceSnapshot>(data);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Foundation's <c>ISO8601DateFormatter</c> default: UTC to the second.</summary>
    public static string Iso8601Now() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private sealed record LooseBundle
    {
        [JsonPropertyName("format")] public string? Format { get; init; }
        [JsonPropertyName("version")] public int? Version { get; init; }
        [JsonPropertyName("exportedAt")] public string? ExportedAt { get; init; }
        [JsonRequired, JsonPropertyName("groups")] public ValueList<ExportedGroupEntry> Groups { get; init; } = ValueList<ExportedGroupEntry>.Empty;
    }
}

public sealed record WorkspaceSnapshotSummary(string Name, string FilePath, DateTime UpdatedAt, int GroupCount, int TerminalCount)
{
    public string Id => Name;
}

public readonly record struct MovedProfile(Guid ProfileId, Guid OldGroupId, Guid NewGroupId);

public sealed record WorkspaceImportResult
{
    public WorkspaceImportMode Mode { get; init; }
    public int GroupsCreated { get; init; }
    public int GroupsUpdated { get; init; }
    public int GroupsRemoved { get; init; }
    public int TerminalsCreated { get; init; }
    public int TerminalsUpdated { get; init; }
    public int TerminalsSkipped { get; init; }
    public int TerminalsRemoved { get; init; }
    public ValueList<MovedProfile> MovedProfiles { get; init; } = ValueList<MovedProfile>.Empty;
    public ValueList<Guid> RemovedProfileIds { get; init; } = ValueList<Guid>.Empty;
}
