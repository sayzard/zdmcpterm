import AppKit
import ZDMCPTermCore
import SwiftUI

struct MCPSettingsSheet: View {
    @Bindable var coordinator: AppCoordinator
    @Environment(\.dismiss) private var dismiss

    @State private var portText: String = "24580"
    @State private var autoStart: Bool = true
    @State private var requireAuth: Bool = true
    @State private var mode: MCPSecurityMode = .smart
    @State private var timeoutSeconds: Int = 60
    @State private var tempApprovalMinutes: Int = 10
    @State private var notifyOnApproval: Bool = true
    @State private var isNotificationPermissionDenied: Bool = false
    @State private var customConfirmText: String = ""
    @State private var blockedPatternsText: String = ""
    @State private var copiedBadge: String?

    var body: some View {
        VStack(spacing: 0) {
            HStack {
                VStack(alignment: .leading, spacing: 2) {
                    Text(L10n.tr("mcp_settings.title"))
                        .font(.headline)
                    Text(L10n.tr("mcp_settings.subtitle"))
                        .font(.caption)
                        .foregroundStyle(.secondary)
                }
                Spacer()
                SheetCloseButton { dismiss() }
            }
            .padding(16)

            Divider()

            ScrollView {
                VStack(alignment: .leading, spacing: 16) {
                    FormCardSection(title: L10n.tr("mcp_settings.section.server")) {
                        HStack {
                            Circle()
                                .fill(serverStatusColor)
                                .frame(width: 10, height: 10)
                            Text(serverStatusLabel)
                                .font(.callout.weight(.medium))
                            Spacer()
                            if case .running = coordinator.mcpServerState {
                                Button(L10n.tr("common.stop")) { coordinator.stopMCPServer() }
                                    .buttonStyle(.bordered)
                                Button(L10n.tr("mcp_settings.restart")) { coordinator.restartMCPServer() }
                                    .buttonStyle(.bordered)
                            } else {
                                Button(L10n.tr("mcp_settings.start")) { coordinator.startMCPServer() }
                                    .buttonStyle(.borderedProminent)
                            }
                        }

                        HStack(alignment: .bottom, spacing: 12) {
                            VStack(alignment: .leading, spacing: 4) {
                                Text(L10n.tr("mcp_settings.port"))
                                    .font(.caption.weight(.semibold))
                                StyledTextBox(
                                    placeholder: "24580",
                                    text: $portText,
                                    isMonospaced: true,
                                    onSubmit: { applyPolicy() }
                                )
                                .frame(width: 110)
                            }

                            Toggle(L10n.tr("mcp_settings.auto_start"), isOn: $autoStart)
                                .toggleStyle(.switch)
                                .padding(.bottom, 6)

                            Spacer()

                            Button(L10n.tr("mcp_settings.apply_port")) { applyPolicy() }
                                .buttonStyle(.bordered)
                                .controlSize(.small)
                                .padding(.bottom, 4)
                        }

                        Toggle(L10n.tr("mcp_settings.require_auth"), isOn: $requireAuth)
                            .toggleStyle(.switch)
                            .onChange(of: requireAuth) { _, _ in applyPolicy() }

                        HStack {
                            Text("Bearer Token")
                                .font(.caption.weight(.semibold))
                                .foregroundStyle(.secondary)
                            Text(String(coordinator.mcpAuthConfig.token.prefix(12)) + "••••••••••••")
                                .font(.caption.monospaced())
                                .padding(.horizontal, 8)
                                .padding(.vertical, 4)
                                .background(Color(nsColor: .textBackgroundColor))
                                .clipShape(RoundedRectangle(cornerRadius: 5))
                            Spacer()
                            Button(L10n.tr("common.copy")) {
                                copyToClipboard(coordinator.mcpAuthConfig.token, label: L10n.tr("mcp_settings.copied_token"))
                            }
                            .controlSize(.small)
                            Button(L10n.tr("mcp_settings.regenerate")) {
                                coordinator.regenerateMCPToken()
                            }
                            .controlSize(.small)
                        }
                    }

                    FormCardSection(title: L10n.tr("mcp_settings.section.security")) {
                        HStack {
                            Text(L10n.tr("mcp_settings.security_mode"))
                                .font(.callout.weight(.medium))
                            Spacer()
                            Picker("", selection: $mode) {
                                ForEach(MCPSecurityMode.allCases) { m in
                                    Text(m.displayName).tag(m)
                                }
                            }
                            .labelsHidden()
                            .frame(width: 340)
                            .onChange(of: mode) { _, _ in applyPolicy() }
                        }

                        HStack {
                            Stepper(L10n.tr("mcp_settings.approval_timeout", timeoutSeconds), value: $timeoutSeconds, in: 10...300, step: 10)
                            Spacer()
                            Stepper(L10n.tr("mcp_settings.temp_approval", tempApprovalMinutes), value: $tempApprovalMinutes, in: 1...480, step: 5)
                        }
                        .font(.callout)

                        HStack(spacing: 10) {
                            Toggle(L10n.tr("mcp_settings.notify_on_approval"), isOn: $notifyOnApproval)
                                .toggleStyle(.switch)
                                .onChange(of: notifyOnApproval) { _, _ in applyPolicy() }

                            Spacer()

                            if isNotificationPermissionDenied {
                                Button(L10n.tr("mcp_settings.open_notification_prefs")) {
                                    ApprovalNotificationService.shared.openSystemNotificationSettings()
                                }
                                .buttonStyle(.bordered)
                                .controlSize(.small)
                            }

                            Button(L10n.tr("mcp_settings.test_notification")) {
                                Task { @MainActor in
                                    let result = await ApprovalNotificationService.shared.sendTestNotification()
                                    switch result {
                                    case .sent, .unavailableInCLI:
                                        isNotificationPermissionDenied = false
                                        copiedBadge = L10n.tr("mcp_settings.notification_sent_badge")
                                    case .sentViaFallbackBanner:
                                        isNotificationPermissionDenied = true
                                        copiedBadge = L10n.tr("mcp_settings.notification_sent_badge")
                                    }
                                }
                            }
                            .buttonStyle(.bordered)
                            .controlSize(.small)
                        }

                        VStack(alignment: .leading, spacing: 5) {
                            Text(L10n.tr("mcp_settings.custom_confirm_patterns"))
                                .font(.caption.weight(.semibold))
                            StyledTextArea(
                                placeholder: L10n.tr("mcp_settings.custom_confirm_placeholder"),
                                text: $customConfirmText,
                                height: 60
                            )
                        }

                        VStack(alignment: .leading, spacing: 5) {
                            Text(L10n.tr("mcp_settings.blocked_patterns"))
                                .font(.caption.weight(.semibold))
                            StyledTextArea(
                                placeholder: L10n.tr("mcp_settings.blocked_placeholder"),
                                text: $blockedPatternsText,
                                height: 60
                            )
                        }

                        HStack {
                            Button(L10n.tr("mcp_settings.revoke_temp_grants")) {
                                coordinator.approvalManager.revokeTemporaryGrants()
                                copiedBadge = L10n.tr("mcp_settings.revoked_badge")
                            }
                            .controlSize(.small)
                            Spacer()
                            Button(L10n.tr("mcp_settings.save_policy")) {
                                applyPolicy()
                                copiedBadge = L10n.tr("mcp_settings.saved_badge")
                            }
                            .buttonStyle(.borderedProminent)
                            .controlSize(.small)
                        }
                    }

                    FormCardSection(title: L10n.tr("mcp_settings.section.clients")) {
                        VStack(alignment: .leading, spacing: 6) {
                            HStack {
                                Text(L10n.tr("mcp_settings.http_label"))
                                    .font(.caption.weight(.semibold))
                                Spacer()
                                Button(L10n.tr("mcp_settings.copy_json")) {
                                    copyToClipboard(httpConfigJSON, label: L10n.tr("mcp_settings.copied_http"))
                                }
                                .controlSize(.small)
                            }
                            Text(httpConfigJSON)
                                .font(.system(size: 11, design: .monospaced))
                                .textSelection(.enabled)
                                .padding(10)
                                .frame(maxWidth: .infinity, alignment: .leading)
                                .background(Color(nsColor: .textBackgroundColor))
                                .overlay(RoundedRectangle(cornerRadius: 6).stroke(Color.primary.opacity(0.15), lineWidth: 1))
                                .clipShape(RoundedRectangle(cornerRadius: 6))
                        }

                        VStack(alignment: .leading, spacing: 6) {
                            HStack {
                                Text(L10n.tr("mcp_settings.stdio_label"))
                                    .font(.caption.weight(.semibold))
                                Spacer()
                                Button(L10n.tr("mcp_settings.copy_json")) {
                                    copyToClipboard(stdioConfigJSON, label: L10n.tr("mcp_settings.copied_stdio"))
                                }
                                .controlSize(.small)
                            }
                            Text(stdioConfigJSON)
                                .font(.system(size: 11, design: .monospaced))
                                .textSelection(.enabled)
                                .padding(10)
                                .frame(maxWidth: .infinity, alignment: .leading)
                                .background(Color(nsColor: .textBackgroundColor))
                                .overlay(RoundedRectangle(cornerRadius: 6).stroke(Color.primary.opacity(0.15), lineWidth: 1))
                                .clipShape(RoundedRectangle(cornerRadius: 6))
                        }
                    }
                }
                .padding(16)
            }

            Divider()

            HStack {
                if let copiedBadge {
                    Label(copiedBadge, systemImage: "checkmark.circle.fill")
                        .font(.caption)
                        .foregroundStyle(Color(hex: "#34D399"))
                }
                Spacer()
                Button(L10n.tr("common.done")) {
                    applyPolicy()
                    dismiss()
                }
                .buttonStyle(.borderedProminent)
            }
            .padding(14)
        }
        .frame(width: 660, height: 660)
        .onAppear {
            let p = coordinator.store.securityPolicy
            portText = "\(p.serverPort)"
            autoStart = p.autoStartServer
            requireAuth = p.requireAuthToken
            mode = p.mode
            timeoutSeconds = p.approvalTimeoutSeconds
            tempApprovalMinutes = p.temporaryApprovalMinutes
            notifyOnApproval = p.notifyOnApproval
            customConfirmText = p.customConfirmPatterns.joined(separator: "\n")
            blockedPatternsText = p.blockedPatterns.joined(separator: "\n")
        }
    }

