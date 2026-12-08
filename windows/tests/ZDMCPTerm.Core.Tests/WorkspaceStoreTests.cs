using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.Storage;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// Port of <c>Tests/ZDMCPTermCoreTests/WorkspaceStoreTests.swift</c>, then the Windows port's own behavior: unreadable
/// files kept, case-only duplicates, events. The MCP export/import tool test needs no running program, so it uses the
/// echoing session stand-in.
/// </summary>
public sealed class WorkspaceStoreTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string MakeTempStorePath() => _temp.NewStorePath();

    [Fact]
    public void EnforcesCaseInsensitiveUniqueNames()
    {
        var store = new WorkspaceStore(MakeTempStorePath(), seedDefaultsIfEmpty: true);
        var localGroup = store.GroupNamed("Local")!;

        store.CreateProfile("prod-api-1", localGroup.Id, TerminalKind.Local);

        Assert.Throws<WorkspaceStoreException>(() => store.CreateProfile("PROD-API-1", localGroup.Id, TerminalKind.Local));
        Assert.Throws<WorkspaceStoreException>(() => store.CreateProfile("   ", localGroup.Id, TerminalKind.Local));
        Assert.Throws<WorkspaceStoreException>(() => store.CreateProfile("bad/name", localGroup.Id, TerminalKind.Local));
    }

    [Fact]
    public void RenameAndMoveAcrossGroupsAndPersist()
    {
        var path = MakeTempStorePath();
        var store = new WorkspaceStore(path, seedDefaultsIfEmpty: true);
        var localGroup = store.GroupNamed("Local")!;
        var prodGroup = store.CreateGroup("Production", iconName: "server.rack", accentColor: "#F87171");

        var p1 = store.CreateProfile("api-1", localGroup.Id, TerminalKind.Local);
        var p2 = store.CreateProfile("api-2", localGroup.Id, TerminalKind.Local);

        // Duplicate rename rejected
        Assert.Throws<WorkspaceStoreException>(() => store.RenameProfile(p2.Id, newUniqueName: "API-1"));

        // Valid rename + move
        var renamed = store.RenameProfile(p1.Id, newUniqueName: "prod-api-1", newGroupId: prodGroup.Id);
        Assert.Equal("prod-api-1", renamed.UniqueName);
        Assert.Equal(prodGroup.Id, renamed.GroupId);

        // Drag move p2 to Production before p1
        store.MoveProfile(p2.Id, prodGroup.Id, beforeProfileId: p1.Id);
        Assert.Equal(["api-2", "prod-api-1"], store.ProfilesIn(prodGroup.Id).Select(p => p.UniqueName));

        // Reload from disk and verify full persistence
        var reloaded = new WorkspaceStore(path, seedDefaultsIfEmpty: false);
        Assert.Equal(3, reloaded.Groups.Count);
        Assert.Equal(prodGroup.Id, reloaded.ProfileNamed("PROD-API-1")?.GroupId);
        Assert.Equal(["api-2", "prod-api-1"], reloaded.ProfilesIn(prodGroup.Id).Select(p => p.UniqueName));
    }

    [Fact]
    public void MoveProfileAfterAnchorReachesEndOfGroup()
    {
        var path = MakeTempStorePath();
        var store = new WorkspaceStore(path, seedDefaultsIfEmpty: true);
        var group = store.CreateGroup("Reorder");
        string[] Names() => store.ProfilesIn(group.Id).Select(p => p.UniqueName).ToArray();

        var a = store.CreateProfile("a", group.Id, TerminalKind.Local);
        var b = store.CreateProfile("b", group.Id, TerminalKind.Local);
        var c = store.CreateProfile("c", group.Id, TerminalKind.Local);
        Assert.Equal(["a", "b", "c"], Names());

        // Drop on the bottom half of the last row -> becomes the last item
        store.MoveProfileAfter(a.Id, group.Id, afterProfileId: c.Id);
        Assert.Equal(["b", "c", "a"], Names());

        // Drop on the bottom half of a middle row -> inserted right after it
        store.MoveProfileAfter(a.Id, group.Id, afterProfileId: b.Id);
        Assert.Equal(["b", "a", "c"], Names());

        // "After the row directly above me" keeps the order unchanged
        store.MoveProfileAfter(a.Id, group.Id, afterProfileId: b.Id);
        Assert.Equal(["b", "a", "c"], Names());

        // Before-anchor behavior is unchanged
        store.MoveProfile(c.Id, group.Id, beforeProfileId: b.Id);
        Assert.Equal(["c", "b", "a"], Names());

        var reloaded = new WorkspaceStore(path, seedDefaultsIfEmpty: false);
        Assert.Equal(["c", "b", "a"], reloaded.ProfilesIn(group.Id).Select(p => p.UniqueName));
    }

    [Fact]
    public void DeleteGroupMovesProfilesToFallback()
    {
        var store = new WorkspaceStore(MakeTempStorePath(), seedDefaultsIfEmpty: true);
        var localGroup = store.GroupNamed("Local")!;
        var tempGroup = store.CreateGroup("Temp");
        store.CreateProfile("temp-box", tempGroup.Id, TerminalKind.Local);

        store.DeleteGroup(tempGroup.Id, moveProfilesTo: localGroup.Id);
        Assert.Null(store.GroupNamed("Temp"));
        Assert.Equal(localGroup.Id, store.ProfileNamed("temp-box")?.GroupId);
    }

    [Fact]
    public void ImportSSHHostsResolvesNameCollisions()
    {
        var store = new WorkspaceStore(MakeTempStorePath(), seedDefaultsIfEmpty: true);
        var sshGroup = store.GroupNamed("SSH")!;

        store.CreateProfile("bastion", sshGroup.Id, TerminalKind.Ssh, ssh: new SSHConfig { Host = "bastion" });
        var imported = store.ImportSSHHosts(
        [
            new SSHConfigHostEntry { Alias = "bastion", HostName = "10.0.0.1", User = "ubuntu", Port = 2222 },
            new SSHConfigHostEntry { Alias = "db-primary", HostName = "10.0.0.2", User = "postgres" },
        ], sshGroup.Id);

        Assert.Equal(["bastion-2", "db-primary"], imported.Select(p => p.UniqueName));
        Assert.True(imported[0].Ssh?.UseSSHConfigAlias);
        Assert.Equal(2222, imported[0].Ssh?.Port);
    }

    [Fact]
    public void ReorderGroupsUpDownAndDragAndPersist()
    {
        var path = MakeTempStorePath();
        var store = new WorkspaceStore(path, seedDefaultsIfEmpty: true);
        var g3 = store.CreateGroup("Prod-East");
        var g4 = store.CreateGroup("Staging");
        string[] Names(WorkspaceStore s) => s.Groups.Select(g => g.Name).ToArray();
        Assert.Equal(["Local", "SSH", "Prod-East", "Staging"], Names(store));

        // Move Staging up by 1
        store.MoveGroupBy(g4.Id, -1);
        Assert.Equal(["Local", "SSH", "Staging", "Prod-East"], Names(store));

        // Move Prod-East to top via drag-before Local
        var localId = store.GroupNamed("Local")!.Id;
        store.MoveGroupBefore(g3.Id, localId);
        Assert.Equal(["Prod-East", "Local", "SSH", "Staging"], Names(store));

        // Move Prod-East up at index 0 -> no-op
        store.MoveGroupBy(g3.Id, -1);
        Assert.Equal(["Prod-East", "Local", "SSH", "Staging"], Names(store));

        // Reload from disk and verify sortOrder persisted
        var reloaded = new WorkspaceStore(path, seedDefaultsIfEmpty: false);
        Assert.Equal(["Prod-East", "Local", "SSH", "Staging"], Names(reloaded));
    }

    [Fact]
    public void ExportAndImportSnapshotsFilesAndMergeReplaceModes()
    {
        var sourcePath = MakeTempStorePath();
        var sourceStore = new WorkspaceStore(sourcePath, seedDefaultsIfEmpty: true);
        var prodGroup = sourceStore.CreateGroup("Production", iconName: "server.rack", accentColor: "#F87171");
        sourceStore.CreateProfile("prod-db-1", prodGroup.Id, TerminalKind.Ssh,
            ssh: new SSHConfig { Host = "10.0.10.5", Port = 2222, Username = "postgres" }, mcpAccess: MCPAccessLevel.AlwaysAsk);
        sourceStore.CreateProfile("prod-web-1", prodGroup.Id, TerminalKind.Ssh,
            ssh: new SSHConfig { Host = "10.0.10.6", Username = "ubuntu" });

        // 1. Save & list filtered snapshot
        var snap = sourceStore.SaveSnapshot("prod-only", groupFilter: ["Production"]);
        Assert.Equal(1, snap.GroupCount);
        Assert.Equal(2, snap.TerminalCount);
        Assert.Equal(["prod-only"], sourceStore.ListSnapshots().Select(s => s.Name));

        // Reject path traversal snapshot names & overwriting workspace.json
        Assert.Throws<WorkspaceImportException>(() => sourceStore.SaveSnapshot("../escape"));
        Assert.Throws<WorkspaceImportException>(() => sourceStore.ExportInventoryToFile(sourcePath));

        // 2. Import into fresh target store via merge_skip & merge_update
        var targetStore = new WorkspaceStore(MakeTempStorePath(), seedDefaultsIfEmpty: true);
        var existingSSHGroup = targetStore.GroupNamed("SSH")!;
        var originalWeb = targetStore.CreateProfile("prod-web-1", existingSSHGroup.Id, TerminalKind.Ssh,
            ssh: new SSHConfig { Host = "192.168.1.99", Username = "olduser" });

        var loadedBundle = sourceStore.LoadSnapshotBundle("prod-only").Bundle;

        // merge_skip keeps existing prod-web-1 untouched and adds prod-db-1
        var skipResult = targetStore.ImportInventory(loadedBundle, WorkspaceImportMode.MergeSkip);
        Assert.Equal(1, skipResult.GroupsCreated);
        Assert.Equal(1, skipResult.TerminalsCreated);
        Assert.Equal(1, skipResult.TerminalsSkipped);
        Assert.Equal("192.168.1.99", targetStore.ProfileNamed("prod-web-1")?.Ssh?.Host);
        Assert.Equal(existingSSHGroup.Id, targetStore.ProfileNamed("prod-web-1")?.GroupId);

        // merge_update updates prod-web-1 in place (keeping its id) and moves it to Production
        var updateResult = targetStore.ImportInventory(loadedBundle, WorkspaceImportMode.MergeUpdate);
        Assert.Equal(2, updateResult.TerminalsUpdated);
        Assert.Single(updateResult.MovedProfiles);
        var updatedWeb = targetStore.ProfileNamed("prod-web-1")!;
        Assert.Equal(originalWeb.Id, updatedWeb.Id);
        Assert.Equal("10.0.10.6", updatedWeb.Ssh?.Host);
        Assert.Equal("Production", targetStore.GroupById(updatedWeb.GroupId)?.Name);

        // 3. replace mode removes groups/profiles absent from bundle while keeping matching ids
        var replaceResult = targetStore.ImportInventory(loadedBundle, WorkspaceImportMode.Replace);
        Assert.Equal(["Production"], targetStore.Groups.Select(g => g.Name));
        Assert.Equal(2, targetStore.Profiles.Count);
        Assert.True(replaceResult.TerminalsRemoved >= 1);
        Assert.Equal(originalWeb.Id, targetStore.ProfileNamed("prod-web-1")?.Id);

        // 4. Raw workspace.json files also decode via DecodeFlexible
        var decodedRaw = WorkspaceInventoryBundle.DecodeFlexible(File.ReadAllBytes(sourcePath));
        Assert.Equal(3, decodedRaw.Groups.Count);
        Assert.Equal(3, decodedRaw.TotalTerminalCount);
    }

    // MARK: - Windows port

    [Fact]
    public void KeepsAnUnreadableWorkspaceInsteadOfOverwritingIt()
    {
        var path = MakeTempStorePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var broken = "{ \"schemaVersion\": 1, \"groups\": [ truncated"u8.ToArray();
        File.WriteAllBytes(path, broken);

        var store = new WorkspaceStore(path, seedDefaultsIfEmpty: true);

        Assert.NotNull(store.LoadError);
        Assert.NotNull(store.PreservedUnreadablePath);
        Assert.StartsWith(path + ".unreadable-", store.PreservedUnreadablePath);
        Assert.Equal(broken, File.ReadAllBytes(store.PreservedUnreadablePath!));
        // The store started fresh and saved its defaults next to the kept file.
        Assert.Equal(["Local", "SSH"], store.Groups.Select(g => g.Name));
        Assert.Equal(["Local", "SSH"], new WorkspaceStore(path, seedDefaultsIfEmpty: false).Groups.Select(g => g.Name));
    }

    [Fact]
    public void LeavesAWorkspaceHeldOpenByAnotherProgramInPlace()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows sharing modes (Unix has no mandatory locks)");
        var path = MakeTempStorePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var original = File.ReadAllBytes(Path.Combine(TestFiles.WorkspaceFixtures, "workspace-macos.json"));
        File.WriteAllBytes(path, original);

        WorkspaceStore store;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            store = new WorkspaceStore(path);
        }

        Assert.NotNull(store.LoadError);
        Assert.Null(store.PreservedUnreadablePath);
        Assert.True(store.IsSaveBlocked);
        Assert.NotNull(store.LastSaveError); // The defaults it started with were not saved.
        Assert.Throws<IOException>(store.Save);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.unreadable-*"));

        // Once the file can be read, loading again picks it up and saving works.
        store.Load();
        Assert.Null(store.LoadError);
        Assert.False(store.IsSaveBlocked);
        Assert.Equal(["Local", "운영 서버"], store.Groups.Select(g => g.Name));
        store.Save();
    }

    [Fact]
    public void BlocksSavingWhileTheWorkspaceCannotBeRead()
    {
        // Something that is not a readable file where workspace.json should be.
        var path = MakeTempStorePath();
        Directory.CreateDirectory(path);

        var store = new WorkspaceStore(path);

        Assert.NotNull(store.LoadError);
        Assert.True(store.IsSaveBlocked);
        Assert.Throws<IOException>(store.Save);
        Assert.True(Directory.Exists(path));

        Directory.Delete(path);
        File.Copy(Path.Combine(TestFiles.WorkspaceFixtures, "workspace-macos.json"), path);
        store.Load();
        Assert.False(store.IsSaveBlocked);
        Assert.Equal(4, store.Profiles.Count);
        store.Save();
    }

    [Fact]
    public void LoadsAWorkspaceWithAByteOrderMark()
    {
        var path = MakeTempStorePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. File.ReadAllBytes(Path.Combine(TestFiles.WorkspaceFixtures, "workspace-macos.json"))]);

        var store = new WorkspaceStore(path);

        Assert.Null(store.LoadError);
        Assert.Equal(4, store.Profiles.Count);
    }

    [Fact]
    public void ReplaceImportKeepsTheFirstOfNamesThatDifferOnlyInCase()
    {
        // A hand-edited workspace.json with "web" and "WEB": the macOS app traps on it in a replace import.
        var path = MakeTempStorePath();
        var groupId = Guid.NewGuid();
        var first = new TerminalProfile { UniqueName = "web", GroupId = groupId, SortOrder = 0 };
        var second = new TerminalProfile { UniqueName = "WEB", GroupId = groupId, SortOrder = 1 };
        var snapshot = new WorkspaceSnapshot
        {
            Groups = [new TerminalGroup { Id = groupId, Name = "Local" }, new TerminalGroup { Name = "LOCAL", SortOrder = 1 }],
            Profiles = [first, second],
        };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, SwiftJson.Serialize(snapshot));
        var store = new WorkspaceStore(path);

        var bundle = new WorkspaceInventoryBundle
        {
            Groups = [new ExportedGroupEntry { Name = "local", Terminals = [new ExportedTerminalEntry { UniqueName = "Web" }] }],
        };
        var result = store.ImportInventory(bundle, WorkspaceImportMode.Replace);

        Assert.Equal(groupId, store.Groups.Single().Id);
        Assert.Equal(first.Id, store.Profiles.Single().Id);
        Assert.Equal([second.Id], result.RemovedProfileIds);
        Assert.Equal(1, result.GroupsRemoved);
    }

    [Fact]
    public void RaisesOneChangedPerCallOutsideTheLock()
    {
        var store = new WorkspaceStore(MakeTempStorePath());
        store.CreateGroup("Extra");
        var changed = 0;
        var imported = new List<WorkspaceImportResult>();
        var readFromAnotherThread = false;
        store.Changed += () =>
        {
            changed++;
            // Another thread can take the lock while handlers run.
            readFromAnotherThread = Task.Run(() => store.Groups.Count).Wait(TimeSpan.FromSeconds(5));
        };
        store.InventoryImported += imported.Add;

        // Saves a snapshot, then a replace import: nested calls, one notification.
        var (result, backup) = store.ResetInventoryToDefaults();

        Assert.Equal(1, changed);
        Assert.True(readFromAnotherThread);
        Assert.Equal([result], imported);
        Assert.NotNull(backup);
        Assert.Equal(["Local", "SSH"], store.Groups.Select(g => g.Name));
    }

    [Fact]
    public void RaisesNothingForARefusedChange()
    {
        var store = new WorkspaceStore(MakeTempStorePath());
        var changed = 0;
        store.Changed += () => changed++;
        var group = store.GroupNamed("SSH")!;

        Assert.Throws<WorkspaceStoreException>(() => store.ImportSSHHosts([new SSHConfigHostEntry { Alias = "new-host" }], Guid.NewGuid()));
        Assert.Throws<WorkspaceStoreException>(() => store.CreateGroup("ssh"));
        Assert.Equal(0, changed);

        // Two profiles, one notification.
        store.ImportSSHHosts([new SSHConfigHostEntry { Alias = "new-host" }, new SSHConfigHostEntry { Alias = "a/b" }], group.Id);
        Assert.Equal(1, changed);
        Assert.NotNull(store.ProfileNamed("a-b"));
    }

    [Fact]
    public async Task McpExportAndImportToolsEnforceApprovalAndSecurityValidation()
    {
        using var harness = new RouterHarness();
        var store = harness.Store;
        harness.Mode = MCPSecurityMode.Smart;

        // 1. Export a snapshot over MCP and list it.
        var exportResult = await harness.CallAsync("export_terminals", new JSONObject
        {
            ["snapshot_name"] = "mcp-snap-1",
            ["include_json"] = true,
        });
        Assert.False(exportResult.IsError, exportResult.Text);
        Assert.Contains("mcp-snap-1.json", exportResult.Text);

        var listResult = await harness.CallAsync("list_terminal_snapshots");
        Assert.False(listResult.IsError);
        Assert.Contains("mcp-snap-1", listResult.Text);

        // 2. Imported JSON with dangerous extra ssh arguments (-oProxyCommand=...) fails before anyone is asked.
        var approvalCount = 0;
        harness.Approvals.ApprovalRequested += request =>
        {
            approvalCount++;
            harness.Approvals.ApproveOnce(request.Id);
        };

        const string evilJson = """
            {
              "groups": [
                {
                  "name": "EvilGroup",
                  "terminals": [
                    {
                      "uniqueName": "evil-box",
                      "kind": "ssh",
                      "ssh": {
                        "host": "10.0.0.5",
                        "port": 22,
                        "extraArgs": ["-oProxyCommand=sh -c id"],
                        "useSSHConfigAlias": false
                      }
                    }
                  ]
                }
              ]
            }
            """;
        var evilImport = await harness.CallAsync("import_terminals", new JSONObject { ["json"] = evilJson });
        Assert.True(evilImport.IsError);
        Assert.Contains("INVALID_SSH_CONFIG", evilImport.Text);
        Assert.Equal(0, approvalCount);

        // 3. A valid import asks once in smart mode, then applies.
        const string validJson = """
            {
              "groups": [
                {
                  "name": "Site-A",
                  "iconName": "server.rack",
                  "accentColor": "#5E9EFF",
                  "terminals": [
                    {
                      "uniqueName": "site-a-db",
                      "kind": "ssh",
                      "ssh": {
                        "host": "192.168.50.10",
                        "port": 22,
                        "username": "admin",
                        "extraArgs": [],
                        "useSSHConfigAlias": false
                      }
                    }
                  ]
                }
              ]
            }
            """;
        var validImport = await harness.CallAsync("import_terminals", new JSONObject
        {
            ["json"] = validJson,
            ["mode"] = "merge_update",
        });
        Assert.False(validImport.IsError, validImport.Text);
        Assert.Equal(1, approvalCount);
        Assert.NotNull(store.GroupNamed("Site-A"));
        Assert.Equal("192.168.50.10", store.ProfileNamed("site-a-db")?.Ssh?.Host);

        // 4. An import that would overwrite a read-only terminal is refused.
        var readOnly = store.ProfileNamed("site-a-db")! with { McpAccess = MCPAccessLevel.ReadOnly };
        store.UpdateProfile(readOnly);
        var overwriteReadOnly = await harness.CallAsync("import_terminals", new JSONObject
        {
            ["json"] = validJson,
            ["mode"] = "merge_update",
        });
        Assert.True(overwriteReadOnly.IsError);
        Assert.Contains("MCP_ACCESS_DENIED", overwriteReadOnly.Text);

        // 5. So is a reset while a read-only terminal exists.
        var blockedReset = await harness.CallAsync("reset_terminals");
        Assert.True(blockedReset.IsError);
        Assert.Contains("MCP_ACCESS_DENIED", blockedReset.Text);

        // Without it, a reset still asks even in auto-approve mode, saves a backup, and leaves Local (local-main) + SSH.
        harness.Mode = MCPSecurityMode.AutoApprove;
        store.UpdateProfile(readOnly with { McpAccess = MCPAccessLevel.InheritPolicy });
        var approvalsBefore = approvalCount;
        var resetResult = await harness.CallAsync("reset_terminals", new JSONObject { ["save_backup"] = true });
        Assert.False(resetResult.IsError, resetResult.Text);
        Assert.Equal(approvalsBefore + 1, approvalCount);
        Assert.Equal(["Local", "SSH"], store.Groups.Select(g => g.Name));
        Assert.Equal(["local-main"], store.Profiles.Select(p => p.UniqueName));
        Assert.Equal(TerminalKind.Local, store.Profiles[0].Kind);
        Assert.Contains(store.ListSnapshots(), snapshot => snapshot.Name.StartsWith("before-reset-", StringComparison.Ordinal));
    }
}
