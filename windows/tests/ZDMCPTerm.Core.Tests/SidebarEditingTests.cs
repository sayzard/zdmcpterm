using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;
using ZDMCPTerm.Core.Storage;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// The sidebar's search (macOS <c>SidebarView</c>) and the terminal and group editors' drafts (macOS
/// <c>ProfileEditorSheet</c>, <c>GroupEditorSheet</c>), over a store; the coordinator's part is in
/// <see cref="AppCoordinatorTests"/>. The macOS views have no tests; these pin what their code does.
/// </summary>
[Collection(nameof(LanguageCollection))]
public sealed class SidebarEditingTests : IDisposable
{
    private readonly AppLanguage _previousLanguage = L10n.Language;
    private readonly TempDirectory _temp = new();

    public SidebarEditingTests() => L10n.SetLanguage(AppLanguage.English);

    public void Dispose()
    {
        _temp.Dispose();
        L10n.SetLanguage(_previousLanguage);
    }

    /// <summary>The default groups: Local (local-main) and SSH (empty).</summary>
    private WorkspaceStore NewStore() => new(_temp.NewStorePath(), seedDefaultsIfEmpty: true);

    private static SSHConfig Ssh(string host) => new() { Host = host, Port = 22 };

    // ---- Search ----

    [Fact]
    public void EmptySearchShowsEverything()
    {
        var store = NewStore();
        Assert.Equal(store.Groups, SidebarFilter.Groups(store, "  \n"));
        var local = store.GroupNamed("Local")!;
        Assert.Equal(store.ProfilesIn(local.Id), SidebarFilter.Profiles(store, local, ""));
    }

    [Fact]
    public void SearchMatchesNameSubtitleAndHostIgnoringCase()
    {
        var store = NewStore();
        var ssh = store.GroupNamed("SSH")!;
        store.CreateProfile("web", ssh.Id, TerminalKind.Ssh, ssh: Ssh("Prod.Example.com") with { Username = "deploy" });
        store.CreateProfile("db", ssh.Id, TerminalKind.Ssh, ssh: Ssh("10.0.0.5"));

        Assert.Equal(["web"], SidebarFilter.Profiles(store, ssh, " PROD ").Select(profile => profile.UniqueName));
        Assert.Equal(["web"], SidebarFilter.Profiles(store, ssh, "deploy@").Select(profile => profile.UniqueName));
        Assert.Equal(["db"], SidebarFilter.Profiles(store, ssh, "DB").Select(profile => profile.UniqueName));
        Assert.Equal(["SSH"], SidebarFilter.Groups(store, "10.0").Select(group => group.Name));
        Assert.Empty(SidebarFilter.Groups(store, "nothing-like-this"));
    }

    [Fact]
    public void AGroupNameMatchShowsAllItsTerminals()
    {
        var store = NewStore();
        var ssh = store.GroupNamed("SSH")!;
        store.CreateProfile("web", ssh.Id, TerminalKind.Ssh, ssh: Ssh("a.example"));
        store.CreateProfile("db", ssh.Id, TerminalKind.Ssh, ssh: Ssh("b.example"));

        Assert.Equal(["SSH"], SidebarFilter.Groups(store, "ss").Select(group => group.Name));
        Assert.Equal(["web", "db"], SidebarFilter.Profiles(store, ssh, "ss").Select(profile => profile.UniqueName));
    }

    [Fact]
    public void SearchMatchesWholeCharactersOnly()
    {
        var store = NewStore();
        var local = store.GroupNamed("Local")!;
        // "e" followed by a combining acute accent is one character, which does not contain "e".
        store.CreateProfile("cafe\u0301", local.Id, TerminalKind.Local);
        store.CreateProfile("한글터미널", local.Id, TerminalKind.Local);

        Assert.DoesNotContain(SidebarFilter.Profiles(store, local, "cafe"), profile => profile.UniqueName == "cafe\u0301");
        Assert.Equal(["한글터미널"], SidebarFilter.Profiles(store, local, "글터").Select(profile => profile.UniqueName));
    }

    [Fact]
    public void TheTopHalfOfARowDropsBeforeItAndTheBottomHalfAfter()
    {
        Assert.Equal(RowDropEdge.Top, SidebarDrop.Edge(0, 40));
        Assert.Equal(RowDropEdge.Top, SidebarDrop.Edge(19.9, 40));
        Assert.Equal(RowDropEdge.Bottom, SidebarDrop.Edge(20, 40));
        Assert.Equal(RowDropEdge.Bottom, SidebarDrop.Edge(39, 40));
        Assert.Equal(RowDropEdge.Top, SidebarDrop.Edge(30, 0));
    }

    // ---- Terminal editor ----

