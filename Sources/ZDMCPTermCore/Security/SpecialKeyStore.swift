import Foundation
import Observation

/// Represents one ephemeral (in-memory only) special key slot (1, 2, or 3).
/// Values are NEVER persisted to disk and are discarded automatically when the app terminates.
public struct SpecialKeySlot: Identifiable, Sendable, Equatable {
    public let slot: Int
    public var label: String
    public var value: String
    public var appendEnter: Bool

    public var id: Int { slot }

    public init(
        slot: Int,
        label: String = "",
        value: String = "",
        appendEnter: Bool = false
    ) {
        self.slot = slot
        self.label = label
        self.value = value
        self.appendEnter = appendEnter
    }

    public var isConfigured: Bool {
        !value.isEmpty
    }

    public var trimmedLabel: String {
        label.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    public var displayName: String {
        let name = trimmedLabel
        return name.isEmpty ? L10n.tr("special_keys.default_name", slot) : name
    }

    /// Safe masked summary that never leaks the underlying secret value.
    public func maskedSummary(pressEnterOverride: Bool? = nil) -> String {
        let willEnter = pressEnterOverride ?? appendEnter
        let namePart = trimmedLabel.isEmpty ? "" : " · \(trimmedLabel)"
        let enterPart = willEnter ? " · \(L10n.tr("toolbar.special_key.enter_tag"))" : ""
        let dots = String(repeating: "•", count: min(max(value.count, 4), 12))
        return L10n.tr("special_keys.masked_summary", slot, namePart, dots, value.count, enterPart)
    }
}

/// Time-bounded, single-use, or session-lifetime authorization allowing MCP to trigger a specific special key slot.
public enum SpecialKeyGrant: Sendable, Equatable {
    case singleUse
    case until(Date)
    case untilAppExit

    public func isActive(at now: Date = Date()) -> Bool {
        switch self {
        case .singleUse:
            return true
        case .until(let expiry):
            return expiry > now
        case .untilAppExit:
            return true
        }
    }

    public var expiresAt: Date? {
        switch self {
        case .singleUse, .untilAppExit:
            return nil
        case .until(let expiry):
            return expiry
        }
    }

    public func remainingSeconds(at now: Date = Date()) -> Int? {
        switch self {
        case .singleUse, .untilAppExit:
            return nil
        case .until(let expiry):
            return max(0, Int(ceil(expiry.timeIntervalSince(now))))
        }
    }

    public var mcpGrantKind: String {
        switch self {
        case .singleUse:
            return "once"
        case .until:
            return "temporary"
        case .untilAppExit:
            return "until_exit"
        }
    }

    public func statusDescription(at now: Date = Date()) -> String {
        switch self {
        case .singleUse:
            return L10n.tr("special_keys.grant.once")
        case .untilAppExit:
            return L10n.tr("special_keys.grant.until_quit")
        case .until(let expiry):
            let remaining = Int(ceil(expiry.timeIntervalSince(now)))
            if remaining <= 0 {
                return L10n.tr("special_keys.grant.expired")
            }
            if remaining >= 3600 {
                let hours = remaining / 3600
                let mins = (remaining % 3600) / 60
                return mins > 0
                    ? L10n.tr("special_keys.grant.hours_mins_left", hours, mins)
                    : L10n.tr("special_keys.grant.hours_left", hours)
            }
            if remaining >= 60 {
                let mins = Int(ceil(Double(remaining) / 60.0))
                return L10n.tr("special_keys.grant.mins_left", mins)
            }
            return L10n.tr("special_keys.grant.secs_left", remaining)
        }
    }
}

/// Strictly in-memory manager for the 3 ephemeral special keys and their per-slot MCP grants.
/// Nothing stored here is ever serialized to disk, UserDefaults, or Keychain.
@MainActor
@Observable
public final class SpecialKeyStore {
    public static let validSlots: [Int] = [1, 2, 3]

    public private(set) var slots: [SpecialKeySlot]
    public private(set) var mcpGrants: [Int: SpecialKeyGrant] = [:]

