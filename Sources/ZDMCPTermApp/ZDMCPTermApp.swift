import AppKit
import SwiftUI
import ZDMCPTermCore

final class ZDMCPTermAppDelegate: NSObject, NSApplicationDelegate {
    func applicationDidFinishLaunching(_ notification: Notification) {
        // Ensure app activates properly whether launched from .app bundle or `swift run`
        NSApp.setActivationPolicy(.regular)
        NSApp.activate(ignoringOtherApps: true)
        // Pasted image files from an earlier run: its shells are gone, so nothing can read them.
        PastedImageStaging.removeAllFiles()
        // Connection-sharing sockets of SSH sessions from an earlier run, which are gone too.
        SSHConnectionSharing.removeAllSockets()
    }

    func applicationWillTerminate(_ notification: Notification) {
        // The app's shells end with it, so no program can still read a pasted image file.
        PastedImageStaging.removeAllFiles()
        SSHConnectionSharing.removeAllSockets()
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        true
    }
}

@main
struct ZDMCPTermApp: App {
    @NSApplicationDelegateAdaptor(ZDMCPTermAppDelegate.self) private var appDelegate
    @State private var coordinator = AppCoordinator()

    init() {
        // Reduce macOS default tooltip delay (~1.5s) to 200ms across the entire app
        UserDefaults.standard.set(200, forKey: "NSInitialToolTipDelay")
    }

