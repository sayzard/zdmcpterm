import Foundation

public struct SSHConfigHostEntry: Identifiable, Codable, Sendable, Equatable, Hashable {
    public var id: String { alias }
    public var alias: String
    public var hostName: String?
    public var user: String?
    public var port: Int?
    public var identityFile: String?
    public var proxyJump: String?

    public init(
        alias: String,
        hostName: String? = nil,
        user: String? = nil,
        port: Int? = nil,
        identityFile: String? = nil,
        proxyJump: String? = nil
    ) {
        self.alias = alias
        self.hostName = hostName
        self.user = user
        self.port = port
        self.identityFile = identityFile
        self.proxyJump = proxyJump
    }

    public var summary: String {
        let target = hostName ?? alias
        let userPrefix = (user?.isEmpty == false) ? "\(user!)@" : ""
        let portSuffix = (port != nil && port != 22) ? ":\(port!)" : ""
        return "\(userPrefix)\(target)\(portSuffix)"
    }
}

public enum SSHConfigParser {
    public static func defaultConfigURL() -> URL {
        URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent(".ssh/config")
    }

    public static func parseDefaultConfig() -> [SSHConfigHostEntry] {
        parseFile(at: defaultConfigURL())
    }

    public static func parseFile(at url: URL, visitedPaths: Set<String> = []) -> [SSHConfigHostEntry] {
        let canonical = url.standardizedFileURL.path
        guard !visitedPaths.contains(canonical),
              let content = try? String(contentsOf: url, encoding: .utf8)
        else {
            return []
        }
        var visited = visitedPaths
        visited.insert(canonical)
        return parse(content: content, baseDirectory: url.deletingLastPathComponent(), visitedPaths: visited)
    }

    public static func parse(
        content: String,
        baseDirectory: URL? = nil,
        visitedPaths: Set<String> = []
    ) -> [SSHConfigHostEntry] {
        var orderedAliases: [String] = []
        var entriesByAlias: [String: SSHConfigHostEntry] = [:]
        var activeAliases: [String] = []

        for rawLine in content.components(separatedBy: .newlines) {
            let trimmed = stripComment(from: rawLine).trimmingCharacters(in: .whitespaces)
            guard !trimmed.isEmpty else { continue }

            let (keyword, value) = splitKeyValue(trimmed)
            guard !keyword.isEmpty, !value.isEmpty else { continue }

            switch keyword.lowercased() {
            case "include":
                if let baseDir = baseDirectory {
                    for pattern in splitArguments(value) {
                        for includedURL in expandIncludePaths(pattern: pattern, baseDirectory: baseDir) {
                            let included = parseFile(at: includedURL, visitedPaths: visitedPaths)
                            for entry in included {
                                if entriesByAlias[entry.alias] == nil {
                                    orderedAliases.append(entry.alias)
                                    entriesByAlias[entry.alias] = entry
                                }
                            }
                        }
                    }
                }

            case "match":
                // Do not attach Match-block options to concrete Host entries
                activeAliases = []

            case "host":
                let patterns = splitArguments(value)
                activeAliases = patterns.filter { isConcreteHostAlias($0) }
                for alias in activeAliases {
                    if entriesByAlias[alias] == nil {
                        orderedAliases.append(alias)
                        entriesByAlias[alias] = SSHConfigHostEntry(alias: alias)
                    }
                }

            case "hostname":
                let cleaned = unquote(value)
                for alias in activeAliases {
                    if entriesByAlias[alias]?.hostName == nil {
                        entriesByAlias[alias]?.hostName = cleaned
                    }
                }

            case "user":
                let cleaned = unquote(value)
                for alias in activeAliases {
                    if entriesByAlias[alias]?.user == nil {
                        entriesByAlias[alias]?.user = cleaned
                    }
                }

            case "port":
                if let port = Int(unquote(value)) {
                    for alias in activeAliases {
                        if entriesByAlias[alias]?.port == nil {
                            entriesByAlias[alias]?.port = port
                        }
                    }
                }

            case "identityfile":
                let cleaned = unquote(value)
                for alias in activeAliases {
                    if entriesByAlias[alias]?.identityFile == nil {
                        entriesByAlias[alias]?.identityFile = cleaned
                    }
                }

            case "proxyjump":
                let cleaned = unquote(value)
                for alias in activeAliases {
                    if entriesByAlias[alias]?.proxyJump == nil {
                        entriesByAlias[alias]?.proxyJump = cleaned
                    }
                }

            default:
                break
            }
        }

        return orderedAliases.compactMap { entriesByAlias[$0] }
    }