    public init() {
        self.slots = Self.validSlots.map { SpecialKeySlot(slot: $0) }
    }

    public func slot(_ number: Int) -> SpecialKeySlot? {
        slots.first { $0.slot == number }
    }

    /// Updates a slot in memory. Any change to the secret value (or clearing it) automatically
    /// revokes the existing MCP grant for that slot so MCP must obtain fresh approval.
    public func update(slot number: Int, label: String, value: String, appendEnter: Bool) {
        guard let idx = slots.firstIndex(where: { $0.slot == number }) else { return }
        let previousValue = slots[idx].value
        slots[idx].label = label.trimmingCharacters(in: .whitespacesAndNewlines)
        slots[idx].value = value
        slots[idx].appendEnter = appendEnter

        if value != previousValue || value.isEmpty {
            mcpGrants.removeValue(forKey: number)
        }
    }

    public func clear(slot number: Int) {
        guard let idx = slots.firstIndex(where: { $0.slot == number }) else { return }
        slots[idx] = SpecialKeySlot(slot: number)
        mcpGrants.removeValue(forKey: number)
    }

    public func clearAll() {
        slots = Self.validSlots.map { SpecialKeySlot(slot: $0) }
        mcpGrants.removeAll()
    }

    /// Pure read-only check suitable for SwiftUI view bodies (never mutates observable state).
    public func activeGrant(forSlot number: Int, at now: Date = Date()) -> SpecialKeyGrant? {
        guard let grant = mcpGrants[number], grant.isActive(at: now) else {
            return nil
        }
        return grant
    }

    public func hasActiveMCPGrant(forSlot number: Int, at now: Date = Date()) -> Bool {
        activeGrant(forSlot: number, at: now) != nil
    }

    public func pruneExpiredGrants(at now: Date = Date()) {
        for (slot, grant) in mcpGrants where !grant.isActive(at: now) {
            mcpGrants.removeValue(forKey: slot)
        }
    }

    public func grantMCPSingleUse(forSlot number: Int) {
        guard Self.validSlots.contains(number) else { return }
        mcpGrants[number] = .singleUse
    }

    public func consumeSingleUseGrantIfNeeded(forSlot number: Int) {
        if case .singleUse = mcpGrants[number] {
            mcpGrants.removeValue(forKey: number)
        }
    }

    public func grantMCPAccess(forSlot number: Int, minutes: Int, from now: Date = Date()) {
        guard Self.validSlots.contains(number) else { return }
        let clampedMinutes = max(1, minutes)
        mcpGrants[number] = .until(now.addingTimeInterval(Double(clampedMinutes) * 60.0))
    }

    public func grantMCPAccessUntilExit(forSlot number: Int) {
        guard Self.validSlots.contains(number) else { return }
        mcpGrants[number] = .untilAppExit
    }

    public func revokeMCPGrant(forSlot number: Int) {
        mcpGrants.removeValue(forKey: number)
    }

    public func revokeAllMCPGrants() {
        mcpGrants.removeAll()
    }

    public func payloadData(forSlot number: Int, pressEnterOverride: Bool? = nil) -> Data? {
        guard let key = slot(number), key.isConfigured else { return nil }
        let sendEnter = pressEnterOverride ?? key.appendEnter
        let text = sendEnter ? (key.value + "\r") : key.value
        return Data(text.utf8)
    }

    /// Redacts any configured Special Key values from outgoing MCP screen/output payloads
    /// so secrets cannot be exfiltrated via `read_terminal_screen` or `read_terminal_output` even if echoed.
    public func redactSecrets(in text: String) -> String {
        guard !text.isEmpty else { return text }
        var scrubbed = text
        let activeSlots = slots
            .filter { $0.value.count >= 3 }
            .sorted { $0.value.count > $1.value.count }
        for slot in activeSlots {
            scrubbed = scrubbed.replacingOccurrences(of: slot.value, with: "[REDACTED_SPECIAL_KEY_#\(slot.slot)]")
        }
        return scrubbed
    }
}
