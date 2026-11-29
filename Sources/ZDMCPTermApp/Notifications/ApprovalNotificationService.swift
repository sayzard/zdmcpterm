import AppKit
import Foundation
import SwiftUI
import UserNotifications
import ZDMCPTermCore

/// Delivers macOS Notification Center banners, sound alerts, Dock badges, and an automatic
/// non-activating top-right HUD banner fallback (when Notification Center permission is off)
/// whenever MCP or Special Key approval dialogs appear.
@MainActor
final class ApprovalNotificationService: NSObject, UNUserNotificationCenterDelegate {
    static let shared = ApprovalNotificationService()

    var onActivateTerminal: ((UUID?) -> Void)?
    private var isConfigured = false
    private var fallbackBanners: [String: NSPanel] = [:]
    private var fallbackDismissTasks: [String: Task<Void, Never>] = [:]

    private static let categoryIdentifier = "ZDMCPTERM_APPROVAL_REQUEST"
    private static let actionOpenIdentifier = "ZDMCPTERM_OPEN_WINDOW"

    private override init() {
        super.init()
    }

    /// `UNUserNotificationCenter.current()` requires a valid `.app` bundle proxy and throws an ObjC exception
    /// if called from `swift test` or an unbundled CLI binary.
    private var isRunningInAppBundle: Bool {
        Bundle.main.bundleURL.pathExtension.lowercased() == "app"
            && Bundle.main.bundleIdentifier != nil
    }

    func configure(onActivateTerminal: @escaping (UUID?) -> Void) {
        self.onActivateTerminal = onActivateTerminal
        guard isRunningInAppBundle, !isConfigured else { return }
        isConfigured = true

        let center = UNUserNotificationCenter.current()
        center.delegate = self

        let openAction = UNNotificationAction(
            identifier: Self.actionOpenIdentifier,
            title: L10n.tr("notification.action.review"),
            options: [.foreground]
        )
        let category = UNNotificationCategory(
            identifier: Self.categoryIdentifier,
            actions: [openAction],
            intentIdentifiers: [],
            options: []
        )
        center.setNotificationCategories([category])

        Task {
            _ = try? await center.requestAuthorization(options: [.alert, .sound, .badge])
        }
    }

    func updateDockBadge(pendingCount: Int) {
        NSApp.dockTile.badgeLabel = pendingCount > 0 ? "\(pendingCount)" : nil
        NSApp.dockTile.display()
    }

    func notifyMCPApproval(_ request: MCPApprovalRequest, pendingCount: Int) {
        updateDockBadge(pendingCount: pendingCount)

        let title = request.isPreApproval
            ? L10n.tr("approval.mcp.pre_title")
            : L10n.tr("approval.mcp.exec_title")

        let groupSuffix = request.targetGroup.map { " (\($0))" } ?? ""
        let subtitle = "\(request.targetName)\(groupSuffix) · \(request.toolName)"
        let singleLinePreview = request.commandPreview
            .replacingOccurrences(of: "\n", with: " ")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        let truncatedPreview = singleLinePreview.count > 160
            ? String(singleLinePreview.prefix(157)) + "..."
            : singleLinePreview
        let body = truncatedPreview.isEmpty
            ? L10n.tr("notification.click_hint")
            : truncatedPreview

        deliverNotification(
            identifier: notificationIdentifier(for: request.id),
            title: title,
            subtitle: subtitle,
            body: body,
            accentColor: .orange,
            profileId: request.targetTerminalId
        )
    }

    func notifySpecialKeyApproval(_ request: SpecialKeyApprovalRequest, pendingCount: Int) {
        updateDockBadge(pendingCount: pendingCount)

        let title = request.isPreApproval
            ? L10n.tr("approval.key.pre_title")
            : L10n.tr("approval.key.exec_title")

        let groupSuffix = request.targetGroup.map { " (\($0))" } ?? ""
        let subtitle = "\(request.targetName)\(groupSuffix) · \(L10n.tr("approval.key.badge", request.slot))"
        let body = request.maskedPreview
            .replacingOccurrences(of: "\n", with: " · ")
            .trimmingCharacters(in: .whitespacesAndNewlines)

        deliverNotification(
            identifier: notificationIdentifier(for: request.id),
            title: title,
            subtitle: subtitle,
            body: body,
            accentColor: .indigo,
            profileId: request.targetTerminalId
        )
    }

    func dismissNotification(forRequestId requestId: UUID, pendingCount: Int) {
        updateDockBadge(pendingCount: pendingCount)
        let id = notificationIdentifier(for: requestId)
        closeFallbackBanner(identifier: id)

        guard isRunningInAppBundle else { return }
        let center = UNUserNotificationCenter.current()
        center.removePendingNotificationRequests(withIdentifiers: [id])
        center.removeDeliveredNotifications(withIdentifiers: [id])
    }

    enum TestNotificationResult: Sendable {
        case sent
        case sentViaFallbackBanner
        case unavailableInCLI
    }