    [Fact]
    public void ANewTerminalInAnSSHGroupIsSSH()
    {
        var store = NewStore();
        var ssh = store.GroupNamed("SSH")!;
        var local = store.GroupNamed("Local")!;

        var bySshName = ProfileDraft.ForNew(store, ssh.Id);
        Assert.Equal(TerminalKind.Ssh, bySshName.Kind);
        Assert.Equal("ssh-server", bySshName.UniqueName);

        var servers = store.CreateGroup("Servers");
        store.CreateProfile("ssh-server", servers.Id, TerminalKind.Ssh, ssh: Ssh("a.example"));
        var byMembers = ProfileDraft.ForNew(store, servers.Id);
        Assert.Equal(TerminalKind.Ssh, byMembers.Kind);
        Assert.Equal("ssh-server-2", byMembers.UniqueName);

        var plain = ProfileDraft.ForNew(store, local.Id);
        Assert.Equal(TerminalKind.Local, plain.Kind);
        Assert.Equal("local-shell", plain.UniqueName);
        Assert.Equal("", plain.LocalShell);
        Assert.True(plain.OpenAfterSave);

        var empty = store.CreateGroup("Empty");
        Assert.Equal(TerminalKind.Local, ProfileDraft.ForNew(store, empty.Id).Kind);
        Assert.Equal(local.Id, ProfileDraft.ForNew(store, null).GroupId);
    }

    [Fact]
    public void CreatingTrimsFieldsAndParsesThePortAsSwiftDoes()
    {
        var store = NewStore();
        var draft = ProfileDraft.ForNew(store, store.GroupNamed("SSH")!.Id);
        draft.UniqueName = "  prod  ";
        draft.SshHost = "  host.example \n";
        draft.SshPort = "2222";
        draft.SshUsername = "  ";
        draft.SshIdentityFile = " C:\\keys\\id_ed25519 ";
        draft.SshExtraArgs = "  -o\tServerAliveInterval=30\n-A  ";
        draft.StartupCommand = "   ";
        draft.LocalShell = "pwsh.exe";
        draft.McpAccess = MCPAccessLevel.ReadOnly;

        var saved = draft.SaveTo(store);

        Assert.Equal("prod", saved.UniqueName);
        Assert.Null(saved.LocalShell);
        Assert.Null(saved.StartupCommand);
        Assert.Equal(MCPAccessLevel.ReadOnly, saved.McpAccess);
        var ssh = Assert.IsType<SSHConfig>(saved.Ssh);
        Assert.Equal("host.example", ssh.Host);
        Assert.Equal(2222, ssh.Port);
        Assert.Null(ssh.Username);
        Assert.Equal("C:\\keys\\id_ed25519", ssh.IdentityFile);
        Assert.Equal(["-o", "ServerAliveInterval=30", "-A"], ssh.ExtraArgs);

        Assert.Equal(22, ProfileDraft.Port(""));
        Assert.Equal(22, ProfileDraft.Port(" 22"));
        Assert.Equal(22, ProfileDraft.Port("22a"));
        Assert.Equal(22, ProfileDraft.Port("+"));
        Assert.Equal(22, ProfileDraft.Port("99999999999"));
        Assert.Equal(2200, ProfileDraft.Port("+2200"));
        Assert.Equal(-1, ProfileDraft.Port("-1"));
    }

    [Fact]
    public void ALocalTerminalKeepsAnEmptyShellEmpty()
    {
        var store = NewStore();
        var draft = ProfileDraft.ForNew(store, store.GroupNamed("Local")!.Id);
        draft.SshHost = "ignored.example";
        var saved = draft.SaveTo(store);
        Assert.Null(saved.LocalShell);
        Assert.Null(saved.Ssh);
        Assert.Equal("", ProfileDraft.ForEdit(saved).LocalShell);
    }

    [Fact]
    public void ExtraArgumentsSplitAtUnicodeWhiteSpace()
    {
        Assert.Equal(["a", "b", "c", "d"], SwiftText.SplitWhitespace("a\u3000b\u00A0c\r\nd"));
        Assert.Empty(SwiftText.SplitWhitespace(" \t\n"));
        // A combining mark after a space joins it into one white space character, as in Swift.
        Assert.Equal(["a", "b"], SwiftText.SplitWhitespace("a \u0301b"));
    }

    [Fact]
    public void NameErrorsAndSubmitting()
    {
        var store = NewStore();
        var draft = ProfileDraft.ForNew(store, store.GroupNamed("SSH")!.Id);
        Assert.Null(draft.NameError(store));
        Assert.False(draft.CanSubmit(store));
        draft.SshHost = "  ";
        Assert.False(draft.CanSubmit(store));
        draft.SshHost = "a.example";
        Assert.True(draft.CanSubmit(store));

        draft.UniqueName = "LOCAL-MAIN";
        Assert.Equal("The name 'local-main' is already in use. Choose a unique name.", draft.NameError(store));
        Assert.False(draft.CanSubmit(store));

        // Editing keeps its own name.
        var edit = ProfileDraft.ForEdit(store.ProfileNamed("local-main")!);
        edit.UniqueName = "Local-Main";
        Assert.Null(edit.NameError(store));
        Assert.True(edit.CanSubmit(store));
    }

