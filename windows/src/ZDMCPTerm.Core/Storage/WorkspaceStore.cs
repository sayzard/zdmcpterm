using System.Globalization;
using System.Text.Json;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Storage;

/// <summary>
/// The saved groups, terminals, MCP policy and appearance, kept in <c>workspace.json</c> (same format as macOS).
/// Every change is written to disk at once.
/// </summary>
/// <remarks>
/// <para>Thread-safe: one lock guards the state, so the UI and the MCP server can both call in. <see cref="Changed"/>
/// and <see cref="InventoryImported"/> are raised after the lock is released, on the thread that made the change;
/// UI handlers must marshal to their dispatcher.</para>
/// <para>Unlike the macOS app, a <c>workspace.json</c> that does not decode is moved aside
/// (<c>workspace.json.unreadable-&lt;time&gt;</c>) rather than overwritten by the defaults, and one that cannot be
/// read is not saved over; see <see cref="Load"/> and <see cref="LoadError"/>.</para>
/// </remarks>
public sealed class WorkspaceStore
{
    private readonly Lock _gate = new();
    private readonly List<WorkspaceImportResult> _pendingImports = [];
    private List<TerminalGroup> _groups = [];
    private List<TerminalProfile> _profiles = [];
    private MCPSecurityPolicy _securityPolicy = new();
    private TerminalAppearance _appearance = new();
    private int _depth;
    private bool _changed;
    private bool _saveBlocked;

    public WorkspaceStore(string? storagePath = null, bool seedDefaultsIfEmpty = true)
    {
        StoragePath = Path.GetFullPath(storagePath ?? DefaultStoragePath());
        Load();
        Mutate(() =>
        {
            if (_groups.Count > 0 || !seedDefaultsIfEmpty) return;
            SeedDefaults();
            Persist();
        });
    }

    /// <summary>Raised after groups, terminals, the policy or the appearance change (also after <see cref="Load"/>).</summary>
    public event Action? Changed;

    /// <summary>Raised after <see cref="ImportInventory"/> changes the inventory, so open tabs can follow moved or removed terminals.</summary>
    public event Action<WorkspaceImportResult>? InventoryImported;

    public string StoragePath { get; }

    public string SnapshotsDirectory => Path.Combine(Path.GetDirectoryName(StoragePath)!, "snapshots");

    /// <summary>Why the last <see cref="Load"/> could not read or decode <c>workspace.json</c>, or null.</summary>
    public string? LoadError { get; private set; }

    /// <summary>Where a <c>workspace.json</c> that did not decode was moved, or null.</summary>
    public string? PreservedUnreadablePath { get; private set; }

    /// <summary>True while saving is refused because <c>workspace.json</c> could not be read or moved aside.</summary>
    public bool IsSaveBlocked
    {
        get { lock (_gate) return _saveBlocked; }
    }

    /// <summary>The error of the last automatic save, or null after one succeeds.</summary>
    public Exception? LastSaveError { get; private set; }

