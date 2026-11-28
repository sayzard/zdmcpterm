import Foundation

public enum SplitAxis: String, Codable, Sendable {
    case horizontal // left / right
    case vertical   // top / bottom
}

public indirect enum SplitNode: Identifiable, Equatable, Sendable {
    case leaf(paneId: UUID, sessionId: UUID)
    case split(id: UUID, axis: SplitAxis, ratio: Double, first: SplitNode, second: SplitNode)

    public var id: UUID {
        switch self {
        case .leaf(let paneId, _): paneId
        case .split(let id, _, _, _, _): id
        }
    }

    public var allPaneIds: [UUID] {
        switch self {
        case .leaf(let paneId, _): [paneId]
        case .split(_, _, _, let first, let second): first.allPaneIds + second.allPaneIds
        }
    }

    public var allSessionIds: [UUID] {
        switch self {
        case .leaf(_, let sessionId): [sessionId]
        case .split(_, _, _, let first, let second): first.allSessionIds + second.allSessionIds
        }
    }

    public var paneCount: Int {
        allPaneIds.count
    }

    public func sessionId(for paneId: UUID) -> UUID? {
        switch self {
        case .leaf(let id, let sessionId):
            return id == paneId ? sessionId : nil
        case .split(_, _, _, let first, let second):
            return first.sessionId(for: paneId) ?? second.sessionId(for: paneId)
        }
    }

    public func firstPaneId(for sessionId: UUID) -> UUID? {
        switch self {
        case .leaf(let paneId, let sId):
            return sId == sessionId ? paneId : nil
        case .split(_, _, _, let first, let second):
            return first.firstPaneId(for: sessionId) ?? second.firstPaneId(for: sessionId)
        }
    }

    public func splitting(
        paneId: UUID,
        axis: SplitAxis,
        newPaneId: UUID = UUID(),
        newSessionId: UUID,
        ratio: Double = 0.5
    ) -> SplitNode {
        let clamped = Self.clampRatio(ratio)
        switch self {
        case .leaf(let id, _):
            if id == paneId {
                return .split(
                    id: UUID(),
                    axis: axis,
                    ratio: clamped,
                    first: self,
                    second: .leaf(paneId: newPaneId, sessionId: newSessionId)
                )
            }
            return self
        case .split(let id, let splitAxis, let splitRatio, let first, let second):
            return .split(
                id: id,
                axis: splitAxis,
                ratio: splitRatio,
                first: first.splitting(paneId: paneId, axis: axis, newPaneId: newPaneId, newSessionId: newSessionId, ratio: clamped),
                second: second.splitting(paneId: paneId, axis: axis, newPaneId: newPaneId, newSessionId: newSessionId, ratio: clamped)
            )
        }
    }

    public func removing(paneId: UUID) -> SplitNode? {
        switch self {
        case .leaf(let id, _):
            return id == paneId ? nil : self
        case .split(let id, let axis, let ratio, let first, let second):
            let newFirst = first.removing(paneId: paneId)
            let newSecond = second.removing(paneId: paneId)
            switch (newFirst, newSecond) {
            case (nil, nil): return nil
            case (let f?, nil): return f
            case (nil, let s?): return s
            case (let f?, let s?):
                return .split(id: id, axis: axis, ratio: ratio, first: f, second: s)
            }
        }
    }

    public func updatingRatio(splitId: UUID, ratio: Double) -> SplitNode {
        let clamped = Self.clampRatio(ratio)
        switch self {
        case .leaf:
            return self
        case .split(let id, let axis, let currentRatio, let first, let second):
            return .split(
                id: id,
                axis: axis,
                ratio: id == splitId ? clamped : currentRatio,
                first: first.updatingRatio(splitId: splitId, ratio: clamped),
                second: second.updatingRatio(splitId: splitId, ratio: clamped)
            )
        }
    }

    public func replacingSession(paneId: UUID, newSessionId: UUID) -> SplitNode {
        switch self {
        case .leaf(let id, let sessionId):
            return .leaf(paneId: id, sessionId: id == paneId ? newSessionId : sessionId)
        case .split(let id, let axis, let ratio, let first, let second):
            return .split(
                id: id,
                axis: axis,
                ratio: ratio,
                first: first.replacingSession(paneId: paneId, newSessionId: newSessionId),
                second: second.replacingSession(paneId: paneId, newSessionId: newSessionId)
            )
        }
    }

    public func neighborPaneId(from currentPaneId: UUID, offset: Int) -> UUID? {
        let panes = allPaneIds
        guard panes.count > 1, let idx = panes.firstIndex(of: currentPaneId) else { return nil }
        let nextIndex = (idx + offset + panes.count) % panes.count
        return panes[nextIndex]
    }

    public static func clampRatio(_ value: Double) -> Double {
        min(max(value, 0.15), 0.85)
    }
}

public struct WorkspaceTab: Identifiable, Equatable, Sendable {
    public let id: UUID
    public var customTitle: String?
    public var rootNode: SplitNode
    public var focusedPaneId: UUID

    public init(
        id: UUID = UUID(),
        customTitle: String? = nil,
        sessionId: UUID,
        paneId: UUID = UUID()
    ) {
        self.id = id
        self.customTitle = customTitle
        self.rootNode = .leaf(paneId: paneId, sessionId: sessionId)
        self.focusedPaneId = paneId
    }

    public init(
        id: UUID = UUID(),
        customTitle: String? = nil,
        rootNode: SplitNode,
        focusedPaneId: UUID
    ) {
        self.id = id
        self.customTitle = customTitle
        self.rootNode = rootNode
        self.focusedPaneId = focusedPaneId
    }

    public var focusedSessionId: UUID? {
        rootNode.sessionId(for: focusedPaneId) ?? rootNode.allSessionIds.first
    }
}
