import Foundation

public enum NameValidationError: LocalizedError, Equatable, Sendable {
    case empty
    case tooLong(maxLength: Int)
    case invalidCharacters
    case duplicate(existingName: String)

    public var errorDescription: String? {
        switch self {
        case .empty:
            return L10n.tr("err.name.empty")
        case .tooLong(let maxLength):
            return L10n.tr("err.name.too_long", maxLength)
        case .invalidCharacters:
            return L10n.tr("err.name.invalid_chars")
        case .duplicate(let existingName):
            return L10n.tr("err.name.duplicate", existingName)
        }
    }
}

public enum NameValidator {
    public static let maxLength = 64

    public static func normalize(_ raw: String) -> String {
        raw.trimmingCharacters(in: .whitespacesAndNewlines)
    }

    public static func validate(
        _ rawName: String,
        existingProfiles: [TerminalProfile],
        excludingId: UUID? = nil
    ) -> Result<String, NameValidationError> {
        let name = normalize(rawName)
        guard !name.isEmpty else {
            return .failure(.empty)
        }
        guard name.count <= maxLength else {
            return .failure(.tooLong(maxLength: maxLength))
        }
        if name.contains("/") || name.unicodeScalars.contains(where: { CharacterSet.controlCharacters.contains($0) }) {
            return .failure(.invalidCharacters)
        }
        let lowered = name.lowercased()
        if let conflict = existingProfiles.first(where: { $0.id != excludingId && $0.uniqueName.lowercased() == lowered }) {
            return .failure(.duplicate(existingName: conflict.uniqueName))
        }
        return .success(name)
    }

    public static func suggestUniqueName(
        base: String,
        existingProfiles: [TerminalProfile]
    ) -> String {
        let sanitized = normalize(base)
            .replacingOccurrences(of: "/", with: "-")
            .filter { !($0.unicodeScalars.allSatisfy { CharacterSet.controlCharacters.contains($0) }) }
        let root = sanitized.isEmpty ? "terminal" : String(sanitized.prefix(maxLength - 5))
        let existingLowered = Set(existingProfiles.map { $0.uniqueName.lowercased() })

        if !existingLowered.contains(root.lowercased()) {
            return root
        }
        var suffix = 2
        while existingLowered.contains("\(root)-\(suffix)".lowercased()) {
            suffix += 1
        }
        return "\(root)-\(suffix)"
    }
}