    /// <summary><c>%LOCALAPPDATA%\zdmcpterm\workspace.json</c>.</summary>
    public static string DefaultStoragePath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "zdmcpterm", "workspace.json");

    // MARK: - State

    public IReadOnlyList<TerminalGroup> Groups
    {
        get { lock (_gate) return _groups.ToArray(); }
    }

    public IReadOnlyList<TerminalProfile> Profiles
    {
        get { lock (_gate) return _profiles.ToArray(); }
    }

    public MCPSecurityPolicy SecurityPolicy
    {
        get { lock (_gate) return _securityPolicy; }
        set => Mutate(() =>
        {
            _securityPolicy = value;
            Persist();
        });
    }

    public TerminalAppearance Appearance
    {
        get { lock (_gate) return _appearance; }
        set => Mutate(() =>
        {
            _appearance = value;
            Persist();
        });
    }

    // MARK: - Persistence

    /// <summary>
    /// Reads <c>workspace.json</c>. A file whose contents do not decode is moved aside and the store starts empty. A
    /// file that cannot be read at all (held open by another program, no permission) is left alone and saving is
    /// blocked until a later <see cref="Load"/> succeeds, so a valid file is never replaced by defaults.
    /// </summary>
    public void Load() => Mutate(() =>
    {
        SecureFileWriter.TightenPermissionsIfExists(Path.GetDirectoryName(StoragePath)!, StoragePath);
        if (ReadStorageFile() is not { } data) return;
        try
        {
            var snapshot = SwiftJson.Deserialize<WorkspaceSnapshot>(data);
            _groups = snapshot.Groups.OrderBy(group => group.SortOrder).ToList();
            _profiles = snapshot.Profiles.OrderBy(profile => profile.SortOrder).ToList();
            _securityPolicy = snapshot.SecurityPolicy;
            _appearance = snapshot.Appearance;
            LoadError = null;
            _saveBlocked = false;
            _changed = true;
        }
        catch (JsonException e)
        {
            PreserveUnreadableFile(e);
        }
    });

    /// <summary>The file's bytes; null when there is no file or it cannot be read (then saving is blocked).</summary>
    private byte[]? ReadStorageFile()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return File.ReadAllBytes(StoragePath);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(25 << attempt); // Another program (a second instance, antivirus, backup) may hold it briefly.
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                LoadError = e.Message;
                _saveBlocked = true;
                return null;
            }
        }
    }

    public void Save()
    {
        lock (_gate) SaveLocked();
    }

    private void SaveLocked()
    {
        if (_saveBlocked)
        {
            throw new IOException($"{StoragePath} could not be read or moved aside, so it is not overwritten. {LoadError}");
        }
        var snapshot = new WorkspaceSnapshot
        {
            Groups = _groups.ToValueList(),
            Profiles = _profiles.ToValueList(),
            SecurityPolicy = _securityPolicy,
            Appearance = _appearance,
        };
        SecureFileWriter.WriteAtomic(SwiftJson.Serialize(snapshot), StoragePath);
    }

    /// <summary>Saves (recording, not throwing, a failure) and marks the state changed. Call with the lock held.</summary>
    private void Persist()
    {
        try
        {
            SaveLocked();
            LastSaveError = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LastSaveError = e;
        }
        _changed = true;
    }

    /// <summary>
    /// Keeps a <c>workspace.json</c> that does not decode: moves it aside so the store can start fresh, or, when even
    /// that fails, refuses to save over it.
    /// </summary>
    private void PreserveUnreadableFile(Exception error)
    {
        LoadError = error.Message;
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var aside = $"{StoragePath}.unreadable-{stamp}";
        for (var n = 2; File.Exists(aside); n++) aside = $"{StoragePath}.unreadable-{stamp}-{n}";
        try
        {
            File.Move(StoragePath, aside);
            PreservedUnreadablePath = aside;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _saveBlocked = true;
        }
    }

    private void SeedDefaults()
    {
        var localGroup = new TerminalGroup { Name = "Local", IconName = "laptopcomputer", AccentColor = "#34D399", SortOrder = 0 };
        var sshGroup = new TerminalGroup { Name = "SSH", IconName = "server.rack", AccentColor = "#5E9EFF", SortOrder = 1 };
        _groups = [localGroup, sshGroup];
        _profiles = [new TerminalProfile { UniqueName = "local-main", GroupId = localGroup.Id, SortOrder = 0, Kind = TerminalKind.Local }];
    }

    /// <summary>
    /// Runs <paramref name="body"/> under the lock. Calls nest (the lock is reentrant); the outermost one raises the
    /// events, after releasing the lock, even when <paramref name="body"/> throws part way.
    /// </summary>
    private T Mutate<T>(Func<T> body)
    {
        var outermost = false;
        var notify = false;
        WorkspaceImportResult[] imports = [];
        try
        {
            lock (_gate)
            {
                _depth++;
                try
                {
                    return body();
                }
                finally
                {
                    _depth--;
                    if (_depth == 0)
                    {
                        outermost = true;
                        notify = _changed;
                        _changed = false;
                        imports = [.. _pendingImports];
                        _pendingImports.Clear();
                    }
                }
            }
        }
        finally
        {
            if (outermost)
            {
                if (notify) Changed?.Invoke();
                foreach (var result in imports) InventoryImported?.Invoke(result);
            }
        }
    }

    private void Mutate(Action body) => Mutate(() =>
    {
        body();
        return 0;
    });

    private static string Key(Guid id) => SwiftText.UuidString(id);

    // MARK: - Queries

    public IReadOnlyList<TerminalProfile> ProfilesIn(Guid groupId)
    {
        lock (_gate) return _profiles.Where(profile => profile.GroupId == groupId).OrderBy(profile => profile.SortOrder).ToArray();
    }

    public TerminalGroup? GroupById(Guid id)
    {
        lock (_gate) return _groups.FirstOrDefault(group => group.Id == id);
    }

    public TerminalGroup? GroupNamed(string name)
    {
        var target = SwiftText.Lower(SwiftText.Trim(name));
        lock (_gate) return _groups.FirstOrDefault(group => SwiftText.Lower(group.Name) == target);
    }

    public TerminalProfile? ProfileById(Guid id)
    {
        lock (_gate) return _profiles.FirstOrDefault(profile => profile.Id == id);
    }

    public TerminalProfile? ProfileNamed(string uniqueName)
    {
        var target = SwiftText.Lower(NameValidator.Normalize(uniqueName));
        lock (_gate) return _profiles.FirstOrDefault(profile => SwiftText.Lower(profile.UniqueName) == target);
    }

    /// <summary>The profile's own access level, else its group's, else <see cref="MCPAccessLevel.InheritPolicy"/>.</summary>
    public MCPAccessLevel EffectiveMCPAccess(TerminalProfile profile)
    {
        if (profile.McpAccess != MCPAccessLevel.InheritPolicy) return profile.McpAccess;
        if (GroupById(profile.GroupId) is { } group && group.DefaultMCPAccess != MCPAccessLevel.InheritPolicy) return group.DefaultMCPAccess;
        return MCPAccessLevel.InheritPolicy;
    }

    private int NextProfileOrder(Guid groupId) =>
        _profiles.Where(profile => profile.GroupId == groupId).Select(profile => profile.SortOrder).DefaultIfEmpty(-1).Max() + 1;

    private int IndexOfGroup(Guid id) => _groups.FindIndex(group => group.Id == id);

    private int IndexOfProfile(Guid id) => _profiles.FindIndex(profile => profile.Id == id);

    // MARK: - Group CRUD

    public TerminalGroup CreateGroup(
        string name,
        string iconName = "folder.fill",
        string accentColor = "#5E9EFF",
        MCPAccessLevel defaultMCPAccess = MCPAccessLevel.InheritPolicy) => Mutate(() =>
    {
        var trimmed = SwiftText.Trim(name);
        if (trimmed.Length == 0) throw new WorkspaceStoreException(new WorkspaceStoreError.EmptyGroupName());
        var lowered = SwiftText.Lower(trimmed);
        if (_groups.Any(group => SwiftText.Lower(group.Name) == lowered))
        {
            throw new WorkspaceStoreException(new WorkspaceStoreError.DuplicateGroupName(trimmed));
        }
        var group = new TerminalGroup
        {
            Name = trimmed,
            IconName = iconName,
            AccentColor = accentColor,
            SortOrder = _groups.Select(existing => existing.SortOrder).DefaultIfEmpty(-1).Max() + 1,
            IsExpanded = true,
            DefaultMCPAccess = defaultMCPAccess,
        };
        _groups.Add(group);
        Persist();
        return group;
    });

    public TerminalGroup FindOrCreateGroup(string name, string iconName = "server.rack", string accentColor = "#5E9EFF") => Mutate(() =>
        GroupNamed(name) ?? CreateGroup(name, iconName, accentColor));

    public void UpdateGroup(TerminalGroup updated) => Mutate(() =>
    {
        var index = IndexOfGroup(updated.Id);
        if (index < 0) throw new WorkspaceStoreException(new WorkspaceStoreError.GroupNotFound(Key(updated.Id)));
        var trimmed = SwiftText.Trim(updated.Name);
        if (trimmed.Length == 0) throw new WorkspaceStoreException(new WorkspaceStoreError.EmptyGroupName());
        var lowered = SwiftText.Lower(trimmed);
        if (_groups.Any(group => group.Id != updated.Id && SwiftText.Lower(group.Name) == lowered))
        {
            throw new WorkspaceStoreException(new WorkspaceStoreError.DuplicateGroupName(trimmed));
        }
        _groups[index] = updated with { Name = trimmed };
        Persist();
    });

    public void ToggleGroupExpanded(Guid groupId) => Mutate(() =>
    {
        var index = IndexOfGroup(groupId);
        if (index < 0) return;
        _groups[index] = _groups[index] with { IsExpanded = !_groups[index].IsExpanded };
        Persist();
    });

    /// <summary>
    /// Deletes a group. Its terminals move to the end of <paramref name="moveProfilesTo"/> when that is another
    /// existing group; otherwise they are deleted too.
    /// </summary>
    public void DeleteGroup(Guid id, Guid? moveProfilesTo = null) => Mutate(() =>
    {
        if (_groups.Count <= 1) throw new WorkspaceStoreException(new WorkspaceStoreError.CannotDeleteLastGroup());
        var index = IndexOfGroup(id);
        if (index < 0) throw new WorkspaceStoreException(new WorkspaceStoreError.GroupNotFound(Key(id)));

        if (moveProfilesTo is { } targetId && targetId != id && IndexOfGroup(targetId) >= 0)
        {
            var nextOrder = NextProfileOrder(targetId);
            for (var i = 0; i < _profiles.Count; i++)
            {
                if (_profiles[i].GroupId != id) continue;
                _profiles[i] = _profiles[i] with { GroupId = targetId, SortOrder = nextOrder++ };
            }
        }
        else
        {
            _profiles.RemoveAll(profile => profile.GroupId == id);
        }

        _groups.RemoveAt(index);
        ReindexGroups();
        Persist();
    });

    /// <summary>Moves a group to <paramref name="toIndex"/> (clamped) in the list.</summary>
    public void MoveGroup(Guid id, int toIndex) => Mutate(() =>
    {
        var sourceIndex = IndexOfGroup(id);
        if (sourceIndex < 0) return;
        var group = _groups[sourceIndex];
        _groups.RemoveAt(sourceIndex);
        _groups.Insert(Math.Clamp(toIndex, 0, _groups.Count), group);
        ReindexGroups();
        Persist();
    });

    /// <summary>Moves a group up (negative) or down by <paramref name="offset"/> places, stopping at the ends.</summary>
    public void MoveGroupBy(Guid id, int offset) => Mutate(() =>
    {
        if (offset == 0) return;
        var currentIndex = IndexOfGroup(id);
        if (currentIndex < 0) return;
        var targetIndex = Math.Clamp(currentIndex + offset, 0, _groups.Count - 1);
        if (targetIndex == currentIndex) return;
        var group = _groups[currentIndex];
        _groups.RemoveAt(currentIndex);
        _groups.Insert(targetIndex, group);
        ReindexGroups();
        Persist();
    });

    /// <summary>Moves a group to where <paramref name="beforeGroupId"/> is (a drag and drop onto it).</summary>
    public void MoveGroupBefore(Guid id, Guid beforeGroupId) => Mutate(() =>
    {
        if (id == beforeGroupId) return;
        var sourceIndex = IndexOfGroup(id);
        var targetIndex = IndexOfGroup(beforeGroupId);
        if (sourceIndex < 0 || targetIndex < 0) return;
        var group = _groups[sourceIndex];
        _groups.RemoveAt(sourceIndex);
        _groups.Insert(Math.Min(targetIndex, _groups.Count), group);
        ReindexGroups();
        Persist();
    });

    private void ReindexGroups()
    {
        for (var i = 0; i < _groups.Count; i++) _groups[i] = _groups[i] with { SortOrder = i };
    }

    // MARK: - Profile CRUD

    public TerminalProfile CreateProfile(
        string uniqueName,
        Guid groupId,
        TerminalKind kind,
        string? localShell = null,
        string? workingDirectory = null,
        string? startupCommand = null,
        SSHConfig? ssh = null,
        MCPAccessLevel mcpAccess = MCPAccessLevel.InheritPolicy,
        string? colorTag = null) => Mutate(() =>
    {
        if (IndexOfGroup(groupId) < 0) throw new WorkspaceStoreException(new WorkspaceStoreError.GroupNotFound(Key(groupId)));
        var validation = NameValidator.Validate(uniqueName, _profiles);
        if (validation.Error is { } error) throw new WorkspaceStoreException(new WorkspaceStoreError.InvalidName(error));

        var profile = new TerminalProfile
        {
            UniqueName = validation.Name!,
            GroupId = groupId,
            SortOrder = NextProfileOrder(groupId),
            Kind = kind,
            LocalShell = localShell,
            WorkingDirectory = workingDirectory,
            StartupCommand = startupCommand,
            Ssh = ssh,
            McpAccess = mcpAccess,
            ColorTag = colorTag,
        };
        _profiles.Add(profile);
        Persist();
        return profile;
    });

    public void UpdateProfile(TerminalProfile updated) => Mutate(() =>
    {
        var index = IndexOfProfile(updated.Id);
        if (index < 0) throw new WorkspaceStoreException(new WorkspaceStoreError.ProfileNotFound(Key(updated.Id)));
        if (IndexOfGroup(updated.GroupId) < 0) throw new WorkspaceStoreException(new WorkspaceStoreError.GroupNotFound(Key(updated.GroupId)));
        var validation = NameValidator.Validate(updated.UniqueName, _profiles, excludingId: updated.Id);
        if (validation.Error is { } error) throw new WorkspaceStoreException(new WorkspaceStoreError.InvalidName(error));
        _profiles[index] = updated with { UniqueName = validation.Name! };
        Persist();
    });

    /// <summary>Renames and/or moves a terminal (to the end of the new group).</summary>
    public TerminalProfile RenameProfile(Guid id, string? newUniqueName = null, Guid? newGroupId = null) => Mutate(() =>
    {
        var target = ProfileById(id) ?? throw new WorkspaceStoreException(new WorkspaceStoreError.ProfileNotFound(Key(id)));
        if (newUniqueName is not null) target = target with { UniqueName = newUniqueName };
        if (newGroupId is { } groupId && groupId != target.GroupId)
        {
            if (IndexOfGroup(groupId) < 0) throw new WorkspaceStoreException(new WorkspaceStoreError.GroupNotFound(Key(groupId)));
            target = target with { GroupId = groupId, SortOrder = NextProfileOrder(groupId) };
        }
        UpdateProfile(target);
        return ProfileById(id)!;
    });

    public TerminalProfile DuplicateProfile(Guid id) => Mutate(() =>
    {
        var original = ProfileById(id) ?? throw new WorkspaceStoreException(new WorkspaceStoreError.ProfileNotFound(Key(id)));
        var newName = NameValidator.SuggestUniqueName(original.UniqueName, _profiles);
        return CreateProfile(newName, original.GroupId, original.Kind, original.LocalShell, original.WorkingDirectory,
            original.StartupCommand, original.Ssh, original.McpAccess, original.ColorTag);
    });

    public void DeleteProfile(Guid id) => Mutate(() =>
    {
        _profiles.RemoveAll(profile => profile.Id == id);
        Persist();
    });

    /// <summary>
    /// Moves a terminal into <paramref name="toGroupId"/>, before <paramref name="beforeProfileId"/>, or at the end of
    /// the group when no anchor is given or the anchor is not in that group.
    /// </summary>
    public void MoveProfile(Guid id, Guid toGroupId, Guid? beforeProfileId = null) =>
        MoveProfile(id, toGroupId, beforeProfileId, insertAfterAnchor: false);

    /// <summary>
    /// Moves a terminal into <paramref name="toGroupId"/>, right after <paramref name="afterProfileId"/>, or at the end
    /// of the group when the anchor is not in that group.
    /// </summary>
    public void MoveProfileAfter(Guid id, Guid toGroupId, Guid afterProfileId) =>
        MoveProfile(id, toGroupId, afterProfileId, insertAfterAnchor: true);

    private void MoveProfile(Guid id, Guid toGroupId, Guid? anchorProfileId, bool insertAfterAnchor) => Mutate(() =>
    {
        var movingIndex = IndexOfProfile(id);
        if (IndexOfGroup(toGroupId) < 0 || movingIndex < 0) return;

        var moving = _profiles[movingIndex] with { GroupId = toGroupId };
        _profiles[movingIndex] = moving;

        var groupItems = _profiles.Where(profile => profile.GroupId == toGroupId && profile.Id != id)
            .OrderBy(profile => profile.SortOrder).ToList();
        var anchorIndex = anchorProfileId is { } anchorId ? groupItems.FindIndex(profile => profile.Id == anchorId) : -1;
        if (anchorIndex >= 0) groupItems.Insert(insertAfterAnchor ? anchorIndex + 1 : anchorIndex, moving);
        else groupItems.Add(moving);

        for (var order = 0; order < groupItems.Count; order++)
        {
            var index = IndexOfProfile(groupItems[order].Id);
            if (index >= 0) _profiles[index] = _profiles[index] with { GroupId = toGroupId, SortOrder = order };
        }
        Persist();
    });

    /// <summary>Adds an SSH terminal per <c>~/.ssh/config</c> host, using the alias as host and a free name.</summary>
    public IReadOnlyList<TerminalProfile> ImportSSHHosts(IEnumerable<SSHConfigHostEntry> entries, Guid intoGroupId) => Mutate(() =>
    {
        if (IndexOfGroup(intoGroupId) < 0) throw new WorkspaceStoreException(new WorkspaceStoreError.GroupNotFound(Key(intoGroupId)));
        var created = new List<TerminalProfile>();
        foreach (var entry in entries)
        {
            var uniqueName = NameValidator.SuggestUniqueName(entry.Alias, _profiles);
            var ssh = new SSHConfig
            {
                Host = entry.Alias,
                Port = entry.Port ?? 22,
                Username = entry.User,
                IdentityFile = entry.IdentityFile,
                ProxyJump = entry.ProxyJump,
                ExtraArgs = ValueList<string>.Empty,
                UseSSHConfigAlias = true,
            };
            created.Add(CreateProfile(uniqueName, intoGroupId, TerminalKind.Ssh, ssh: ssh));
        }
        return (IReadOnlyList<TerminalProfile>)created;
    });

    // MARK: - Inventory export / import / snapshots

    /// <summary>
    /// Whether <paramref name="candidatePath"/> is <c>workspace.json</c> or <c>mcp-auth.json</c> of this store, in any
    /// spelling Windows accepts (see <see cref="PathIdentity"/>), so an export can never overwrite them.
    /// </summary>
    public bool IsProtectedInternalPath(string candidatePath)
    {
        var directory = Path.GetDirectoryName(StoragePath)!;
        string[] protectedPaths = [StoragePath, Path.Combine(directory, "mcp-auth.json")];
        try
        {
            return protectedPaths.Any(protectedPath =>
                PathIdentity.SameSpelling(candidatePath, protectedPath) || PathIdentity.SameFile(candidatePath, protectedPath));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false; // Not a usable path; writing to it fails on its own.
        }
    }

    /// <summary>The inventory, optionally only the groups named in <paramref name="groupFilter"/> (ignoring case).</summary>
    public WorkspaceInventoryBundle ExportInventory(IEnumerable<string>? groupFilter = null)
    {
        var filter = groupFilter?.Select(name => SwiftText.Lower(SwiftText.Trim(name))).ToHashSet(StringComparer.Ordinal);
        lock (_gate)
        {
            var groups = _groups
                .Where(group => filter is null || filter.Count == 0 || filter.Contains(SwiftText.Lower(group.Name)))
                .Select(group => new ExportedGroupEntry
                {
                    Name = group.Name,
                    IconName = group.IconName,
                    AccentColor = group.AccentColor,
                    IsExpanded = group.IsExpanded,
                    DefaultMCPAccess = group.DefaultMCPAccess,
                    Terminals = ProfilesIn(group.Id).Select(ExportedTerminalEntry.From).ToValueList(),
                });
            return new WorkspaceInventoryBundle { Groups = groups.ToValueList() };
        }
    }

    public WorkspaceInventoryBundle ExportInventoryToFile(string path, IEnumerable<string>? groupFilter = null)
    {
        if (IsProtectedInternalPath(path)) throw new WorkspaceImportException(new WorkspaceImportError.ProtectedFilePath(path));
        var bundle = ExportInventory(groupFilter);
        SecureFileWriter.WriteAtomic(bundle.EncodedJson(), path);
        return bundle;
    }

    public WorkspaceSnapshotSummary SaveSnapshot(string rawName, IEnumerable<string>? groupFilter = null)
    {
        var cleanName = ValidateSnapshotName(rawName);
        var path = SnapshotPath(cleanName);
        var bundle = ExportInventoryToFile(path, groupFilter);
        return new WorkspaceSnapshotSummary(cleanName, path, DateTime.UtcNow, bundle.Groups.Count, bundle.TotalTerminalCount);
    }

    /// <summary>The readable snapshots, newest first. Hidden files and files that do not decode are left out.</summary>
    public IReadOnlyList<WorkspaceSnapshotSummary> ListSnapshots()
    {
        var directory = new DirectoryInfo(SnapshotsDirectory);
        if (!directory.Exists) return [];
        var items = new List<WorkspaceSnapshotSummary>();
        try
        {
            foreach (var file in directory.EnumerateFiles())
            {
                if (file.Name.StartsWith('.') || file.Attributes.HasFlag(FileAttributes.Hidden)) continue;
                if (!file.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var bundle = WorkspaceInventoryBundle.DecodeFlexible(File.ReadAllBytes(file.FullName));
                    items.Add(new WorkspaceSnapshotSummary(Path.GetFileNameWithoutExtension(file.Name), file.FullName,
                        file.LastWriteTimeUtc, bundle.Groups.Count, bundle.TotalTerminalCount));
                }
                catch (Exception e) when (e is WorkspaceImportException or IOException or UnauthorizedAccessException)
                {
                    // Unreadable snapshot: not listed, as on macOS.
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        return items.OrderByDescending(item => item.UpdatedAt).ToArray();
    }

    public (WorkspaceInventoryBundle Bundle, string Path) LoadSnapshotBundle(string rawName)
    {
        var cleanName = ValidateSnapshotName(rawName);
        var path = SnapshotPath(cleanName);
        if (!File.Exists(path)) throw new WorkspaceImportException(new WorkspaceImportError.SnapshotNotFound(cleanName));
        return (WorkspaceInventoryBundle.DecodeFlexible(File.ReadAllBytes(path)), path);
    }

    public void DeleteSnapshot(string rawName)
    {
        var path = SnapshotPath(ValidateSnapshotName(rawName));
        if (File.Exists(path)) File.Delete(path);
    }

    private string SnapshotPath(string cleanName) => Path.Combine(SnapshotsDirectory, $"{cleanName}.json");

    private static readonly char[] WindowsInvalidNameCharacters = ['<', '>', ':', '"', '|', '?', '*'];

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>
    /// A snapshot name without <c>.json</c>: 1–64 characters, not starting with <c>.</c>, no slashes, <c>..</c> or
    /// control characters (as on macOS), and, for Windows file names, none of <c>&lt;&gt;:"|?*</c> (<c>:</c> would
    /// write a named stream) and not a device name such as <c>CON</c> or <c>com1.backup</c>.
    /// </summary>
    public static string ValidateSnapshotName(string rawName)
    {
        var trimmed = SwiftText.Trim(rawName);
        if (SwiftText.Lower(trimmed).EndsWith(".json", StringComparison.Ordinal)) trimmed = SwiftText.Trim(trimmed[..^5]);

        var stem = trimmed.Split('.')[0].TrimEnd(' ');
        var valid = trimmed.Length > 0
            && SwiftText.Count(trimmed) <= 64
            && !trimmed.StartsWith('.')
            && !trimmed.Contains('/')
            && !trimmed.Contains('\\')
            && !trimmed.Contains("..", StringComparison.Ordinal)
            && !SwiftText.ContainsControl(trimmed)
            && trimmed.IndexOfAny(WindowsInvalidNameCharacters) < 0
            && !WindowsReservedNames.Contains(stem);
        return valid ? trimmed : throw new WorkspaceImportException(new WorkspaceImportError.InvalidSnapshotName(rawName));
    }

    /// <summary>
    /// Checks every group, name, shell and SSH option in <paramref name="bundle"/> without changing anything, and
    /// returns the groups cleaned up, with same-named groups (ignoring case) merged in order.
    /// </summary>
    public static IReadOnlyList<ExportedGroupEntry> ValidateInventoryBundle(WorkspaceInventoryBundle bundle)
    {
        if (bundle.Groups.Count == 0) throw new WorkspaceImportException(new WorkspaceImportError.EmptyGroups());

        var normalizedGroups = new List<ExportedGroupEntry>();
        var groupIndexByLowerName = new Dictionary<string, int>(StringComparer.Ordinal);
        var seenTerminalNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rawGroup in bundle.Groups)
        {
            var groupName = SwiftText.Trim(rawGroup.Name);
            if (groupName.Length == 0 || SwiftText.Count(groupName) > 64 || SwiftText.ContainsControl(groupName))
            {
                throw new WorkspaceImportException(new WorkspaceImportError.InvalidGroupName(rawGroup.Name));
            }

            var validatedTerminals = new List<ExportedTerminalEntry>();
            foreach (var rawTerminal in rawGroup.Terminals)
            {
                var validation = NameValidator.Validate(rawTerminal.UniqueName, []);
                if (validation.Error is { } nameError)
                {
                    throw new WorkspaceImportException(new WorkspaceImportError.InvalidTerminalName(nameError.Message));
                }
                var terminal = rawTerminal with { UniqueName = validation.Name! };

                if (!seenTerminalNames.Add(SwiftText.Lower(terminal.UniqueName)))
                {
                    throw new WorkspaceImportException(new WorkspaceImportError.DuplicateTerminalNameInBundle(terminal.UniqueName));
                }
                if (terminal.LocalShell is { } shell && SwiftText.ContainsControl(shell))
                {
                    throw new WorkspaceImportException(new WorkspaceImportError.InvalidShellPath(terminal.UniqueName));
                }
                if (terminal.WorkingDirectory is { } cwd && SwiftText.ContainsControl(cwd))
                {
                    throw new WorkspaceImportException(
                        new WorkspaceImportError.InvalidTerminalName($"{terminal.UniqueName}: invalid workingDirectory"));
                }
                if (terminal.Kind == TerminalKind.Ssh)
                {
                    var ssh = terminal.Ssh ?? throw new WorkspaceImportException(new WorkspaceImportError.MissingSSHConfig(terminal.UniqueName));
                    if (SSHCommandBuilder.ValidateSSHConfig(ssh) is { } sshError)
                    {
                        throw new WorkspaceImportException(new WorkspaceImportError.InvalidSSHConfig(terminal.UniqueName, sshError));
                    }
                }
                validatedTerminals.Add(terminal);
            }

            var lowerGroup = SwiftText.Lower(groupName);
            if (groupIndexByLowerName.TryGetValue(lowerGroup, out var existingIndex))
            {
                var existing = normalizedGroups[existingIndex];
                normalizedGroups[existingIndex] = existing with { Terminals = existing.Terminals.Concat(validatedTerminals).ToValueList() };
            }
            else
            {
                groupIndexByLowerName[lowerGroup] = normalizedGroups.Count;
                normalizedGroups.Add(new ExportedGroupEntry
                {
                    Name = groupName,
                    IconName = SwiftText.Trim(rawGroup.IconName).Length == 0 ? "folder.fill" : rawGroup.IconName,
                    AccentColor = SwiftText.Trim(rawGroup.AccentColor).Length == 0 ? "#5E9EFF" : rawGroup.AccentColor,
                    IsExpanded = rawGroup.IsExpanded,
                    DefaultMCPAccess = rawGroup.DefaultMCPAccess,
                    Terminals = validatedTerminals.ToValueList(),
                });
            }
        }
        return normalizedGroups;
    }

    /// <summary>
    /// Applies an inventory. <see cref="WorkspaceImportMode.MergeUpdate"/> adds and updates (same-named terminals keep
    /// their id), <see cref="WorkspaceImportMode.MergeSkip"/> only adds, <see cref="WorkspaceImportMode.Replace"/>
    /// makes the inventory exactly the bundle (still keeping the ids of same-named groups and terminals).
    /// </summary>
    public WorkspaceImportResult ImportInventory(
        WorkspaceInventoryBundle bundle,
        WorkspaceImportMode mode = WorkspaceImportMode.MergeUpdate,
        bool enforceReadOnlyProtection = false) => Mutate(() =>
    {
        var normalizedGroups = ValidateInventoryBundle(bundle);
        if (enforceReadOnlyProtection) VerifyNoReadOnlyViolation(normalizedGroups, mode);

        var result = mode == WorkspaceImportMode.Replace
            ? ReplaceInventory(normalizedGroups)
            : MergeInventory(normalizedGroups, mode);
        Persist();
        _pendingImports.Add(result);
        return result;
    });

    private WorkspaceImportResult ReplaceInventory(IReadOnlyList<ExportedGroupEntry> normalizedGroups)
    {
        int groupsCreated = 0, groupsUpdated = 0, terminalsCreated = 0, terminalsUpdated = 0;
        var movedProfiles = new List<MovedProfile>();
        var newGroups = new List<TerminalGroup>();
        var newProfiles = new List<TerminalProfile>();

        // First one wins when a hand-edited workspace has two names that differ only in case (macOS traps here).
        var existingGroupsByLower = new Dictionary<string, TerminalGroup>(StringComparer.Ordinal);
        foreach (var group in _groups) existingGroupsByLower.TryAdd(SwiftText.Lower(group.Name), group);
        var existingProfilesByLower = new Dictionary<string, TerminalProfile>(StringComparer.Ordinal);
        foreach (var profile in _profiles) existingProfilesByLower.TryAdd(SwiftText.Lower(profile.UniqueName), profile);

        for (var groupOrder = 0; groupOrder < normalizedGroups.Count; groupOrder++)
        {
            var entry = normalizedGroups[groupOrder];
            Guid groupId;
            if (existingGroupsByLower.TryGetValue(SwiftText.Lower(entry.Name), out var existingGroup))
            {
                groupId = existingGroup.Id;
                groupsUpdated++;
            }
            else
            {
                groupId = Guid.NewGuid();
                groupsCreated++;
            }

            newGroups.Add(new TerminalGroup
            {
                Id = groupId,
                Name = entry.Name,
                IconName = entry.IconName,
                AccentColor = entry.AccentColor,
                SortOrder = groupOrder,
                IsExpanded = entry.IsExpanded,
                DefaultMCPAccess = entry.DefaultMCPAccess,
            });

            for (var profileOrder = 0; profileOrder < entry.Terminals.Count; profileOrder++)
            {
                var terminal = entry.Terminals[profileOrder];
                Guid profileId;
                if (existingProfilesByLower.TryGetValue(SwiftText.Lower(terminal.UniqueName), out var existingProfile))
                {
                    profileId = existingProfile.Id;
                    terminalsUpdated++;
                    if (existingProfile.GroupId != groupId) movedProfiles.Add(new(profileId, existingProfile.GroupId, groupId));
                }
                else
                {
                    profileId = Guid.NewGuid();
                    terminalsCreated++;
                }
                newProfiles.Add(ProfileFrom(terminal, profileId, groupId, profileOrder));
            }
        }

        var keptGroupIds = newGroups.Select(group => group.Id).ToHashSet();
        var keptProfileIds = newProfiles.Select(profile => profile.Id).ToHashSet();
        var groupsRemoved = _groups.Count(group => !keptGroupIds.Contains(group.Id));
        var removedProfileIds = _profiles.Where(profile => !keptProfileIds.Contains(profile.Id)).Select(profile => profile.Id).ToValueList();

        _groups = newGroups;
        _profiles = newProfiles;

        return new WorkspaceImportResult
        {
            Mode = WorkspaceImportMode.Replace,
            GroupsCreated = groupsCreated,
            GroupsUpdated = groupsUpdated,
            GroupsRemoved = groupsRemoved,
            TerminalsCreated = terminalsCreated,
            TerminalsUpdated = terminalsUpdated,
            TerminalsRemoved = removedProfileIds.Count,
            MovedProfiles = movedProfiles.ToValueList(),
            RemovedProfileIds = removedProfileIds,
        };
    }

    private WorkspaceImportResult MergeInventory(IReadOnlyList<ExportedGroupEntry> normalizedGroups, WorkspaceImportMode mode)
    {
        int groupsCreated = 0, groupsUpdated = 0, terminalsCreated = 0, terminalsUpdated = 0, terminalsSkipped = 0;
        var movedProfiles = new List<MovedProfile>();

        foreach (var entry in normalizedGroups)
        {
            var lowerName = SwiftText.Lower(entry.Name);
            var groupIndex = _groups.FindIndex(group => SwiftText.Lower(group.Name) == lowerName);
            Guid targetGroupId;
            if (groupIndex >= 0)
            {
                targetGroupId = _groups[groupIndex].Id;
                if (mode == WorkspaceImportMode.MergeUpdate)
                {
                    _groups[groupIndex] = _groups[groupIndex] with
                    {
                        IconName = entry.IconName,
                        AccentColor = entry.AccentColor,
                        IsExpanded = entry.IsExpanded,
                        DefaultMCPAccess = entry.DefaultMCPAccess,
                    };
                    groupsUpdated++;
                }
            }
            else
            {
                var created = new TerminalGroup
                {
                    Name = entry.Name,
                    IconName = entry.IconName,
                    AccentColor = entry.AccentColor,
                    SortOrder = _groups.Select(group => group.SortOrder).DefaultIfEmpty(-1).Max() + 1,
                    IsExpanded = entry.IsExpanded,
                    DefaultMCPAccess = entry.DefaultMCPAccess,
                };
                _groups.Add(created);
                targetGroupId = created.Id;
                groupsCreated++;
            }

            foreach (var terminal in entry.Terminals)
            {
                var lowerTerminal = SwiftText.Lower(terminal.UniqueName);
                var profileIndex = _profiles.FindIndex(profile => SwiftText.Lower(profile.UniqueName) == lowerTerminal);
                if (profileIndex < 0)
                {
                    _profiles.Add(ProfileFrom(terminal, Guid.NewGuid(), targetGroupId, NextProfileOrder(targetGroupId)));
                    terminalsCreated++;
                    continue;
                }
                if (mode == WorkspaceImportMode.MergeSkip)
                {
                    terminalsSkipped++;
                    continue;
                }

                var existing = _profiles[profileIndex];
                _profiles[profileIndex] = ProfileFrom(terminal, existing.Id, existing.GroupId, existing.SortOrder);
                if (existing.GroupId != targetGroupId)
                {
                    // As on macOS, the order is taken after the profile joins the group, so its old order counts too.
                    _profiles[profileIndex] = _profiles[profileIndex] with { GroupId = targetGroupId };
                    _profiles[profileIndex] = _profiles[profileIndex] with { SortOrder = NextProfileOrder(targetGroupId) };
                    movedProfiles.Add(new(existing.Id, existing.GroupId, targetGroupId));
                }
                terminalsUpdated++;
            }
        }
        ReindexGroups();

        return new WorkspaceImportResult
        {
            Mode = mode,
            GroupsCreated = groupsCreated,
            GroupsUpdated = groupsUpdated,
            TerminalsCreated = terminalsCreated,
            TerminalsUpdated = terminalsUpdated,
            TerminalsSkipped = terminalsSkipped,
            MovedProfiles = movedProfiles.ToValueList(),
        };
    }

    private static TerminalProfile ProfileFrom(ExportedTerminalEntry terminal, Guid id, Guid groupId, int sortOrder) => new()
    {
        Id = id,
        UniqueName = terminal.UniqueName,
        GroupId = groupId,
        SortOrder = sortOrder,
        Kind = terminal.Kind,
        LocalShell = terminal.LocalShell,
        WorkingDirectory = terminal.WorkingDirectory,
        StartupCommand = terminal.StartupCommand,
        Ssh = terminal.Ssh,
        McpAccess = terminal.McpAccess,
        ColorTag = terminal.ColorTag,
    };

    /// <summary>
    /// Resets the inventory to <c>Local</c> (with <c>local-main</c>) and an empty <c>SSH</c> group, first saving a
    /// <c>before-reset-…</c> snapshot when there is something else to keep.
    /// </summary>
    public (WorkspaceImportResult Result, string? BackupSnapshotName) ResetInventoryToDefaults(
        bool saveBackupSnapshot = true,
        bool enforceReadOnlyProtection = false) => Mutate(() =>
    {
        if (enforceReadOnlyProtection && HasReadOnlyItem())
        {
            throw new WorkspaceImportException(new WorkspaceImportError.ReadOnlyConflict(L10n.Tr("risk.read_only")));
        }

        string? backupName = null;
        var isAlreadyDefault = _groups.Count == 2
            && _groups[0].Name == "Local" && _groups[1].Name == "SSH"
            && _profiles.Count == 1
            && _profiles[0].UniqueName == "local-main"
            && _profiles[0].Kind == TerminalKind.Local;

        if (saveBackupSnapshot && !isAlreadyDefault && (_groups.Count > 0 || _profiles.Count > 0))
        {
            var candidateName = $"before-reset-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}";
            try
            {
                backupName = SaveSnapshot(candidateName).Name;
            }
            catch (Exception e) when (e is WorkspaceImportException or IOException or UnauthorizedAccessException)
            {
                // As on macOS, a failed backup does not stop the reset.
            }
        }

        var defaultBundle = new WorkspaceInventoryBundle
        {
            Groups =
            [
                new ExportedGroupEntry
                {
                    Name = "Local",
                    IconName = "laptopcomputer",
                    AccentColor = "#34D399",
                    Terminals = [new ExportedTerminalEntry { UniqueName = "local-main", Kind = TerminalKind.Local }],
                },
                new ExportedGroupEntry { Name = "SSH", IconName = "server.rack", AccentColor = "#5E9EFF" },
            ],
        };
        return (ImportInventory(defaultBundle, WorkspaceImportMode.Replace), backupName);
    });

    private bool HasReadOnlyItem() =>
        _profiles.Any(profile => EffectiveMCPAccess(profile) == MCPAccessLevel.ReadOnly)
        || _groups.Any(group => group.DefaultMCPAccess == MCPAccessLevel.ReadOnly);

    private void VerifyNoReadOnlyViolation(IReadOnlyList<ExportedGroupEntry> normalizedGroups, WorkspaceImportMode mode)
    {
        var conflict = new WorkspaceImportException(new WorkspaceImportError.ReadOnlyConflict(L10n.Tr("risk.read_only")));
        if (mode == WorkspaceImportMode.Replace && HasReadOnlyItem()) throw conflict;

        foreach (var entry in normalizedGroups)
        {
            if (GroupNamed(entry.Name) is { DefaultMCPAccess: MCPAccessLevel.ReadOnly })
            {
                if (mode == WorkspaceImportMode.MergeUpdate && entry.DefaultMCPAccess != MCPAccessLevel.ReadOnly) throw conflict;
                if (entry.Terminals.Count > 0) throw conflict;
            }
            if (mode != WorkspaceImportMode.MergeUpdate) continue;
            foreach (var terminal in entry.Terminals)
            {
                if (ProfileNamed(terminal.UniqueName) is { } existing && EffectiveMCPAccess(existing) == MCPAccessLevel.ReadOnly)
                {
                    throw conflict;
                }
            }
        }
    }
}
