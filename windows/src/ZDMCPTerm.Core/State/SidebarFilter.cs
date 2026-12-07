using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Storage;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.State;

/// <summary>
/// What the sidebar shows for its search text (macOS <c>SidebarView</c>'s <c>filteredGroups</c> and
/// <c>filteredProfiles</c>): with no text, every group and terminal; otherwise the groups whose name matches, with all
/// their terminals, and the groups with a terminal whose name, subtitle or SSH host matches, with those terminals.
/// Matching is Swift's: trimmed, lower-cased, and contained as whole characters.
/// </summary>
public static class SidebarFilter
{
    public static IReadOnlyList<TerminalGroup> Groups(WorkspaceStore store, string searchText)
    {
        var query = Query(searchText);
        if (query.Length == 0) return store.Groups;
        return [.. store.Groups.Where(group => Matches(group.Name, query) || ProfilesFor(store, group, query).Count > 0)];
    }

    public static IReadOnlyList<TerminalProfile> Profiles(WorkspaceStore store, TerminalGroup group, string searchText) =>
        ProfilesFor(store, group, Query(searchText));

    private static IReadOnlyList<TerminalProfile> ProfilesFor(WorkspaceStore store, TerminalGroup group, string query)
    {
        var all = store.ProfilesIn(group.Id);
        if (query.Length == 0 || Matches(group.Name, query)) return all;
        return [.. all.Where(profile =>
            Matches(profile.UniqueName, query)
            || Matches(profile.Subtitle, query)
            || (profile.Ssh is { } ssh && Matches(ssh.Host, query)))];
    }

    private static string Query(string searchText) => SwiftText.Lower(SwiftText.Trim(searchText));

    private static bool Matches(string text, string query) => SwiftText.ContainsCharacters(SwiftText.Lower(text), query);
}