    func sendTestNotification() async -> TestNotificationResult {
        let testId = "zdmcpterm-test-\(UUID().uuidString)"
        let title = L10n.tr("notification.test.title")
        let body = L10n.tr("notification.test.body")

        guard isRunningInAppBundle else {
            showFallbackBanner(
                identifier: testId,
                title: title,
                subtitle: "zdmcpterm",
                body: body,
                accentColor: .orange,
                profileId: nil,
                autoDismissSeconds: 6
            )
            return .unavailableInCLI
        }

        let center = UNUserNotificationCenter.current()
        let settings = await center.notificationSettings()
        var status = settings.authorizationStatus
        if status == .notDetermined {
            let granted = (try? await center.requestAuthorization(options: [.alert, .sound, .badge])) ?? false
            status = granted ? .authorized : .denied
        }

        let refreshed = await center.notificationSettings()
        let canShowSystemBanner = (status == .authorized || status == .provisional)
            && refreshed.alertSetting == .enabled

        if canShowSystemBanner {
            let content = UNMutableNotificationContent()
            content.title = title
            content.body = body
            content.sound = .default
            content.categoryIdentifier = Self.categoryIdentifier
            content.interruptionLevel = .timeSensitive

            let req = UNNotificationRequest(identifier: testId, content: content, trigger: nil)
            try? await center.add(req)
            return .sent
        } else {
            showFallbackBanner(
                identifier: testId,
                title: title,
                subtitle: "zdmcpterm",
                body: body,
                accentColor: .orange,
                profileId: nil,
                autoDismissSeconds: 6
            )
            return .sentViaFallbackBanner
        }
    }

    func openSystemNotificationSettings() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.Notifications-Settings.extension") {
            NSWorkspace.shared.open(url)
        }
    }

    // MARK: - Private Delivery

    private func notificationIdentifier(for requestId: UUID) -> String {
        "zdmcpterm-approval-\(requestId.uuidString)"
    }

    private func deliverNotification(
        identifier: String,
        title: String,
        subtitle: String,
        body: String,
        accentColor: Color,
        profileId: UUID?
    ) {
        guard isRunningInAppBundle else {
            showFallbackBanner(
                identifier: identifier,
                title: title,
                subtitle: subtitle,
                body: body,
                accentColor: accentColor,
                profileId: profileId
            )
            return
        }

        let profileIdString = profileId?.uuidString
        Task { @MainActor in
            let center = UNUserNotificationCenter.current()
            var status = await center.notificationSettings().authorizationStatus
            if status == .notDetermined {
                let granted = (try? await center.requestAuthorization(options: [.alert, .sound, .badge])) ?? false
                status = granted ? .authorized : .denied
            }

            let latestSettings = await center.notificationSettings()
            let canShowSystemBanner = (status == .authorized || status == .provisional)
                && latestSettings.alertSetting == .enabled

            if canShowSystemBanner {
                let content = UNMutableNotificationContent()
                content.title = title
                content.subtitle = subtitle
                content.body = body
                content.sound = .default
                content.categoryIdentifier = Self.categoryIdentifier
                content.interruptionLevel = .timeSensitive
                if let profileIdString {
                    content.userInfo = ["profileId": profileIdString]
                }

                let notificationRequest = UNNotificationRequest(
                    identifier: identifier,
                    content: content,
                    trigger: nil
                )
                try? await center.add(notificationRequest)
            } else {
                // Automatic top-right non-activating HUD banner when macOS Notification Center
                // permission was dismissed/disabled or banners are turned off for zdmcpterm.
                self.showFallbackBanner(
                    identifier: identifier,
                    title: title,
                    subtitle: subtitle,
                    body: body,
                    accentColor: accentColor,
                    profileId: profileId
                )
            }
        }
    }

    // MARK: - Non-Activating Top-Right Floating Toast Fallback

    private func showFallbackBanner(
        identifier: String,
        title: String,
        subtitle: String,
        body: String,
        accentColor: Color,
        profileId: UUID?,
        autoDismissSeconds: TimeInterval = 15
    ) {
        closeFallbackBanner(identifier: identifier)

        (NSSound(named: NSSound.Name("Glass")) ?? NSSound(named: NSSound.Name("Ping")))?.play()

        let width: CGFloat = 360
        let height: CGFloat = 92
        let targetScreen = screenContainingMouse() ?? NSScreen.main ?? NSScreen.screens.first
        let visibleFrame = targetScreen?.visibleFrame ?? NSRect(x: 0, y: 0, width: 1440, height: 900)

        let stackIndex = CGFloat(fallbackBanners.count)
        let originX = visibleFrame.maxX - width - 16
        let originY = visibleFrame.maxY - height - 12 - (stackIndex * (height + 8))
        let panelRect = NSRect(x: originX, y: originY, width: width, height: height)

        let panel = NSPanel(
            contentRect: panelRect,
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        panel.level = .statusBar
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .transient, .ignoresCycle]
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = true
        panel.hidesOnDeactivate = false
        panel.isMovableByWindowBackground = false
        panel.isReleasedWhenClosed = false

        let profileIdStr = profileId?.uuidString
        let toastView = FallbackApprovalBannerView(
            title: title,
            subtitle: subtitle,
            bodyText: body,
            accentColor: accentColor,
            onActivate: { [weak self] in
                self?.closeFallbackBanner(identifier: identifier)
                self?.handleNotificationActivation(profileIdString: profileIdStr)
            },
            onClose: { [weak self] in
                self?.closeFallbackBanner(identifier: identifier)
            }
        )

        panel.contentView = NSHostingView(rootView: toastView)
        panel.alphaValue = 0
        panel.orderFrontRegardless()

        NSAnimationContext.runAnimationGroup { ctx in
            ctx.duration = 0.18
            panel.animator().alphaValue = 1.0
        }

        fallbackBanners[identifier] = panel
        fallbackDismissTasks[identifier] = Task { @MainActor [weak self] in
            try? await Task.sleep(nanoseconds: UInt64(autoDismissSeconds * 1_000_000_000))
            guard !Task.isCancelled else { return }
            self?.closeFallbackBanner(identifier: identifier)
        }
    }

    private func closeFallbackBanner(identifier: String) {
        fallbackDismissTasks.removeValue(forKey: identifier)?.cancel()
        if let panel = fallbackBanners.removeValue(forKey: identifier) {
            panel.orderOut(nil)
            panel.close()
        }
    }

    private func screenContainingMouse() -> NSScreen? {
        let mouse = NSEvent.mouseLocation
        return NSScreen.screens.first { NSMouseInRect(mouse, $0.frame, false) }
    }

    private func handleNotificationActivation(profileIdString: String?) {
        NSApp.activate(ignoringOtherApps: true)
        for window in NSApp.windows where window.canBecomeMain {
            if window.isMiniaturized {
                window.deminiaturize(nil)
            }
            window.makeKeyAndOrderFront(nil)
        }
        let uuid = profileIdString.flatMap(UUID.init(uuidString:))
        onActivateTerminal?(uuid)
    }

    // MARK: - UNUserNotificationCenterDelegate

    nonisolated func userNotificationCenter(
        _ center: UNUserNotificationCenter,
        willPresent notification: UNNotification,
        withCompletionHandler completionHandler: @escaping (UNNotificationPresentationOptions) -> Void
    ) {
        completionHandler([.banner, .list, .sound])
    }

    nonisolated func userNotificationCenter(
        _ center: UNUserNotificationCenter,
        didReceive response: UNNotificationResponse,
        withCompletionHandler completionHandler: @escaping () -> Void
    ) {
        let profileIdString = response.notification.request.content.userInfo["profileId"] as? String
        completionHandler()
        Task { @MainActor in
            ApprovalNotificationService.shared.handleNotificationActivation(profileIdString: profileIdString)
        }
    }
}