    private static func isConcreteHostAlias(_ pattern: String) -> Bool {
        guard !pattern.isEmpty else { return false }
        if pattern.hasPrefix("!") { return false }
        if pattern.contains("*") || pattern.contains("?") { return false }
        return true
    }

    private static func stripComment(from line: String) -> String {
        var inQuotes = false
        var result = ""
        for ch in line {
            if ch == "\"" {
                inQuotes.toggle()
                result.append(ch)
            } else if ch == "#" && !inQuotes {
                break
            } else {
                result.append(ch)
            }
        }
        return result
    }

    private static func splitKeyValue(_ line: String) -> (String, String) {
        // SSH config allows either whitespace or '=' separator
        var key = ""
        var idx = line.startIndex
        while idx < line.endIndex {
            let ch = line[idx]
            if ch == "=" || ch == " " || ch == "\t" {
                break
            }
            key.append(ch)
            idx = line.index(after: idx)
        }
        var rest = String(line[idx...]).trimmingCharacters(in: .whitespaces)
        if rest.hasPrefix("=") {
            rest = String(rest.dropFirst()).trimmingCharacters(in: .whitespaces)
        }
        return (key, rest)
    }

    private static func splitArguments(_ value: String) -> [String] {
        var args: [String] = []
        var current = ""
        var inQuotes = false
        for ch in value {
            if ch == "\"" {
                inQuotes.toggle()
            } else if (ch == " " || ch == "\t") && !inQuotes {
                if !current.isEmpty {
                    args.append(current)
                    current = ""
                }
            } else {
                current.append(ch)
            }
        }
        if !current.isEmpty {
            args.append(current)
        }
        return args
    }

    private static func unquote(_ s: String) -> String {
        let trimmed = s.trimmingCharacters(in: .whitespaces)
        if trimmed.hasPrefix("\"") && trimmed.hasSuffix("\"") && trimmed.count >= 2 {
            return String(trimmed.dropFirst().dropLast())
        }
        return trimmed
    }

    private static func expandIncludePaths(pattern: String, baseDirectory: URL) -> [URL] {
        let expanded: String
        if pattern.hasPrefix("~/") {
            expanded = NSHomeDirectory() + String(pattern.dropFirst())
        } else if pattern.hasPrefix("/") {
            expanded = pattern
        } else {
            expanded = baseDirectory.appendingPathComponent(pattern).path
        }

        if expanded.contains("*") {
            let parentURL = URL(fileURLWithPath: expanded).deletingLastPathComponent()
            let filePattern = URL(fileURLWithPath: expanded).lastPathComponent
            guard let items = try? FileManager.default.contentsOfDirectory(
                at: parentURL,
                includingPropertiesForKeys: nil
            ) else { return [] }
            let regexPattern = "^" + NSRegularExpression.escapedPattern(for: filePattern)
                .replacingOccurrences(of: "\\*", with: ".*") + "$"
            guard let regex = try? NSRegularExpression(pattern: regexPattern) else { return [] }
            return items
                .filter { url in
                    let name = url.lastPathComponent
                    let range = NSRange(name.startIndex..<name.endIndex, in: name)
                    return regex.firstMatch(in: name, range: range) != nil
                }
                .sorted { $0.lastPathComponent < $1.lastPathComponent }
        }

        let url = URL(fileURLWithPath: expanded)
        return FileManager.default.fileExists(atPath: url.path) ? [url] : []
    }
}
