import AppKit
import ZDMCPTermCore
import SwiftUI

struct SplitPaneView: View {
    @Bindable var coordinator: AppCoordinator
    let tabId: UUID
    let node: SplitNode
    let focusedPaneId: UUID

    var body: some View {
        switch node {
        case .leaf(let paneId, let sessionId):
            TerminalPaneView(
                coordinator: coordinator,
                tabId: tabId,
                paneId: paneId,
                sessionId: sessionId,
                isFocused: paneId == focusedPaneId,
                isMultiPane: (coordinator.tab(byId: tabId)?.rootNode.paneCount ?? 1) > 1
            )

        case .split(let splitId, let axis, let ratio, let first, let second):
            GeometryReader { geo in
                let dividerThickness: CGFloat = 5
                switch axis {
                case .horizontal:
                    let totalWidth = max(1, geo.size.width - dividerThickness)
                    let firstWidth = totalWidth * ratio
                    let secondWidth = max(1, totalWidth - firstWidth)
                    HStack(spacing: 0) {
                        SplitPaneView(
                            coordinator: coordinator,
                            tabId: tabId,
                            node: first,
                            focusedPaneId: focusedPaneId
                        )
                        .frame(width: firstWidth)

                        SplitDividerHandle(axis: .horizontal) { delta in
                            let newRatio = (firstWidth + delta) / totalWidth
                            coordinator.updateSplitRatio(splitId: splitId, ratio: newRatio, inTab: tabId)
                        }

                        SplitPaneView(
                            coordinator: coordinator,
                            tabId: tabId,
                            node: second,
                            focusedPaneId: focusedPaneId
                        )
                        .frame(width: secondWidth)
                    }

                case .vertical:
                    let totalHeight = max(1, geo.size.height - dividerThickness)
                    let firstHeight = totalHeight * ratio
                    let secondHeight = max(1, totalHeight - firstHeight)
                    VStack(spacing: 0) {
                        SplitPaneView(
                            coordinator: coordinator,
                            tabId: tabId,
                            node: first,
                            focusedPaneId: focusedPaneId
                        )
                        .frame(height: firstHeight)

                        SplitDividerHandle(axis: .vertical) { delta in
                            let newRatio = (firstHeight + delta) / totalHeight
                            coordinator.updateSplitRatio(splitId: splitId, ratio: newRatio, inTab: tabId)
                        }

                        SplitPaneView(
                            coordinator: coordinator,
                            tabId: tabId,
                            node: second,
                            focusedPaneId: focusedPaneId
                        )
                        .frame(height: secondHeight)
                    }
                }
            }
        }
    }
}

private struct SplitDividerHandle: View {
    let axis: SplitAxis
    let onDragDelta: (CGFloat) -> Void

    @State private var isHovering = false

    var body: some View {
        Rectangle()
            .fill(isHovering ? Color.accentColor.opacity(0.6) : Color(nsColor: .separatorColor))
            .frame(
                width: axis == .horizontal ? 5 : nil,
                height: axis == .vertical ? 5 : nil
            )
            .contentShape(Rectangle())
            .onHover { hovering in
                isHovering = hovering
                if hovering {
                    if axis == .horizontal {
                        NSCursor.resizeLeftRight.push()
                    } else {
                        NSCursor.resizeUpDown.push()
                    }
                } else {
                    NSCursor.pop()
                }
            }
            .gesture(
                DragGesture(minimumDistance: 1)
                    .onChanged { value in
                        let delta = axis == .horizontal ? value.translation.width : value.translation.height
                        onDragDelta(delta)
                    }
            )
    }
}
