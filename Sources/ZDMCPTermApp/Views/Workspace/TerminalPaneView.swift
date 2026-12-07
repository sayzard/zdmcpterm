import AppKit
import ZDMCPTermCore
import SwiftUI

struct TerminalPaneView: View {
    @Bindable var coordinator: AppCoordinator
    let tabId: UUID
    let paneId: UUID
    let sessionId: UUID
    let isFocused: Bool
    let isMultiPane: Bool

    private var profile: TerminalProfile? {
        coordinator.profile(forSessionId: sessionId)
    }

    private var group: TerminalGroup? {
        profile.flatMap { coordinator.store.group(byId: $0.groupId) }
    }

    private var controller: GhosttySessionController? {
        coordinator.sessionManager.controller(forSessionId: sessionId)
    }

    private var shortSessionId: String {
        controller?.shortSessionId ?? String(sessionId.uuidString.prefix(8)).lowercased()
    }

    private var status: TerminalSessionStatus {
        controller?.status ?? .idle
    }

    var body: some View {
        VStack(spacing: 0) {
            paneHeader

            ZStack(alignment: .bottom) {
                if let controller {
                    // While the find bar is open the terminal must not take focus back from it.
                    TerminalContainerView(controller: controller, isFocused: isFocused && !controller.isSearchPresented)
                } else {
                    disconnectedPlaceholder
                }

                if let controller {
                    if controller.isAutoReconnecting {
                        reconnectingBanner(controller: controller)
                            .padding(.horizontal, 12)
                            .padding(.bottom, 10)
                            .transition(.move(edge: .bottom).combined(with: .opacity))
                    } else if case .disconnected(let exitCode) = status {
                        disconnectedBanner(exitCode: exitCode)
                            .padding(.horizontal, 12)
                            .padding(.bottom, 10)
                            .transition(.move(edge: .bottom).combined(with: .opacity))
                    }
                }
            }
            .animation(.easeInOut(duration: 0.18), value: status)
            .animation(.easeInOut(duration: 0.18), value: controller?.isAutoReconnecting ?? false)
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .background(Color(hex: coordinator.sessionManager.currentBackgroundHex))
            .contentShape(Rectangle())
            .simultaneousGesture(
                TapGesture().onEnded {
                    if !isFocused {
                        coordinator.focusPane(paneId, inTab: tabId)
                    }
                }
            )
            .overlay(alignment: .topTrailing) {
                if let controller, controller.isSearchPresented {
                    TerminalSearchBar(controller: controller)
                        .padding(.top, 8)
                        .padding(.trailing, 12)
                }
            }
        }
        .overlay(
            RoundedRectangle(cornerRadius: 2)
                .stroke(isMultiPane && isFocused ? Color.accentColor.opacity(0.8) : Color.clear, lineWidth: 1.5)
        )
    }

