import Foundation

public enum MCPActivityOutcome: String, Codable, Sendable {
    case succeeded
    case pendingApproval
    case approved
    case rejected
    case blocked
    case failed
}

public struct MCPActivityEntry: Identifiable, Codable, Sendable, Equatable {
    public let id: UUID
    public let timestamp: Date
    public let toolName: String
    public let targetDescription: String
    public let commandPreview: String?
    public var outcome: MCPActivityOutcome
    public var detail: String

    public init(
        id: UUID = UUID(),
        timestamp: Date = Date(),
        toolName: String,
        targetDescription: String,
        commandPreview: String? = nil,
        outcome: MCPActivityOutcome,
        detail: String
    ) {
        self.id = id
        self.timestamp = timestamp
        self.toolName = toolName
        self.targetDescription = targetDescription
        self.commandPreview = commandPreview
        self.outcome = outcome
        self.detail = detail
    }
}
