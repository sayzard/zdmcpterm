import ZDMCPTermCore
import SwiftUI

struct ProfileEditorSheet: View {
    @Bindable var coordinator: AppCoordinator
    let existingProfile: TerminalProfile?
    let defaultGroupId: UUID?

    @Environment(\.dismiss) private var dismiss

    @State private var uniqueName: String = ""
    @State private var groupId: UUID = UUID()
    @State private var kind: TerminalKind = .local
    @State private var localShell: String = "/bin/zsh"
    @State private var workingDirectory: String = ""
    @State private var startupCommand: String = ""
    @State private var sshHost: String = ""
    @State private var sshPort: String = "22"
    @State private var sshUsername: String = ""
    @State private var sshIdentityFile: String = ""
    @State private var sshProxyJump: String = ""
    @State private var sshExtraArgs: String = ""
    @State private var useSSHConfigAlias: Bool = false
    @State private var mcpAccess: MCPAccessLevel = .inheritPolicy
    @State private var openAfterSave: Bool = true
    @State private var saveError: String?

    private var nameValidationError: String? {
        switch NameValidator.validate(
            uniqueName,
            existingProfiles: coordinator.store.profiles,
            excludingId: existingProfile?.id
        ) {
        case .success: return nil
        case .failure(let err): return err.errorDescription
        }
    }

