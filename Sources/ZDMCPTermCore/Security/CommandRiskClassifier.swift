import Foundation

public enum CommandRiskEvaluation: Sendable, Equatable {
    case safe
    case requiresConfirmation(reasons: [String])
    case blocked(reason: String)
}

public enum CommandRiskClassifier {
    public static func evaluate(
        toolName: String,
        command: String?,
        targetKind: TerminalKind?,
        isBroadcast: Bool,
        effectiveAccess: MCPAccessLevel,
        policy: MCPSecurityPolicy,
        hasTemporaryApproval: Bool = false,
        extraRiskReasons: [String] = []
    ) -> CommandRiskEvaluation {
        // 1. Read-only terminal / group always blocks writes
        if effectiveAccess == .readOnly {
            return .blocked(reason: L10n.tr("risk.read_only"))
        }

        // 2. Hard-blocked regex patterns (enforced in every mode and access level)
        if let command, !command.isEmpty {
            for pattern in policy.blockedPatterns where !pattern.trimmingCharacters(in: .whitespaces).isEmpty {
                if matchesRegex(pattern, in: command) {
                    return .blocked(reason: L10n.tr("risk.blocked_pattern", pattern))
                }
            }
        }

        // 2.5 Per-terminal / per-group explicit trust (`autoApprove`) skips popups (except broadcast in strict mode)
        if effectiveAccess == .autoApprove && !isBroadcast {
            return .safe
        }

        var riskReasons: [String] = extraRiskReasons

        // 3. Always-ask per-terminal/group override
        if effectiveAccess == .alwaysAsk {
            riskReasons.append(L10n.tr("risk.always_ask"))
        }

        // 4. Broadcast check
        if isBroadcast {
            riskReasons.append(L10n.tr("risk.broadcast"))
        }

        // 5. Remote SSH check
        if targetKind == .ssh {
            riskReasons.append(L10n.tr("risk.ssh_remote"))
        }

        // 6. Dangerous command pattern check
        if let command, !command.isEmpty {
            for (name, pattern) in MCPSecurityPolicy.defaultDangerousPatterns {
                if matchesRegex(pattern, in: command) {
                    riskReasons.append(L10n.tr("risk.dangerous_pattern", name))
                }
            }
            for custom in policy.customConfirmPatterns where !custom.trimmingCharacters(in: .whitespaces).isEmpty {
                if matchesRegex(custom, in: command) {
                    riskReasons.append(L10n.tr("risk.custom_pattern", custom))
                }
            }
        }

        // 7. Apply global security mode
        switch policy.mode {
        case .strict:
            if riskReasons.isEmpty {
                riskReasons.append(L10n.tr("risk.strict_mode", toolName))
            }
            if hasTemporaryApproval && !isBroadcast && effectiveAccess != .alwaysAsk {
                return .safe
            }
            return .requiresConfirmation(reasons: riskReasons)

        case .smart:
            if riskReasons.isEmpty {
                return .safe
            }
            if hasTemporaryApproval && !isBroadcast && effectiveAccess != .alwaysAsk {
                return .safe
            }
            return .requiresConfirmation(reasons: riskReasons)

        case .autoApprove:
            // Respect explicit per-terminal alwaysAsk override even in autoApprove mode
            if effectiveAccess == .alwaysAsk {
                return .requiresConfirmation(reasons: [L10n.tr("risk.always_ask")])
            }
            return .safe
        }
    }

    private static func matchesRegex(_ pattern: String, in text: String) -> Bool {
        guard let regex = try? NSRegularExpression(pattern: pattern, options: []) else {
            return false
        }
        let range = NSRange(text.startIndex..<text.endIndex, in: text)
        return regex.firstMatch(in: text, range: range) != nil
    }
}
