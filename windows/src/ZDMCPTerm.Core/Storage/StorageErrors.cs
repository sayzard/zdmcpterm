using ZDMCPTerm.Core.Localization;

namespace ZDMCPTerm.Core.Storage;

/// <summary>Why a terminal name was refused. <see cref="Message"/> is localized when read.</summary>
public abstract record NameValidationError
{
    private NameValidationError() { }

    public sealed record Empty : NameValidationError;
    public sealed record TooLong(int MaxLength) : NameValidationError;
    public sealed record InvalidCharacters : NameValidationError;
    public sealed record Duplicate(string ExistingName) : NameValidationError;

    public string Message => this switch
    {
        Empty => L10n.Tr("err.name.empty"),
        TooLong tooLong => L10n.Tr("err.name.too_long", tooLong.MaxLength),
        InvalidCharacters => L10n.Tr("err.name.invalid_chars"),
        Duplicate duplicate => L10n.Tr("err.name.duplicate", duplicate.ExistingName),
        _ => throw new InvalidOperationException(),
    };
}

public abstract record WorkspaceStoreError
{
    private WorkspaceStoreError() { }

    public sealed record InvalidName(NameValidationError Reason) : WorkspaceStoreError;
    public sealed record GroupNotFound(string Key) : WorkspaceStoreError;
    public sealed record ProfileNotFound(string Key) : WorkspaceStoreError;
    public sealed record EmptyGroupName : WorkspaceStoreError;
    public sealed record DuplicateGroupName(string Name) : WorkspaceStoreError;
    public sealed record CannotDeleteLastGroup : WorkspaceStoreError;

    public string Message => this switch
    {
        InvalidName invalid => invalid.Reason.Message,
        GroupNotFound notFound => L10n.Tr("err.store.group_not_found", notFound.Key),
        ProfileNotFound notFound => L10n.Tr("err.store.profile_not_found", notFound.Key),
        EmptyGroupName => L10n.Tr("err.store.empty_group_name"),
        DuplicateGroupName duplicate => L10n.Tr("err.store.duplicate_group_name", duplicate.Name),
        CannotDeleteLastGroup => L10n.Tr("err.store.cannot_delete_last_group"),
        _ => throw new InvalidOperationException(),
    };
}

public abstract record WorkspaceImportError
{
    private WorkspaceImportError() { }

    public sealed record InvalidJSONFormat(string Detail) : WorkspaceImportError;
    public sealed record EmptyGroups : WorkspaceImportError;
    public sealed record InvalidGroupName(string Name) : WorkspaceImportError;
    public sealed record DuplicateTerminalNameInBundle(string Name) : WorkspaceImportError;
    public sealed record InvalidTerminalName(string Detail) : WorkspaceImportError;
    public sealed record MissingSSHConfig(string Name) : WorkspaceImportError;
    public sealed record InvalidSSHConfig(string Name, string Reason) : WorkspaceImportError;
    public sealed record InvalidShellPath(string Name) : WorkspaceImportError;
    public sealed record InvalidSnapshotName(string Name) : WorkspaceImportError;
    public sealed record SnapshotNotFound(string Name) : WorkspaceImportError;
    public sealed record ProtectedFilePath(string Path) : WorkspaceImportError;
    public sealed record ReadOnlyConflict(string Target) : WorkspaceImportError;

    public string Message => this switch
    {
        InvalidJSONFormat invalid => L10n.Tr("err.backup.invalid_json", invalid.Detail),
        EmptyGroups => L10n.Tr("err.backup.empty_groups"),
        InvalidGroupName invalid => L10n.Tr("err.backup.invalid_group", invalid.Name),
        DuplicateTerminalNameInBundle duplicate => L10n.Tr("err.backup.duplicate_terminal", duplicate.Name),
        InvalidTerminalName invalid => invalid.Detail,
        MissingSSHConfig missing => L10n.Tr("err.backup.missing_ssh", missing.Name),
        InvalidSSHConfig invalid => $"{invalid.Name}: {invalid.Reason}",
        InvalidShellPath invalid => L10n.Tr("err.backup.invalid_shell", invalid.Name),
        InvalidSnapshotName invalid => L10n.Tr("err.backup.invalid_snapshot_name", invalid.Name),
        SnapshotNotFound notFound => L10n.Tr("err.backup.snapshot_not_found", notFound.Name),
        ProtectedFilePath protectedPath => L10n.Tr("err.backup.protected_path", protectedPath.Path),
        ReadOnlyConflict conflict => $"MCP_ACCESS_DENIED: {conflict.Target}",
        _ => throw new InvalidOperationException(),
    };
}

public sealed class WorkspaceStoreException(WorkspaceStoreError error) : Exception
{
    public WorkspaceStoreError Error { get; } = error;
    public override string Message => Error.Message;
}

public sealed class WorkspaceImportException(WorkspaceImportError error) : Exception
{
    public WorkspaceImportError Error { get; } = error;
    public override string Message => Error.Message;
}