private struct FallbackApprovalBannerView: View {
    let title: String
    let subtitle: String
    let bodyText: String
    let accentColor: Color
    let onActivate: () -> Void
    let onClose: () -> Void

    @State private var isHovering = false

    var body: some View {
        HStack(alignment: .top, spacing: 10) {
            ZStack {
                RoundedRectangle(cornerRadius: 8)
                    .fill(accentColor.opacity(0.2))
                    .frame(width: 34, height: 34)
                Image(systemName: "exclamationmark.shield.fill")
                    .font(.system(size: 16, weight: .semibold))
                    .foregroundStyle(accentColor)
            }
            .padding(.top, 2)

            VStack(alignment: .leading, spacing: 2) {
                HStack(spacing: 6) {
                    Text(title)
                        .font(.system(size: 12.5, weight: .semibold))
                        .foregroundStyle(.primary)
                        .lineLimit(1)
                    Spacer(minLength: 4)
                    Text("zdmcpterm")
                        .font(.system(size: 10, weight: .medium))
                        .foregroundStyle(.tertiary)
                }

                Text(subtitle)
                    .font(.system(size: 11, weight: .medium))
                    .foregroundStyle(.secondary)
                    .lineLimit(1)

                Text(bodyText)
                    .font(.system(size: 11, design: .monospaced))
                    .foregroundStyle(.primary.opacity(0.88))
                    .lineLimit(2)
            }

            if isHovering {
                Button(action: onClose) {
                    Image(systemName: "xmark.circle.fill")
                        .font(.system(size: 14))
                        .foregroundStyle(.secondary)
                }
                .buttonStyle(.plain)
            }
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 10)
        .frame(width: 360, height: 92, alignment: .leading)
        .background(ApprovalCardMouseShield())
        .background(.regularMaterial)
        .clipShape(RoundedRectangle(cornerRadius: 14))
        .overlay(
            RoundedRectangle(cornerRadius: 14)
                .stroke(accentColor.opacity(0.65), lineWidth: 1.2)
        )
        .contentShape(Rectangle())
        .onHover { isHovering = $0 }
        .onTapGesture {
            onActivate()
        }
    }
}
