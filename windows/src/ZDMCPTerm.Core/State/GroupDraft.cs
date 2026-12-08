using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Storage;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.State;

/// <summary>
/// The fields of the group editor (macOS <c>GroupEditorSheet</c>) and what saving them does. A new group starts as
/// <c>server.rack</c>, <c>#5E9EFF</c>, inheriting the policy. Saving an edit applies the fields to the group as it
/// is now, so its order and whether it is expanded are kept.
/// </summary>
public sealed class GroupDraft
{
    private GroupDraft(Guid? existingId) => ExistingId = existingId;

    public Guid? ExistingId { get; }

    public bool IsNew => ExistingId is null;

    public string Name { get; set; } = "";
    public string IconName { get; set; } = "server.rack";
    public string AccentColor { get; set; } = "#5E9EFF";
    public MCPAccessLevel DefaultMCPAccess { get; set; } = MCPAccessLevel.InheritPolicy;

    public static GroupDraft ForNew() => new(null);

    public static GroupDraft ForEdit(TerminalGroup group) => new(group.Id)
    {
        Name = group.Name,
        IconName = group.IconName,
        AccentColor = group.AccentColor,
        DefaultMCPAccess = group.DefaultMCPAccess,
    };

    public bool CanSubmit => SwiftText.Trim(Name).Length > 0;

    /// <returns>Why the store refused it, for the editor to show (also when the group was deleted meanwhile); null when saved.</returns>
    public string? Save(WorkspaceStore store)
    {
        try
        {
            if (ExistingId is { } id)
            {
                var current = store.GroupById(id)
                    ?? throw new WorkspaceStoreException(new WorkspaceStoreError.GroupNotFound(SwiftText.UuidString(id)));
                store.UpdateGroup(current with { Name = Name, IconName = IconName, AccentColor = AccentColor, DefaultMCPAccess = DefaultMCPAccess });
            }
            else
            {
                store.CreateGroup(Name, IconName, AccentColor, DefaultMCPAccess);
            }
            return null;
        }
        catch (WorkspaceStoreException error)
        {
            return error.Message;
        }
    }
}