    private var paneHeader: some View {
        HStack(spacing: 6) {
            StatusIndicatorDot(status: status, size: 7)

            Text(controller?.customTitle ?? profile?.uniqueName ?? "Terminal")
                .font(.caption.weight(.semibold))
                .foregroundStyle(isFocused ? .primary : .secondary)
                .lineLimit(1)

            if controller?.customTitle != nil, let profile {
                Text(profile.uniqueName)
                    .font(.caption2)
                    .foregroundStyle(.secondary)
                    .lineLimit(1)
            }

            if let idx = controller?.sessionIndex, idx > 1 {
                Text("#\(idx)")
                    .font(.system(size: 9, weight: .bold, design: .monospaced))
                    .padding(.horizontal, 4)
                    .padding(.vertical, 1)
                    .background(Color.accentColor.opacity(0.18))
                    .foregroundStyle(Color.accentColor)
                    .clipShape(RoundedRectangle(cornerRadius: 4))
            }

            if let group {
                Text(group.name)
                    .font(.caption2)
                    .padding(.horizontal, 5)
                    .padding(.vertical, 1)
                    .background(Color(hex: group.accentColor).opacity(0.18))
                    .foregroundStyle(Color(hex: group.accentColor))
                    .clipShape(RoundedRectangle(cornerRadius: 4))
            }

            Button {
                NSPasteboard.general.clearContents()
                NSPasteboard.general.setString(sessionId.uuidString, forType: .string)
            } label: {
                Text("#\(shortSessionId)")
                    .font(.system(size: 9, weight: .medium, design: .monospaced))
                    .padding(.horizontal, 5)
                    .padding(.vertical, 1)
                    .background(Color.secondary.opacity(0.14))
                    .foregroundStyle(.secondary)
                    .clipShape(RoundedRectangle(cornerRadius: 4))
            }
            .buttonStyle(.plain)
            .help(L10n.tr("pane.copy_session_id.help", sessionId.uuidString))

            if let profile {
                Text(profile.kind == .ssh ? "SSH" : "LOCAL")
                    .font(.system(size: 9, weight: .bold, design: .monospaced))
                    .foregroundStyle(.secondary)
            }

            if let dynTitle = controller?.dynamicTitle {
                Text("· \(dynTitle)")
                    .font(.caption2)
                    .foregroundStyle(.tertiary)
                    .lineLimit(1)
            }

            Spacer()

            if case .disconnected = status {
                Button {
                    coordinator.reconnectSession(sessionId: sessionId)
                } label: {
                    Label(L10n.tr("pane.reconnect_now"), systemImage: "arrow.clockwise")
                        .font(.caption2)
                }
                .buttonStyle(.bordered)
                .controlSize(.mini)
            }

            HStack(spacing: 2) {
                Button {
                    coordinator.focusPane(paneId, inTab: tabId)
                    coordinator.splitFocusedPane(axis: .horizontal)
                } label: {
                    Image(systemName: "rectangle.split.2x1")
                        .font(.caption2)
                        .frame(width: 22, height: 20)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .help(L10n.tr("pane.split_right.help"))

                Button {
                    coordinator.focusPane(paneId, inTab: tabId)
                    coordinator.splitFocusedPane(axis: .vertical)
                } label: {
                    Image(systemName: "rectangle.split.1x2")
                        .font(.caption2)
                        .frame(width: 22, height: 20)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .help(L10n.tr("pane.split_down.help"))

                Button {
                    coordinator.reconnectSession(sessionId: sessionId)
                } label: {
                    Image(systemName: "arrow.clockwise")
                        .font(.caption2)
                        .frame(width: 22, height: 20)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .help(L10n.tr("pane.reconnect.help"))

                Button {
                    coordinator.closePane(paneId, inTab: tabId)
                } label: {
                    Image(systemName: "xmark")
                        .font(.caption2.weight(.semibold))
                        .frame(width: 22, height: 20)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .help(L10n.tr("pane.close.help"))
            }
            .foregroundStyle(.secondary)
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 5)
        .background(Color(nsColor: .controlBackgroundColor).opacity(isFocused ? 0.92 : 0.6))
        .onTapGesture {
            coordinator.focusPane(paneId, inTab: tabId)
        }
    }

    private func disconnectedBanner(exitCode: Int32?) -> some View {
        HStack(spacing: 10) {
            Image(systemName: "wifi.slash")
                .font(.callout.weight(.semibold))
                .foregroundStyle(Color(hex: "#F87171"))

            VStack(alignment: .leading, spacing: 1) {
                HStack(spacing: 6) {
                    Text(L10n.tr("pane.disconnected.title"))
                        .font(.caption.weight(.semibold))
                    if let exitCode {
                        Text("exit \(exitCode)")
                            .font(.system(size: 10, weight: .medium, design: .monospaced))
                            .padding(.horizontal, 5)
                            .padding(.vertical, 1)
                            .background(Color(hex: "#F87171").opacity(0.18))
                            .foregroundStyle(Color(hex: "#F87171"))
                            .clipShape(RoundedRectangle(cornerRadius: 4))
                    }
                }
                Text(L10n.tr("pane.disconnected.copy_hint"))
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }

            Spacer(minLength: 8)

            Button {
                coordinator.reconnectSession(sessionId: sessionId)
            } label: {
                Label(L10n.tr("pane.reconnect_now"), systemImage: "arrow.clockwise")
                    .font(.caption.weight(.semibold))
            }
            .buttonStyle(.borderedProminent)
            .controlSize(.small)
            .help(L10n.tr("pane.reconnect_now.help"))

            if profile?.kind == .ssh {
                Button {
                    coordinator.startAutoReconnect(sessionId: sessionId)
                } label: {
                    Label(L10n.tr("pane.auto_retry"), systemImage: "arrow.triangle.2.circlepath")
                        .font(.caption)
                }
                .buttonStyle(.bordered)
                .controlSize(.small)
                .help(L10n.tr("pane.auto_retry.help"))
            }

            Button {
                coordinator.closePane(paneId, inTab: tabId)
            } label: {
                Image(systemName: "xmark")
                    .font(.caption2.weight(.semibold))
            }
            .buttonStyle(.borderless)
            .foregroundStyle(.secondary)
            .help(L10n.tr("pane.close.help"))
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 9)
        .background(.regularMaterial)
        .clipShape(RoundedRectangle(cornerRadius: 10))
        .overlay(
            RoundedRectangle(cornerRadius: 10)
                .stroke(Color(hex: "#F87171").opacity(0.5), lineWidth: 1)
        )
        .shadow(color: .black.opacity(0.28), radius: 10, y: 4)
    }

    private func reconnectingBanner(controller: GhosttySessionController) -> some View {
        HStack(spacing: 10) {
            ProgressView()
                .controlSize(.small)

            VStack(alignment: .leading, spacing: 1) {
                Text(controller.reconnectStatusMessage ?? L10n.tr("pane.reconnecting.default"))
                    .font(.caption.weight(.semibold))
                Text(L10n.tr("pane.reconnecting.subtitle"))
                    .font(.caption2)
                    .foregroundStyle(.secondary)
            }

            Spacer(minLength: 8)

            Button(L10n.tr("common.stop")) {
                coordinator.cancelAutoReconnect(sessionId: sessionId)
            }
            .buttonStyle(.bordered)
            .controlSize(.small)
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 9)
        .background(.regularMaterial)
        .clipShape(RoundedRectangle(cornerRadius: 10))
        .overlay(
            RoundedRectangle(cornerRadius: 10)
                .stroke(Color.accentColor.opacity(0.55), lineWidth: 1)
        )
        .shadow(color: .black.opacity(0.28), radius: 10, y: 4)
    }

    private var disconnectedPlaceholder: some View {
        VStack(spacing: 10) {
            Text(L10n.tr("pane.not_connected"))
                .font(.callout)
                .foregroundStyle(.secondary)
            Button(L10n.tr("pane.connect")) {
                coordinator.reconnectSession(sessionId: sessionId)
            }
            .buttonStyle(.borderedProminent)
        }
    }
}
