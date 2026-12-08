using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using ZDMCPTerm.App.Mcp;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.State;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.App.Workspace;

/// <summary>
/// A new terminal or one being edited (macOS <c>ProfileEditorSheet</c>, 540×610; 660 high here): its name, group and kind, the
/// local shell or the SSH destination, the startup command and the MCP access. The fields write to a
/// <see cref="ProfileDraft"/>, which <see cref="AppCoordinator.SaveProfile"/> saves; a refusal is shown above the
/// buttons and the editor stays open.
/// </summary>
/// <remarks>
/// An empty shell means the default one, which the placeholder names (docs/WINDOWS_PORT.ko.md). Automation ids are
/// <c>profile-&lt;field&gt;</c>.
/// </remarks>
internal sealed class ProfileEditor : Window
{
    private readonly AppCoordinator _coordinator;
    private readonly ProfileDraft _draft;
    private readonly TextBlock _nameHint = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, -6, 0, 10) };
    private readonly StackPanel _local = new();
    private readonly StackPanel _ssh = new();
    private readonly StackPanel _direct = new();
    private readonly TextBlock _hostLabel = new() { FontWeight = FontWeights.SemiBold, FontSize = 11 };
    private readonly TextBlock _hostHint = new() { Foreground = Brushes.Gray, Margin = new Thickness(6, 3, 6, 3), IsHitTestVisible = false, FontFamily = McpLook.Mono };
    private readonly TextBox _host = new() { FontFamily = McpLook.Mono, Padding = new Thickness(3, 2, 3, 2) };
    private readonly GroupBox _localSection;
    private readonly GroupBox _sshSection;
    private readonly TextBlock _startupHint;
    private readonly TextBlock _error = new();
    private readonly Button _save;

    public ProfileEditor(AppCoordinator coordinator, ProfileDraft draft)
    {
        _coordinator = coordinator;
        _draft = draft;
        var title = L10n.Tr(draft.IsNew ? "profile.new_title" : "profile.edit_title");
        Title = title;
        Width = 540;
        Height = 660;
        MinWidth = 440;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        EditorForm.WithoutMinimize(this);
        AutomationProperties.SetAutomationId(this, "profile-editor");
        var store = coordinator.Store;

        // ---- General ----
        var general = new StackPanel();
        var name = EditorForm.Field(general, L10n.Tr("profile.unique_name"), L10n.Tr("profile.unique_name.placeholder"), "profile-name");
        name.Text = draft.UniqueName;
        name.TextChanged += (_, _) => Changed(() => draft.UniqueName = name.Text);
        AutomationProperties.SetAutomationId(_nameHint, "profile-name-hint");
        general.Children.Add(_nameHint);

        var group = new ComboBox { MinWidth = 200 };
        AutomationProperties.SetAutomationId(group, "profile-group");
        foreach (var each in store.Groups)
        {
            var label = new StackPanel { Orientation = Orientation.Horizontal };
            label.Children.Add(new TextBlock { Text = GroupIcons.Glyph(each.IconName), FontFamily = McpLook.Icons, Foreground = Palette.FromHex(each.AccentColor), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
            label.Children.Add(new TextBlock { Text = each.Name });
            var item = new ComboBoxItem { Content = label, Tag = each.Id };
            AutomationProperties.SetAutomationId(item, $"profile-group-{each.Name.Replace(' ', '-')}");
            AutomationProperties.SetName(item, each.Name);
            group.Items.Add(item);
            if (each.Id == draft.GroupId) group.SelectedItem = item;
        }
        group.SelectionChanged += (_, _) =>
        {
            if (group.SelectedItem is ComboBoxItem { Tag: Guid id }) Changed(() => draft.GroupId = id);
        };
        var local = Kind(TerminalKind.Local, "profile-kind-local");
        var ssh = Kind(TerminalKind.Ssh, "profile-kind-ssh");
        var kinds = new StackPanel { Orientation = Orientation.Horizontal };
        kinds.Children.Add(local);
        kinds.Children.Add(ssh);
        var pickers = new Grid();
        pickers.ColumnDefinitions.Add(new ColumnDefinition());
        pickers.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var groupColumn = new StackPanel { Margin = new Thickness(0, 0, 12, 0) };
        groupColumn.Children.Add(EditorForm.Label(L10n.Tr("profile.group")));
        groupColumn.Children.Add(group);
        var kindColumn = new StackPanel();
        kindColumn.Children.Add(EditorForm.Label(L10n.Tr("profile.kind")));
        kindColumn.Children.Add(kinds);
        Grid.SetColumn(kindColumn, 1);
        pickers.Children.Add(groupColumn);
        pickers.Children.Add(kindColumn);
        general.Children.Add(pickers);

        // ---- Local ----
        var shell = EditorForm.Field(_local, L10n.Tr("profile.shell_path"), DefaultShell.Path(), "profile-shell");
        shell.Text = draft.LocalShell;
        shell.TextChanged += (_, _) => Changed(() => draft.LocalShell = shell.Text);
        var directory = EditorForm.Field(_local, L10n.Tr("profile.working_dir"), L10n.Tr("profile.working_dir.placeholder"), "profile-workdir", optional: true);
        directory.Text = draft.WorkingDirectory;
        directory.TextChanged += (_, _) => Changed(() => draft.WorkingDirectory = directory.Text);
        _localSection = EditorForm.Section(L10n.Tr("profile.section.local"), _local);

        // ---- SSH ----
        var alias = new CheckBox { Content = L10n.Tr("profile.use_ssh_alias"), IsChecked = draft.UseSSHConfigAlias, Margin = new Thickness(0, 0, 0, 10) };
        AutomationProperties.SetAutomationId(alias, "profile-ssh-alias");
        // Checked and Unchecked, not Click: UI Automation's toggle raises no click.
        alias.Checked += (_, _) => Changed(() => draft.UseSSHConfigAlias = true);
        alias.Unchecked += (_, _) => Changed(() => draft.UseSSHConfigAlias = false);
        _ssh.Children.Add(alias);
        _ssh.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4), Children = { _hostLabel } });
        AutomationProperties.SetAutomationId(_host, "profile-ssh-host");
        _host.Text = draft.SshHost;
        _host.TextChanged += (_, _) =>
        {
            _hostHint.Visibility = _host.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Changed(() => draft.SshHost = _host.Text);
        };
        _ssh.Children.Add(new Grid { Margin = new Thickness(0, 0, 0, 10), Children = { _host, _hostHint } });

        var userPort = new Grid();
        userPort.ColumnDefinitions.Add(new ColumnDefinition());
        userPort.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        var userColumn = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
        var user = EditorForm.Field(userColumn, L10n.Tr("profile.ssh_user"), L10n.Tr("profile.ssh_user.placeholder"), "profile-ssh-user", optional: true);
        user.Text = draft.SshUsername;
        user.TextChanged += (_, _) => Changed(() => draft.SshUsername = user.Text);
        var portColumn = new StackPanel();
        var port = EditorForm.Field(portColumn, L10n.Tr("profile.ssh_port"), "22", "profile-ssh-port");
        port.Text = draft.SshPort;
        port.TextChanged += (_, _) => Changed(() => draft.SshPort = port.Text);
        Grid.SetColumn(portColumn, 1);
        userPort.Children.Add(userColumn);
        userPort.Children.Add(portColumn);
        _direct.Children.Add(userPort);
        var identity = EditorForm.Field(_direct, L10n.Tr("profile.ssh_identity"), L10n.Tr("profile.ssh_identity.placeholder"), "profile-ssh-identity", optional: true);
        identity.Text = draft.SshIdentityFile;
        identity.TextChanged += (_, _) => Changed(() => draft.SshIdentityFile = identity.Text);
        var proxy = EditorForm.Field(_direct, L10n.Tr("profile.ssh_proxy_jump"), L10n.Tr("profile.ssh_proxy_jump.placeholder"), "profile-ssh-proxy", optional: true);
        proxy.Text = draft.SshProxyJump;
        proxy.TextChanged += (_, _) => Changed(() => draft.SshProxyJump = proxy.Text);
        _ssh.Children.Add(_direct);
        var extra = EditorForm.Field(_ssh, L10n.Tr("profile.ssh_extra_args"), L10n.Tr("profile.ssh_extra_args.placeholder"), "profile-ssh-extra", optional: true);
        extra.Text = draft.SshExtraArgs;
        extra.TextChanged += (_, _) => Changed(() => draft.SshExtraArgs = extra.Text);
        _sshSection = EditorForm.Section(L10n.Tr("profile.section.ssh"), _ssh);

        // ---- Startup command (one field for both kinds, as on macOS) ----
        var startupPanel = new StackPanel();
        var startup = EditorForm.Field(startupPanel, L10n.Tr("profile.startup_cmd"), "", "profile-startup", optional: true, out _startupHint);
        startup.Text = draft.StartupCommand;
        startup.TextChanged += (_, _) => Changed(() => draft.StartupCommand = startup.Text);

        // ---- MCP ----
        var mcp = new StackPanel();
        mcp.Children.Add(EditorForm.Row(L10n.Tr("profile.mcp_access"),
            EditorForm.AccessPicker("profile-mcp-access", draft.McpAccess, level => draft.McpAccess = level)));
        if (draft.IsNew)
        {
            var open = new CheckBox { Content = L10n.Tr("profile.open_after_save"), IsChecked = draft.OpenAfterSave, Margin = new Thickness(0, 10, 0, 0) };
            AutomationProperties.SetAutomationId(open, "profile-open-after");
            open.Checked += (_, _) => draft.OpenAfterSave = true;
            open.Unchecked += (_, _) => draft.OpenAfterSave = false;
            mcp.Children.Add(open);
        }

        var form = new StackPanel();
        form.Children.Add(EditorForm.Section(L10n.Tr("profile.section.general"), general));
        form.Children.Add(_localSection);
        form.Children.Add(_sshSection);
        form.Children.Add(startupPanel);
        form.Children.Add(EditorForm.Section(L10n.Tr("profile.section.mcp"), mcp));

        var cancel = EditorForm.Button(L10n.Tr("common.cancel"), "profile-cancel", isCancel: true);
        _save = EditorForm.Button(L10n.Tr(draft.IsNew ? "common.create" : "common.save"), "profile-save", isDefault: true);
        _save.Click += (_, _) => Save();
        AutomationProperties.SetAutomationId(_error, "profile-error");
        Content = EditorForm.Layout(title, form, _error, cancel, _save);

        Validate();
        ShowKind();
        Loaded += (_, _) =>
        {
            name.Focus();
            name.SelectAll();
        };
    }

    private RadioButton Kind(TerminalKind kind, string automationId)
    {
        var button = new RadioButton
        {
            Content = kind.DisplayName,
            GroupName = "profile-kind",
            IsChecked = _draft.Kind == kind,
            Margin = new Thickness(0, 3, 12, 0),
        };
        AutomationProperties.SetAutomationId(button, automationId);
        button.Checked += (_, _) => Changed(() =>
        {
            _draft.Kind = kind;
            ShowKind();
        });
        return button;
    }

    /// <summary>The local or the SSH fields, the host's label for an alias, and the startup command's example.</summary>
    private void ShowKind()
    {
        var ssh = _draft.Kind == TerminalKind.Ssh;
        _localSection.Visibility = ssh ? Visibility.Collapsed : Visibility.Visible;
        _sshSection.Visibility = ssh ? Visibility.Visible : Visibility.Collapsed;
        _direct.Visibility = _draft.UseSSHConfigAlias ? Visibility.Collapsed : Visibility.Visible;
        _hostLabel.Text = L10n.Tr(_draft.UseSSHConfigAlias ? "profile.ssh_alias" : "profile.ssh_host");
        _hostHint.Text = L10n.Tr(_draft.UseSSHConfigAlias ? "profile.ssh_alias.placeholder" : "profile.ssh_host.placeholder");
        _hostHint.Visibility = _host.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(_host, _hostLabel.Text);
        _startupHint.Text = L10n.Tr(ssh ? "profile.startup_cmd.ssh_placeholder" : "profile.startup_cmd.local_placeholder");
    }

    private void Changed(Action apply)
    {
        apply();
        // Fields fire while the form is built, before the rest of it exists.
        if (_save is null) return;
        ShowKind();
        Validate();
    }

    private void Validate()
    {
        var error = _draft.NameError(_coordinator.Store);
        _nameHint.Text = error ?? L10n.Tr("profile.unique_name.valid_hint");
        _nameHint.Foreground = error is null ? Brushes.Gray : Brushes.DarkOrange;
        _save.IsEnabled = _draft.CanSubmit(_coordinator.Store);
    }

    private void Save()
    {
        if (!_draft.CanSubmit(_coordinator.Store)) return;
        var failure = _coordinator.SaveProfile(_draft);
        if (failure is null)
        {
            DialogResult = true;
            return;
        }
        _error.Text = failure;
    }
}