    [Fact]
    public void EditingRoundTripsAndKeepsWhatTheEditorDoesNotShow()
    {
        var store = NewStore();
        var ssh = store.GroupNamed("SSH")!;
        var original = store.CreateProfile("web", ssh.Id, TerminalKind.Ssh,
            ssh: new SSHConfig { Host = "a.example", Port = 2200, Username = "me", ExtraArgs = ["-A", "-v"], UseSSHConfigAlias = true },
            colorTag: "red");
        store.CreateProfile("db", ssh.Id, TerminalKind.Ssh, ssh: Ssh("b.example"));

        var draft = ProfileDraft.ForEdit(original);
        Assert.Equal("2200", draft.SshPort);
        Assert.Equal("-A -v", draft.SshExtraArgs);
        Assert.True(draft.UseSSHConfigAlias);
        Assert.False(draft.IsNew);

        // Moved meanwhile (as by a drag in the sidebar or an MCP call).
        store.MoveProfile(original.Id, ssh.Id);
        var order = store.ProfileById(original.Id)!.SortOrder;

        draft.UniqueName = "web-2";
        var saved = draft.SaveTo(store);
        Assert.Equal("web-2", saved.UniqueName);
        Assert.Equal(order, saved.SortOrder);
        Assert.Equal("red", saved.ColorTag);
        Assert.Equal(original.Ssh, saved.Ssh);

        draft.Kind = TerminalKind.Local;
        Assert.Null(draft.SaveTo(store).Ssh);
    }

    [Fact]
    public void SavingAnEditAfterTheTerminalOrItsGroupWentThrowsAStoreError()
    {
        var store = NewStore();
        var servers = store.CreateGroup("Servers");
        var profile = store.CreateProfile("web", servers.Id, TerminalKind.Local);
        var draft = ProfileDraft.ForEdit(profile);

        store.DeleteGroup(servers.Id, moveProfilesTo: store.GroupNamed("Local")!.Id);
        var groupGone = Assert.Throws<WorkspaceStoreException>(() => draft.SaveTo(store));
        Assert.Equal($"Group not found: {SwiftText.UuidString(servers.Id)}", groupGone.Message);

        store.DeleteProfile(profile.Id);
        var profileGone = Assert.Throws<WorkspaceStoreException>(() => draft.SaveTo(store));
        Assert.Equal($"Terminal not found: {SwiftText.UuidString(profile.Id)}", profileGone.Message);
        Assert.Null(store.ProfileById(profile.Id));
    }

    // ---- Group editor ----

    [Fact]
    public void ANewGroupHasTheMacDefaults()
    {
        var store = NewStore();
        var draft = GroupDraft.ForNew();
        Assert.False(draft.CanSubmit);
        draft.Name = "  Servers ";
        Assert.True(draft.CanSubmit);
        Assert.Null(draft.Save(store));

        var group = store.GroupNamed("Servers")!;
        Assert.Equal("server.rack", group.IconName);
        Assert.Equal("#5E9EFF", group.AccentColor);
        Assert.Equal(MCPAccessLevel.InheritPolicy, group.DefaultMCPAccess);

        var duplicate = GroupDraft.ForNew();
        duplicate.Name = "servers";
        Assert.NotNull(duplicate.Save(store));
        Assert.Equal(3, store.Groups.Count);
    }

    [Fact]
    public void EditingAGroupKeepsItsPlaceAndExpansion()
    {
        var store = NewStore();
        var ssh = store.GroupNamed("SSH")!;
        var draft = GroupDraft.ForEdit(ssh);
        Assert.Equal("server.rack", draft.IconName);

        store.ToggleGroupExpanded(ssh.Id);
        store.MoveGroup(ssh.Id, 0);
        draft.Name = "Remote";
        draft.IconName = "globe";
        draft.DefaultMCPAccess = MCPAccessLevel.AlwaysAsk;
        Assert.Null(draft.Save(store));

        var saved = store.GroupById(ssh.Id)!;
        Assert.Equal("Remote", saved.Name);
        Assert.Equal("globe", saved.IconName);
        Assert.Equal(MCPAccessLevel.AlwaysAsk, saved.DefaultMCPAccess);
        Assert.False(saved.IsExpanded);
        Assert.Equal(ssh.Id, store.Groups[0].Id);
    }

    [Fact]
    public void SavingAGroupThatWentReturnsAMessage()
    {
        var store = NewStore();
        var servers = store.CreateGroup("Servers");
        var draft = GroupDraft.ForEdit(servers);
        store.DeleteGroup(servers.Id);
        draft.Name = "Renamed";
        Assert.Equal($"Group not found: {SwiftText.UuidString(servers.Id)}", draft.Save(store));
        Assert.Null(store.GroupNamed("Renamed"));
    }
}
