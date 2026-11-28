import Foundation
import Observation

/// Decision returned by the user for a dedicated special key MCP authorization request.
/// Completely independent from general MCP command execution approvals (`MCPApprovalManager`).
public enum SpecialKeyApprovalDecision: Sendable, Equatable {
    case approvedOnce
    case approvedForDuration(minutes: Int)
    case approvedUntilAppExit
    case rejected(reason: String)
    case timedOut
}

/// Interactive authorization request raised exclusively when MCP requests an ungranted special key slot (1..3).
public struct SpecialKeyApprovalRequest: Identifiable, Sendable, Equatable {
    public let id: UUID
    public let createdAt: Date
    public let slot: Int
    public let keyLabel: String
    public let maskedPreview: String
    public let targetTerminalId: UUID?
    public let targetName: String
    public let targetGroup: String?
    public let targetKind: TerminalKind?
    public let reasons: [String]
    public let timeoutSeconds: Int
    public let isPreApproval: Bool
    public let requestedDurationMinutes: Int?

    public init(
        id: UUID = UUID(),
        createdAt: Date = Date(),
        slot: Int,
        keyLabel: String,
        maskedPreview: String,
        targetTerminalId: UUID? = nil,
        targetName: String,
        targetGroup: String? = nil,
        targetKind: TerminalKind? = nil,
        reasons: [String],
        timeoutSeconds: Int = 60,
        isPreApproval: Bool = false,
        requestedDurationMinutes: Int? = nil
    ) {
        self.id = id
        self.createdAt = createdAt
        self.slot = slot
        self.keyLabel = keyLabel
        self.maskedPreview = maskedPreview
        self.targetTerminalId = targetTerminalId
        self.targetName = targetName
        self.targetGroup = targetGroup
        self.targetKind = targetKind
        self.reasons = reasons
        self.timeoutSeconds = timeoutSeconds
        self.isPreApproval = isPreApproval
        self.requestedDurationMinutes = requestedDurationMinutes
    }
}

/// Dedicated approval queue for ephemeral special keys (slots 1..3).
/// Kept strictly separate from `MCPApprovalManager` so general MCP execution policies
/// (e.g. Auto-Approve / Always Allow) never override or mix with per-key duration grants.
@MainActor
@Observable
public final class SpecialKeyApprovalManager {
    public private(set) var pendingRequests: [SpecialKeyApprovalRequest] = []

    /// Default timed duration shown in the special key approval dialog (independent of MCP policy).
    public var defaultGrantMinutes: Int = 60

    public var onApprovalRequested: ((SpecialKeyApprovalRequest) -> Void)?
    public var onApprovalResolved: ((SpecialKeyApprovalRequest, SpecialKeyApprovalDecision) -> Void)?

    private var continuations: [UUID: CheckedContinuation<SpecialKeyApprovalDecision, Never>] = [:]
    private var timeoutTasks: [UUID: Task<Void, Never>] = [:]

    public init(defaultGrantMinutes: Int = 60) {
        self.defaultGrantMinutes = max(1, defaultGrantMinutes)
    }

    public func requestApproval(_ request: SpecialKeyApprovalRequest) async -> SpecialKeyApprovalDecision {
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
        resolve(requestId: requestId, decision: .approvedOnce)
    }

    public func approveForDuration(requestId: UUID, minutes: Int) {
        resolve(requestId: requestId, decision: .approvedForDuration(minutes: max(1, minutes)))
    }

    public func approveUntilAppExit(requestId: UUID) {
        resolve(requestId: requestId, decision: .approvedUntilAppExit)
    }

    public func reject(requestId: UUID, reason: String? = nil) {
        resolve(requestId: requestId, decision: .rejected(reason: reason ?? L10n.tr("approval.default_reject_key")))
    }

    private func resolve(requestId: UUID, decision: SpecialKeyApprovalDecision) {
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
}