    private var serverStatusColor: Color {
        switch coordinator.mcpServerState {
        case .running: Color(hex: "#34D399")
        case .stopped: .secondary
        case .failed: Color(hex: "#F87171")
        }
    }

    private var serverStatusLabel: String {
        switch coordinator.mcpServerState {
        case .running(let port): L10n.tr("mcp_settings.status.running", Int(port))
        case .stopped: L10n.tr("mcp_settings.status.stopped")
        case .failed(let msg): L10n.tr("mcp_settings.status.failed", msg)
        }
    }

    private var httpConfigJSON: String {
        MCPAuthStore.streamableHTTPClientConfigJSON(
            port: coordinator.store.securityPolicy.serverPort,
            token: coordinator.mcpAuthConfig.token,
            requireAuth: requireAuth
        )
    }

    private var stdioConfigJSON: String {
        MCPAuthStore.stdioBridgeClientConfigJSON(helperPath: coordinator.helperBridgeBinaryPath)
    }

    private func applyPolicy() {
        var next = coordinator.store.securityPolicy
        if let port = UInt16(portText), port >= 1024 {
            next.serverPort = port
        }
        next.autoStartServer = autoStart
        next.requireAuthToken = requireAuth
        next.mode = mode
        next.approvalTimeoutSeconds = timeoutSeconds
        next.temporaryApprovalMinutes = tempApprovalMinutes
        next.notifyOnApproval = notifyOnApproval
        next.customConfirmPatterns = customConfirmText
            .components(separatedBy: .newlines)
            .map { $0.trimmingCharacters(in: .whitespaces) }
            .filter { !$0.isEmpty }
        next.blockedPatterns = blockedPatternsText
            .components(separatedBy: .newlines)
            .map { $0.trimmingCharacters(in: .whitespaces) }
            .filter { !$0.isEmpty }
        coordinator.updateSecurityPolicy(next)
    }

    private func copyToClipboard(_ text: String, label: String) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(text, forType: .string)
        copiedBadge = label
    }
}