    var body: some Scene {
        WindowGroup("zdmcpterm") {
            MainWindowView(coordinator: coordinator)
                .frame(minWidth: 960, minHeight: 620)
                .onAppear {
                    coordinator.bootstrapIfNeeded()
                }
        }
        .windowStyle(.titleBar)
        .windowToolbarStyle(.unified(showsTitle: false))
        .commands {
            CommandGroup(replacing: .newItem) {
                Button(L10n.tr("menu.new_terminal")) {
                    coordinator.presentNewProfileSheet(inGroupId: coordinator.activeGroupId)
                }
                .keyboardShortcut("t", modifiers: .command)

                Button(L10n.tr("menu.new_local_tab")) {
                    coordinator.quickNewLocalTerminal()
                }
                .keyboardShortcut("t", modifiers: [.command, .shift])

                Button(L10n.tr("menu.new_group")) {
                    coordinator.presentNewGroupSheet()
                }
                .keyboardShortcut("g", modifiers: [.command, .shift])

                Button(L10n.tr("menu.move_group_up")) {
                    coordinator.moveSelectedGroup(offset: -1)
                }
                .keyboardShortcut(.upArrow, modifiers: [.command, .option])

                Button(L10n.tr("menu.move_group_down")) {
                    coordinator.moveSelectedGroup(offset: 1)
                }
                .keyboardShortcut(.downArrow, modifiers: [.command, .option])

                Divider()

                Button(L10n.tr("menu.export_terminals")) {
                    coordinator.presentExportTerminalsSheet()
                }
                .keyboardShortcut("e", modifiers: [.command, .shift])

                Button(L10n.tr("menu.import_terminals")) {
                    coordinator.presentImportTerminalsSheet()
                }
                .keyboardShortcut("o", modifiers: [.command, .shift])

                Button(L10n.tr("menu.import_ssh_config")) {
                    coordinator.isShowingSSHImport = true
                }
                .keyboardShortcut("i", modifiers: [.command, .shift])

                Button(L10n.tr("menu.reset_terminals"), role: .destructive) {
                    coordinator.isShowingResetInventoryConfirm = true
                }

                Divider()

                Button(L10n.tr("menu.close")) {
                    coordinator.closeFocusedPane()
                }
                .keyboardShortcut("w", modifiers: .command)
            }

            CommandGroup(replacing: .pasteboard) {
                Button(L10n.tr("menu.cut")) {
                    coordinator.handleCutCommand()
                }
                .keyboardShortcut("x", modifiers: .command)

                Button(L10n.tr("menu.copy")) {
                    coordinator.handleCopyCommand()
                }
                .keyboardShortcut("c", modifiers: .command)

                Button(L10n.tr("menu.paste")) {
                    coordinator.handlePasteCommand()
                }
                .keyboardShortcut("v", modifiers: .command)

                Divider()

                Button(L10n.tr("menu.select_all")) {
                    coordinator.handleSelectAllCommand()
                }
                .keyboardShortcut("a", modifiers: .command)
            }

            CommandGroup(replacing: .textEditing) {
                Button(L10n.tr("menu.find")) {
                    coordinator.showFindBar()
                }
                .keyboardShortcut("f", modifiers: .command)

                Button(L10n.tr("menu.find_next")) {
                    coordinator.findNextInFocusedTerminal()
                }
                .keyboardShortcut("g", modifiers: .command)

                Button(L10n.tr("menu.find_previous")) {
                    coordinator.findPreviousInFocusedTerminal()
                }
            }

            CommandMenu(L10n.tr("menu.terminal")) {
                Button(L10n.tr("menu.reconnect")) {
                    coordinator.reconnectFocusedSession()
                }
                .keyboardShortcut("r", modifiers: .command)

                Divider()

                Button(L10n.tr("menu.split_right")) {
                    coordinator.splitFocusedPane(axis: .horizontal)
                }
                .keyboardShortcut("d", modifiers: .command)

                Button(L10n.tr("menu.split_down")) {
                    coordinator.splitFocusedPane(axis: .vertical)
                }
                .keyboardShortcut("d", modifiers: [.command, .shift])

                Button(L10n.tr("menu.next_pane")) {
                    coordinator.focusNextPane()
                }
                .keyboardShortcut("]", modifiers: [.command, .option])

                Button(L10n.tr("menu.prev_pane")) {
                    coordinator.focusPreviousPane()
                }
                .keyboardShortcut("[", modifiers: [.command, .option])

                Divider()

                Button(L10n.tr("menu.clear_screen")) {
                    coordinator.clearFocusedTerminal()
                }
                .keyboardShortcut("k", modifiers: .command)

                Button(L10n.tr("menu.broadcast_bar")) {
                    coordinator.toggleBroadcastBar()
                }
                .keyboardShortcut("b", modifiers: [.command, .shift])

                Divider()

                ForEach(SpecialKeyStore.validSlots, id: \.self) { slot in
                    Button(L10n.tr("menu.send_special_key", slot)) {
                        coordinator.triggerSpecialKey(slot: slot)
                    }
                    .keyboardShortcut(KeyEquivalent(Character("\(slot)")), modifiers: [.command, .option])
                }

                Button(L10n.tr("menu.special_keys_settings")) {
                    coordinator.presentSpecialKeysSheet()
                }
                .keyboardShortcut("k", modifiers: [.command, .option])

                Divider()

                Button(L10n.tr("menu.zoom_in")) {
                    coordinator.adjustFontSize(delta: 1)
                }
                .keyboardShortcut("+", modifiers: .command)

                Button(L10n.tr("menu.zoom_out")) {
                    coordinator.adjustFontSize(delta: -1)
                }
                .keyboardShortcut("-", modifiers: .command)

                Button(L10n.tr("menu.actual_size")) {
                    coordinator.resetFontSize()
                }
                .keyboardShortcut("0", modifiers: .command)
            }

            CommandMenu(L10n.tr("menu.tab")) {
                Button(L10n.tr("menu.prev_tab")) {
                    coordinator.selectAdjacentTab(offset: -1)
                }
                .keyboardShortcut("[", modifiers: [.command, .shift])

                Button(L10n.tr("menu.next_tab")) {
                    coordinator.selectAdjacentTab(offset: 1)
                }
                .keyboardShortcut("]", modifiers: [.command, .shift])

                Divider()

                ForEach(1...9, id: \.self) { index in
                    Button(L10n.tr("menu.tab_number", index)) {
                        coordinator.selectTab(atIndex: index - 1)
                    }
                    .keyboardShortcut(KeyEquivalent(Character("\(index)")), modifiers: .command)
                }
            }

            CommandMenu(L10n.tr("menu.mcp")) {
                Button(L10n.tr("menu.mcp_settings")) {
                    coordinator.isShowingMCPSettings = true
                }
                .keyboardShortcut(",", modifiers: [.command, .option])

                Button(L10n.tr("menu.activity_log")) {
                    coordinator.isShowingActivityDrawer.toggle()
                }
                .keyboardShortcut("m", modifiers: [.command, .shift])

                Button(L10n.tr("menu.appearance_settings")) {
                    coordinator.isShowingThemeSettings = true
                }
                .keyboardShortcut("t", modifiers: [.command, .option])
            }
        }
    }
}
