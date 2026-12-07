using System.Text;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.Storage;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.MCP;

// The inventory of groups and terminals: snapshots, export, import and reset.
public sealed partial class MCPToolRouter
{
    private JSONRPCResponse HandleListTerminalSnapshots(JSONRPCId? id)
    {
        var snapshots = _store.ListSnapshots();
        var items = snapshots.Select(snapshot => (JSONValue)new JSONObject
        {
            ["name"] = snapshot.Name,
            ["file_path"] = snapshot.FilePath,
            ["updated_at"] = Iso8601(new DateTimeOffset(DateTime.SpecifyKind(snapshot.UpdatedAt, DateTimeKind.Utc))),
            ["group_count"] = snapshot.GroupCount,
            ["terminal_count"] = snapshot.TerminalCount,
        }).ToList();
        Record("list_terminal_snapshots", "snapshots", MCPActivityOutcome.Succeeded, L10n.Tr("router.snapshots.listed", snapshots.Count));
        return ToolSuccess(id, EncodeJSON(new JSONObject
        {
            ["snapshots_dir"] = _store.SnapshotsDirectory,
            ["snapshots"] = ArrOf(items),
        }));
    }

    /// <summary>
    /// A <c>file_path</c> argument as macOS reads it (<c>~</c> expanded, made absolute against the working directory,
    /// <c>.</c> and <c>..</c> resolved), or <c>null</c> when Windows cannot form a path from it.
    /// </summary>
    private static string? ResolveFilePath(string rawPath)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(SSHCommandBuilder.ExpandTilde(rawPath)));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private async Task<JSONRPCResponse> HandleExportTerminalsAsync(JSONRPCId? id, JSONObject args)
    {
        var snapshotName = TrimmedStr(args, "snapshot_name");
        var rawFilePath = TrimmedStr(args, "file_path");
        var groupArray = (args.GetValueOrDefault("groups")?.ArrayValue ?? [])
            .Select(value => value.StringValue)
            .OfType<string>()
            .Select(SwiftText.Trim)
            .Where(name => name.Length > 0)
            .Distinct(SwiftText.Canonical)
            .ToList();
        IReadOnlyList<string>? groupFilter = groupArray.Count == 0 ? null : groupArray;

        var hasSnapshot = snapshotName is { Length: > 0 };
        var hasFilePath = rawFilePath is { Length: > 0 };
        var includeJSON = Bool(args, "include_json") ?? (!hasSnapshot && !hasFilePath);

        string? resolvedFilePath = null;
        if (hasFilePath)
        {
            if (SwiftText.ContainsControl(rawFilePath!)) return ToolError(id, "INVALID_PATH: 'file_path' must not contain control characters.");
            if (ResolveFilePath(rawFilePath!) is not { } path) return ToolError(id, $"INVALID_PATH: '{rawFilePath}' is not a usable file path.");
            if (_store.IsProtectedInternalPath(path)) return ToolError(id, new WorkspaceImportError.ProtectedFilePath(path).Message);
            // Writing anywhere but the snapshots folder needs approval unless the policy approves everything.
            if (_store.SecurityPolicy.Mode != MCPSecurityMode.AutoApprove
                && await CheckSecurityGateAsync(
                    "export_terminals", $"export terminals -> {path}", profile: null,
                    targetName: Path.GetFileName(path), targetGroup: null, targetKind: TerminalKind.Local,
                    extraRiskReasons: [L10n.Tr("risk.file_export", path)]) is { } denial)
            {
                return ToolError(id, denial);
            }
            resolvedFilePath = path;
        }

        try
        {
            var bundle = _store.ExportInventory(groupFilter);
            string? savedSnapshotPath = null;
            if (hasSnapshot) savedSnapshotPath = _store.SaveSnapshot(snapshotName!, groupFilter).FilePath;
            if (resolvedFilePath is not null) _store.ExportInventoryToFile(resolvedFilePath, groupFilter);

            Record("export_terminals", savedSnapshotPath ?? resolvedFilePath ?? "inline JSON", MCPActivityOutcome.Succeeded,
                L10n.Tr("router.export.detail", bundle.Groups.Count, bundle.TotalTerminalCount));
            var response = new JSONObject
            {
                ["exported"] = true,
                ["group_count"] = bundle.Groups.Count,
                ["terminal_count"] = bundle.TotalTerminalCount,
                ["snapshot_path"] = savedSnapshotPath,
                ["file_path"] = resolvedFilePath,
            };
            if (includeJSON && JSONValue.TryParse(bundle.EncodedJson(), out var inventory)) response["inventory"] = inventory;
            return ToolSuccess(id, EncodeJSON(response));
        }
        catch (Exception e)
        {
            Record("export_terminals", snapshotName ?? rawFilePath ?? "export", MCPActivityOutcome.Failed, e.Message);
            return ToolError(id, e.Message);
        }
    }

    private async Task<JSONRPCResponse> HandleImportTerminalsAsync(JSONRPCId? id, JSONObject args)
    {
        var snapshotName = TrimmedStr(args, "snapshot_name");
        var rawFilePath = TrimmedStr(args, "file_path");
        var inlineJSON = TrimmedStr(args, "json");
        var modeRaw = Str(args, "mode") ?? WorkspaceImportMode.MergeUpdate.RawValue;
        if (!StrictEnumConverter<WorkspaceImportMode>.TryFromRawValue(modeRaw, out var mode))
        {
            return ToolError(id, "Invalid 'mode': expected 'merge_update', 'merge_skip', or 'replace'.");
        }

        string sourceLabel;
        IReadOnlyList<ExportedGroupEntry> normalizedGroups;
        WorkspaceInventoryBundle bundle;
        try
        {
            if (snapshotName is { Length: > 0 })
            {
                bundle = _store.LoadSnapshotBundle(snapshotName).Bundle;
                sourceLabel = $"snapshot:{snapshotName}";
            }
            else if (rawFilePath is { Length: > 0 })
            {
                if (SwiftText.ContainsControl(rawFilePath)) return ToolError(id, "INVALID_PATH: 'file_path' must not contain control characters.");
                var path = ResolveFilePath(rawFilePath);
                if (path is null || !Path.Exists(path)) return ToolError(id, L10n.Tr("err.backup.file_not_found", path ?? rawFilePath));
                bundle = WorkspaceInventoryBundle.DecodeFlexible(File.ReadAllBytes(path));
                sourceLabel = Path.GetFileName(path);
            }
            else if (inlineJSON is { Length: > 0 })
            {
                bundle = WorkspaceInventoryBundle.DecodeFlexible(Encoding.UTF8.GetBytes(inlineJSON));
                sourceLabel = "inline JSON";
            }
            else
            {
                return ToolError(id, "import_terminals requires one of 'snapshot_name', 'file_path', or 'json'.");
            }
            // Checked before the user is asked, so a broken bundle never reaches the approval prompt.
            normalizedGroups = WorkspaceStore.ValidateInventoryBundle(bundle);
        }
        catch (Exception e)
        {
            return ToolError(id, e.Message);
        }

        var allTerminals = normalizedGroups.SelectMany(group => group.Terminals).ToList();
        var hasSSH = allTerminals.Any(terminal => terminal.Kind == TerminalKind.Ssh);
        var hasAutoApprove = normalizedGroups.Any(group => group.DefaultMCPAccess == MCPAccessLevel.AutoApprove)
            || allTerminals.Any(terminal => terminal.McpAccess == MCPAccessLevel.AutoApprove);
        var hasStartupOrCustomShell = allTerminals.Any(terminal =>
            (terminal.StartupCommand is { } startup && SwiftText.Trim(startup).Length > 0)
            || (terminal.Kind == TerminalKind.Local && !SSHCommandBuilder.IsStandardTrustedShell(terminal.LocalShell)));

        var extraReasons = new List<string> { L10n.Tr("risk.import_summary", normalizedGroups.Count, allTerminals.Count, mode.RawValue) };
        if (mode == WorkspaceImportMode.Replace) extraReasons.Add(L10n.Tr("risk.import_replace"));
        if (hasAutoApprove) extraReasons.Add(L10n.Tr("risk.privilege_change"));
        if (hasStartupOrCustomShell) extraReasons.Add(L10n.Tr("risk.import_startup_or_shell"));

        var groupNamesPreview = string.Join(", ", normalizedGroups.Select(group => $"{group.Name} ({group.Terminals.Count})"));
        var preview = $"import_terminals [{mode.RawValue}] from {sourceLabel}: {groupNamesPreview}";

        if ((_store.SecurityPolicy.Mode != MCPSecurityMode.AutoApprove || mode == WorkspaceImportMode.Replace || hasAutoApprove)
            && await CheckSecurityGateAsync(
                "import_terminals", preview, profile: null,
                targetName: sourceLabel, targetGroup: null, targetKind: hasSSH ? TerminalKind.Ssh : TerminalKind.Local,
                effectiveAccessOverride: mode == WorkspaceImportMode.Replace || hasAutoApprove ? MCPAccessLevel.AlwaysAsk : MCPAccessLevel.InheritPolicy,
                extraRiskReasons: extraReasons) is { } denial)
        {
            return ToolError(id, denial);
        }

        try
        {
            var result = _store.ImportInventory(bundle, mode, enforceReadOnlyProtection: true);
            foreach (var removedId in result.RemovedProfileIds) _sessions.CloseSessions(removedId);

            Record("import_terminals", sourceLabel, MCPActivityOutcome.Succeeded,
                L10n.Tr("router.import.detail", result.GroupsCreated + result.GroupsUpdated, result.TerminalsCreated, result.TerminalsUpdated),
                preview);
            return ToolSuccess(id, EncodeJSON(new JSONObject
            {
                ["imported"] = true,
                ["source"] = sourceLabel,
                ["mode"] = result.Mode.RawValue,
                ["groups_created"] = result.GroupsCreated,
                ["groups_updated"] = result.GroupsUpdated,
                ["groups_removed"] = result.GroupsRemoved,
                ["terminals_created"] = result.TerminalsCreated,
                ["terminals_updated"] = result.TerminalsUpdated,
                ["terminals_skipped"] = result.TerminalsSkipped,
                ["terminals_removed"] = result.TerminalsRemoved,
            }));
        }
        catch (Exception e)
        {
            Record("import_terminals", sourceLabel, MCPActivityOutcome.Failed, e.Message);
            return ToolError(id, e.Message);
        }
    }

    private async Task<JSONRPCResponse> HandleResetTerminalsAsync(JSONRPCId? id, JSONObject args)
    {
        var saveBackup = Bool(args, "save_backup") ?? true;

        // Read-only terminals and groups are checked before the user is asked.
        foreach (var profile in _store.Profiles)
        {
            if (_store.EffectiveMCPAccess(profile) != MCPAccessLevel.ReadOnly) continue;
            var reason = L10n.Tr("risk.read_only");
            Record("reset_terminals", profile.UniqueName, MCPActivityOutcome.Blocked, reason);
            return ToolError(id, $"MCP_ACCESS_DENIED: {reason}");
        }
        foreach (var group in _store.Groups)
        {
            if (group.DefaultMCPAccess != MCPAccessLevel.ReadOnly) continue;
            var reason = L10n.Tr("risk.read_only");
            Record("reset_terminals", group.Name, MCPActivityOutcome.Blocked, reason);
            return ToolError(id, $"MCP_ACCESS_DENIED: {reason}");
        }

        var hasSSH = _store.Profiles.Any(profile => profile.Kind == TerminalKind.Ssh);
        var preview = $"reset_terminals -> Local (local-main), SSH [save_backup={(saveBackup ? "true" : "false")}]";

        // A reset always asks the user.
        if (await CheckSecurityGateAsync(
                "reset_terminals", preview, profile: null,
                targetName: "All Groups & Terminals", targetGroup: null, targetKind: hasSSH ? TerminalKind.Ssh : TerminalKind.Local,
                effectiveAccessOverride: MCPAccessLevel.AlwaysAsk,
                extraRiskReasons: [L10n.Tr("risk.reset_terminals", _store.Groups.Count, _store.Profiles.Count)]) is { } denial)
        {
            return ToolError(id, denial);
        }

        try
        {
            var (result, backupName) = _store.ResetInventoryToDefaults(saveBackup, enforceReadOnlyProtection: true);
            foreach (var removedId in result.RemovedProfileIds) _sessions.CloseSessions(removedId);
            _approvals.RevokeTemporaryGrants();

            Record("reset_terminals", "Local (local-main), SSH", MCPActivityOutcome.Succeeded,
                backupName is null ? L10n.Tr("router.reset.detail") : L10n.Tr("router.reset.detail_with_backup", backupName), preview);
            return ToolSuccess(id, EncodeJSON(new JSONObject
            {
                ["reset"] = true,
                ["backup_snapshot"] = backupName,
                ["groups"] = Arr("Local", "SSH"),
                ["default_terminal"] = "local-main",
                ["terminals_removed"] = result.TerminalsRemoved,
                ["groups_removed"] = result.GroupsRemoved,
            }));
        }
        catch (Exception e)
        {
            Record("reset_terminals", "workspace", MCPActivityOutcome.Failed, e.Message);
            return ToolError(id, e.Message);
        }
    }
}