    private var canSubmit: Bool {
        guard nameValidationError == nil else { return false }
        if kind == .ssh && sshHost.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            return false
        }
        return true
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                Text(existingProfile == nil ? L10n.tr("profile.new_title") : L10n.tr("profile.edit_title"))
                    .font(.headline)
                Spacer()
                SheetCloseButton { dismiss() }
            }
            .padding(16)

            Divider()

            ScrollView {
                VStack(alignment: .leading, spacing: 16) {
                    FormCardSection(title: L10n.tr("profile.section.general")) {
                        VStack(alignment: .leading, spacing: 5) {
                            LabeledTextBox(
                                title: L10n.tr("profile.unique_name"),
                                placeholder: L10n.tr("profile.unique_name.placeholder"),
                                text: $uniqueName,
                                isMonospaced: true
                            )
                            if let err = nameValidationError {
                                Label(err, systemImage: "exclamationmark.triangle.fill")
                                    .font(.caption)
                                    .foregroundStyle(.red)
                            } else {
                                Label(L10n.tr("profile.unique_name.valid_hint"), systemImage: "checkmark.circle.fill")
                                    .font(.caption)
                                    .foregroundStyle(Color(hex: "#34D399"))
                            }
                        }

                        HStack(spacing: 12) {
                            VStack(alignment: .leading, spacing: 5) {
                                Text(L10n.tr("profile.group"))
                                    .font(.caption.weight(.semibold))
                                    .foregroundStyle(.primary.opacity(0.9))
                                Picker("", selection: $groupId) {
                                    ForEach(coordinator.store.groups) { group in
                                        Label(group.name, systemImage: group.iconName).tag(group.id)
                                    }
                                }
                                .labelsHidden()
                                .frame(maxWidth: .infinity, alignment: .leading)
                            }

                            VStack(alignment: .leading, spacing: 5) {
                                Text(L10n.tr("profile.kind"))
                                    .font(.caption.weight(.semibold))
                                    .foregroundStyle(.primary.opacity(0.9))
                                Picker("", selection: $kind) {
                                    ForEach(TerminalKind.allCases) { k in
                                        Text(k.displayName).tag(k)
                                    }
                                }
                                .labelsHidden()
                                .pickerStyle(.segmented)
                            }
                        }
                    }

                    if kind == .local {
                        FormCardSection(title: L10n.tr("profile.section.local")) {
                            LabeledTextBox(
                                title: L10n.tr("profile.shell_path"),
                                placeholder: L10n.tr("profile.shell_path.placeholder"),
                                text: $localShell,
                                isMonospaced: true
                            )
                            LabeledTextBox(
                                title: L10n.tr("profile.working_dir"),
                                optionalTag: true,
                                placeholder: L10n.tr("profile.working_dir.placeholder"),
                                text: $workingDirectory,
                                isMonospaced: true
                            )
                            LabeledTextBox(
                                title: L10n.tr("profile.startup_cmd"),
                                optionalTag: true,
                                placeholder: L10n.tr("profile.startup_cmd.local_placeholder"),
                                text: $startupCommand,
                                isMonospaced: true
                            )
                        }
                    } else {
                        FormCardSection(title: L10n.tr("profile.section.ssh")) {
                            Toggle(L10n.tr("profile.use_ssh_alias"), isOn: $useSSHConfigAlias)
                                .toggleStyle(.switch)
                                .font(.callout)

                            LabeledTextBox(
                                title: useSSHConfigAlias ? L10n.tr("profile.ssh_alias") : L10n.tr("profile.ssh_host"),
                                placeholder: useSSHConfigAlias
                                    ? L10n.tr("profile.ssh_alias.placeholder")
                                    : L10n.tr("profile.ssh_host.placeholder"),
                                text: $sshHost,
                                isMonospaced: true
                            )

                            if !useSSHConfigAlias {
                                HStack(alignment: .top, spacing: 10) {
                                    LabeledTextBox(
                                        title: L10n.tr("profile.ssh_user"),
                                        optionalTag: true,
                                        placeholder: L10n.tr("profile.ssh_user.placeholder"),
                                        text: $sshUsername,
                                        isMonospaced: true
                                    )
                                    LabeledTextBox(
                                        title: L10n.tr("profile.ssh_port"),
                                        placeholder: "22",
                                        text: $sshPort,
                                        isMonospaced: true
                                    )
                                    .frame(width: 96)
                                }

                                LabeledTextBox(
                                    title: L10n.tr("profile.ssh_identity"),
                                    optionalTag: true,
                                    placeholder: L10n.tr("profile.ssh_identity.placeholder"),
                                    text: $sshIdentityFile,
                                    isMonospaced: true
                                )

                                LabeledTextBox(
                                    title: L10n.tr("profile.ssh_proxy_jump"),
                                    optionalTag: true,
                                    placeholder: L10n.tr("profile.ssh_proxy_jump.placeholder"),
                                    text: $sshProxyJump,
                                    isMonospaced: true
                                )
                            }

                            LabeledTextBox(
                                title: L10n.tr("profile.ssh_extra_args"),
                                optionalTag: true,
                                placeholder: L10n.tr("profile.ssh_extra_args.placeholder"),
                                text: $sshExtraArgs,
                                isMonospaced: true
                            )

                            LabeledTextBox(
                                title: L10n.tr("profile.startup_cmd"),
                                optionalTag: true,
                                placeholder: L10n.tr("profile.startup_cmd.ssh_placeholder"),
                                text: $startupCommand,
                                isMonospaced: true
                            )
                        }
                    }

                    FormCardSection(title: L10n.tr("profile.section.mcp")) {
                        HStack {
                            Text(L10n.tr("profile.mcp_access"))
                                .font(.callout)
                            Spacer()
                            Picker("", selection: $mcpAccess) {
                                ForEach(MCPAccessLevel.allCases) { level in
                                    Text(level.displayName).tag(level)
                                }
                            }
                            .labelsHidden()
                            .frame(width: 240)
                        }

                        if existingProfile == nil {
                            Divider()
                            Toggle(L10n.tr("profile.open_after_save"), isOn: $openAfterSave)
                                .toggleStyle(.switch)
                                .font(.callout)
                        }
                    }

                    if let saveError {
                        Text(saveError)
                            .font(.caption)
                            .foregroundStyle(.red)
                    }
                }
                .padding(16)
            }

            Divider()

            HStack {
                Spacer()
                Button(L10n.tr("common.cancel")) { dismiss() }
                Button(existingProfile == nil ? L10n.tr("common.create") : L10n.tr("common.save")) {
                    save()
                }
                .buttonStyle(.borderedProminent)
                .keyboardShortcut(.defaultAction)
                .disabled(!canSubmit)
            }
            .padding(14)
        }
        .frame(width: 540, height: 610)
        .onAppear {
            loadInitialValues()
        }
    }

    private func loadInitialValues() {
        if let profile = existingProfile {
            uniqueName = profile.uniqueName
            groupId = profile.groupId
            kind = profile.kind
            localShell = profile.localShell ?? "/bin/zsh"
            workingDirectory = profile.workingDirectory ?? ""
            startupCommand = profile.startupCommand ?? ""
            mcpAccess = profile.mcpAccess
            if let ssh = profile.ssh {
                sshHost = ssh.host
                sshPort = "\(ssh.port)"
                sshUsername = ssh.username ?? ""
                sshIdentityFile = ssh.identityFile ?? ""
                sshProxyJump = ssh.proxyJump ?? ""
                sshExtraArgs = ssh.extraArgs.joined(separator: " ")
                useSSHConfigAlias = ssh.useSSHConfigAlias
            }
        } else {
            groupId = defaultGroupId ?? coordinator.store.groups.first?.id ?? UUID()
            let members = coordinator.store.profiles(in: groupId)
            let isSSHGroup = (coordinator.store.group(byId: groupId)?.name.lowercased().contains("ssh") == true)
                || (!members.isEmpty && members.allSatisfy { $0.kind == .ssh })
            if isSSHGroup {
                kind = .ssh
            }
            uniqueName = NameValidator.suggestUniqueName(
                base: kind == .ssh ? "ssh-server" : "local-shell",
                existingProfiles: coordinator.store.profiles
            )
            localShell = ProcessInfo.processInfo.environment["SHELL"] ?? "/bin/zsh"
        }
    }

    private func save() {
        let extra = sshExtraArgs
            .split(whereSeparator: { $0.isWhitespace })
            .map(String.init)

        let sshConfig: SSHConfig? = kind == .ssh ? SSHConfig(
            host: sshHost.trimmingCharacters(in: .whitespacesAndNewlines),
            port: Int(sshPort) ?? 22,
            username: sshUsername.trimmingCharacters(in: .whitespacesAndNewlines).nilIfEmpty,
            identityFile: sshIdentityFile.trimmingCharacters(in: .whitespacesAndNewlines).nilIfEmpty,
            proxyJump: sshProxyJump.trimmingCharacters(in: .whitespacesAndNewlines).nilIfEmpty,
            extraArgs: extra,
            useSSHConfigAlias: useSSHConfigAlias
        ) : nil

        do {
            if var existing = existingProfile {
                let previousGroupId = existing.groupId
                existing.uniqueName = uniqueName
                existing.groupId = groupId
                existing.kind = kind
                existing.localShell = kind == .local ? localShell.trimmingCharacters(in: .whitespacesAndNewlines).nilIfEmpty : nil
                existing.workingDirectory = workingDirectory.trimmingCharacters(in: .whitespacesAndNewlines).nilIfEmpty
                existing.startupCommand = startupCommand.trimmingCharacters(in: .whitespacesAndNewlines).nilIfEmpty
                existing.ssh = sshConfig
                existing.mcpAccess = mcpAccess
                try coordinator.store.updateProfile(existing)
                if previousGroupId != existing.groupId {
                    coordinator.reconcileProfileGroupChange(
                        profileId: existing.id,
                        oldGroupId: previousGroupId,
                        newGroupId: existing.groupId
                    )
                }
                coordinator.sessionManager.updateProfileName(existing.uniqueName, forProfileId: existing.id)
            } else {
                let created = try coordinator.store.createProfile(
                    uniqueName: uniqueName,
                    groupId: groupId,
                    kind: kind,
                    localShell: kind == .local ? localShell.trimmingCharacters(in: .whitespacesAndNewlines).nilIfEmpty : nil,
                    workingDirectory: workingDirectory.trimmingCharacters(in: .whitespacesAndNewlines).nilIfEmpty,
                    startupCommand: startupCommand.trimmingCharacters(in: .whitespacesAndNewlines).nilIfEmpty,
                    ssh: sshConfig,
                    mcpAccess: mcpAccess
                )
                if openAfterSave {
                    coordinator.openProfileInTab(created)
                }
            }
            dismiss()
        } catch {
            saveError = error.localizedDescription
        }
    }
}

private extension String {
    var nilIfEmpty: String? {
        isEmpty ? nil : self
    }
}
