import Foundation
import Observation

public enum MCPApprovalDecision: Sendable, Equatable {
    case approvedOnce
    case approvedForSession(minutes: Int)
    case approvedAlways
    case rejected(reason: String)
    case timedOut
}

public struct MCPApprovalRequest: Identifiable, Sendable, Equatable {
    public let id: UUID
    public let createdAt: Date
    public let toolName: String
    public let targetTerminalId: UUID?
    public let targetName: String
    public let targetGroup: String?
    public let targetKind: TerminalKind?
    public let commandPreview: String
    public let reasons: [String]
    public let timeoutSeconds: Int
    public let isPreApproval: Bool
    public let requestedDurationMinutes: Int?

    public init(
        id: UUID = UUID(),
        createdAt: Date = Date(),
        toolName: String,
        targetTerminalId: UUID? = nil,
        targetName: String,
        targetGroup: String? = nil,
        targetKind: TerminalKind? = nil,
        commandPreview: String,
        reasons: [String],
        timeoutSeconds: Int = 60,
        isPreApproval: Bool = false,
        requestedDurationMinutes: Int? = nil
    ) {
        self.id = id
        self.createdAt = createdAt
        self.toolName = toolName
        self.targetTerminalId = targetTerminalId
        self.targetName = targetName
        self.targetGroup = targetGroup
        self.targetKind = targetKind
        self.commandPreview = commandPreview
        self.reasons = reasons
        self.timeoutSeconds = timeoutSeconds
        self.isPreApproval = isPreApproval
        self.requestedDurationMinutes = requestedDurationMinutes
    }
}

@MainActor
@Observable
public final class MCPApprovalManager {
    public private(set) var pendingRequests: [MCPApprovalRequest] = []
    public private(set) var activityLog: [MCPActivityEntry] = []

    /// Optional callback invoked whenever a new interactive approval is queued (e.g. bounce macOS Dock icon).
    public var onApprovalRequested: ((MCPApprovalRequest) -> Void)?

    /// Optional callback invoked whenever a pending approval finishes (approved, rejected, OR timed out).
    public var onApprovalResolved: ((MCPApprovalRequest, MCPApprovalDecision) -> Void)?

    private var continuations: [UUID: CheckedContinuation<MCPApprovalDecision, Never>] = [:]
    private var timeoutTasks: [UUID: Task<Void, Never>] = [:]
    private var temporaryGrants: [UUID: Date] = [:]
    private var singleUseGrants: Set<UUID> = []
    private let maxActivityEntries = 300

    public init() {}

    public func hasActiveTemporaryGrant(for terminalId: UUID?) -> Bool {
        guard let terminalId else { return false }
        if singleUseGrants.contains(terminalId) {
            return true
        }
        guard let expiresAt = temporaryGrants[terminalId] else { return false }
        if expiresAt > Date() {
            return true
        }
        temporaryGrants.removeValue(forKey: terminalId)
        return false
    }

    public func hasSingleUseGrant(for terminalId: UUID?) -> Bool {
        guard let terminalId else { return false }
        return singleUseGrants.contains(terminalId)
    }

    @discardableResult
    public func consumeSingleUseGrantIfNeeded(for terminalId: UUID?) -> Bool {
        guard let terminalId else { return false }
        return singleUseGrants.remove(terminalId) != nil
    }

    /// Pure read-only lookup safe to call from SwiftUI view bodies.
    public func temporaryGrantExpiration(for terminalId: UUID?) -> Date? {
        guard let terminalId, let expiresAt = temporaryGrants[terminalId], expiresAt > Date() else {
            return nil
        }
        return expiresAt
    }

    public func revokeTemporaryGrants() {
        temporaryGrants.removeAll()
        singleUseGrants.removeAll()
    }

    public func requestApproval(_ request: MCPApprovalRequest) async -> MCPApprovalDecision {
        pendingRequests.append(request)
        onApprovalRequested?(request)

        return await withCheckedContinuation { continuation in
            continuations[request.id] = continuation
            let timeout = max(request.timeoutSeconds, 1)
            timeoutTasks[request.id] = Task { @MainActor [weak self] in
                try? await Task.sleep(nanoseconds: UInt64(timeout) * 1_000_000_000)
                self?.resolve(requestId: request.id, decision: .timedOut)
            }
        }
    }

    public func approveOnce(requestId: UUID) {
        if let req = pendingRequests.first(where: { $0.id == requestId }),
           req.isPreApproval,
           let terminalId = req.targetTerminalId
        {
            singleUseGrants.insert(terminalId)
        }
        resolve(requestId: requestId, decision: .approvedOnce)
    }

    public func approveTemporarily(requestId: UUID, minutes: Int = 10) {
        let clampedMinutes = max(1, minutes)
        if let req = pendingRequests.first(where: { $0.id == requestId }), let terminalId = req.targetTerminalId {
            singleUseGrants.remove(terminalId)
            temporaryGrants[terminalId] = Date().addingTimeInterval(Double(clampedMinutes) * 60.0)
        }
        resolve(requestId: requestId, decision: .approvedForSession(minutes: clampedMinutes))
    }

    public func approveAlways(requestId: UUID) {
        resolve(requestId: requestId, decision: .approvedAlways)
    }

    public func reject(requestId: UUID, reason: String? = nil) {
        resolve(requestId: requestId, decision: .rejected(reason: reason ?? L10n.tr("approval.default_reject_mcp")))
    }

    private func resolve(requestId: UUID, decision: MCPApprovalDecision) {
        timeoutTasks.removeValue(forKey: requestId)?.cancel()
        let resolvedRequest = pendingRequests.first { $0.id == requestId }
        pendingRequests.removeAll { $0.id == requestId }
        if let resolvedRequest {
            onApprovalResolved?(resolvedRequest, decision)
        }
        if let cont = continuations.removeValue(forKey: requestId) {
            cont.resume(returning: decision)
        }
    }

    public func recordActivity(_ entry: MCPActivityEntry) {
        activityLog.insert(entry, at: 0)
        if activityLog.count > maxActivityEntries {
            activityLog.removeLast(activityLog.count - maxActivityEntries)
        }
    }

    public func clearActivityLog() {
        activityLog.removeAll()
    }
}
