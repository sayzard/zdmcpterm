import AppKit
import GhosttyTerminal
import SwiftUI

/// Lightweight host container that mounts an existing `AppTerminalView` owned by `GhosttySessionController`.
/// Switching tabs or re-structuring split panes simply re-parents the view without destroying the live Metal surface or PTY.
final class TerminalHostContainerNSView: NSView {
    private weak var hostedTerminalView: GhosttyTerminal.TerminalView?

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        wantsLayer = true
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) has not been implemented")
    }

    func attach(_ terminalView: GhosttyTerminal.TerminalView, shouldFocus: Bool) {
        if hostedTerminalView === terminalView, terminalView.superview === self {
            terminalView.setSurfaceVisible(true)
            terminalView.fitToSize()
            if shouldFocus, window?.firstResponder !== terminalView {
                DispatchQueue.main.async { [weak terminalView] in
                    guard let terminalView, terminalView.window != nil else { return }
                    terminalView.window?.makeFirstResponder(terminalView)
                }
            }
            return
        }

        if let old = hostedTerminalView, old !== terminalView {
            old.setSurfaceVisible(false)
            if old.superview === self {
                old.removeFromSuperview()
            }
        }

        if terminalView.superview !== self {
            terminalView.removeFromSuperview()
            terminalView.translatesAutoresizingMaskIntoConstraints = false
            addSubview(terminalView)
            NSLayoutConstraint.activate([
                terminalView.topAnchor.constraint(equalTo: topAnchor),
                terminalView.leadingAnchor.constraint(equalTo: leadingAnchor),
                terminalView.trailingAnchor.constraint(equalTo: trailingAnchor),
                terminalView.bottomAnchor.constraint(equalTo: bottomAnchor),
            ])
        }

        hostedTerminalView = terminalView
        terminalView.setSurfaceVisible(true)
        layoutSubtreeIfNeeded()
        terminalView.fitToSize()

        if shouldFocus {
            DispatchQueue.main.async { [weak terminalView] in
                guard let terminalView, terminalView.window != nil else { return }
                terminalView.window?.makeFirstResponder(terminalView)
            }
        }
    }

    func detachHostedViewIfOwned() {
        guard let current = hostedTerminalView else { return }
        if current.superview === self {
            current.setSurfaceVisible(false)
            current.removeFromSuperview()
        }
        hostedTerminalView = nil
    }

    override func layout() {
        super.layout()
        hostedTerminalView?.fitToSize()
    }
}

struct TerminalContainerView: NSViewRepresentable {
    let controller: GhosttySessionController
    let isFocused: Bool

    func makeNSView(context: Context) -> TerminalHostContainerNSView {
        let host = TerminalHostContainerNSView(frame: .zero)
        host.attach(controller.terminalView, shouldFocus: isFocused)
        return host
    }

    func updateNSView(_ nsView: TerminalHostContainerNSView, context: Context) {
        nsView.attach(controller.terminalView, shouldFocus: isFocused)
    }

    static func dismantleNSView(_ nsView: TerminalHostContainerNSView, coordinator: ()) {
        nsView.detachHostedViewIfOwned()
    }
}
