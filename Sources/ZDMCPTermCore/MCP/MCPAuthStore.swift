import Foundation
import Security

public struct MCPAuthConfig: Codable, Sendable, Equatable {
    public var token: String
    public var port: UInt16
    public var updatedAt: Date

    public init(token: String, port: UInt16 = 24580, updatedAt: Date = Date()) {
        self.token = token
        self.port = port
        self.updatedAt = updatedAt
    }
}

public enum MCPAuthStore {
    public static func defaultURL() -> URL {
        let appSupport = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Library/Application Support")
        return appSupport.appendingPathComponent("zdmcpterm", isDirectory: true).appendingPathComponent("mcp-auth.json")
    }

    private static func legacyURL() -> URL {
        let appSupport = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Library/Application Support")
        return appSupport.appendingPathComponent("MCPTerm", isDirectory: true).appendingPathComponent("mcp-auth.json")
    }

    private static func migrateLegacyAuthIfNeeded(targetURL: URL) {
        guard targetURL.standardizedFileURL == defaultURL().standardizedFileURL else { return }
        let fm = FileManager.default
        guard !fm.fileExists(atPath: targetURL.path) else { return }
        let oldURL = legacyURL()
        guard fm.fileExists(atPath: oldURL.path) else { return }
        do {
            try fm.createDirectory(at: targetURL.deletingLastPathComponent(), withIntermediateDirectories: true)
            try fm.copyItem(at: oldURL, to: targetURL)
            try? fm.setAttributes([.posixPermissions: 0o600], ofItemAtPath: targetURL.path)
        } catch {
            // Non-fatal; caller will generate fresh token
        }
    }

    public static func loadOrCreate(port: UInt16 = 24580, url: URL = defaultURL()) -> MCPAuthConfig {
        if let existing = load(url: url) {
            if existing.port != port {
                var updated = existing
                updated.port = port
                updated.updatedAt = Date()
                try? save(updated, url: url)
                return updated
            }
            return existing
        }
        let created = MCPAuthConfig(token: generateSecureToken(), port: port)
        try? save(created, url: url)
        return created
    }

    public static func load(url: URL = defaultURL()) -> MCPAuthConfig? {
        migrateLegacyAuthIfNeeded(targetURL: url)
        SecureFileWriter.tightenPermissionsIfExists(directoryURL: url.deletingLastPathComponent(), fileURL: url)
        guard let data = try? Data(contentsOf: url) else { return nil }
        return try? JSONDecoder().decode(MCPAuthConfig.self, from: data)
    }

    @discardableResult
    public static func regenerateToken(port: UInt16, url: URL = defaultURL()) -> MCPAuthConfig {
        let fresh = MCPAuthConfig(token: generateSecureToken(), port: port, updatedAt: Date())
        try? save(fresh, url: url)
        return fresh
    }

    public static func save(_ config: MCPAuthConfig, url: URL = defaultURL()) throws {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        let data = try encoder.encode(config)
        try SecureFileWriter.writeAtomic(data, to: url)
    }

    public static func generateSecureToken(byteCount: Int = 32) -> String {
        var bytes = [UInt8](repeating: 0, count: byteCount)
        let status = SecRandomCopyBytes(kSecRandomDefault, byteCount, &bytes)
        if status == errSecSuccess {
            return bytes.map { String(format: "%02x", $0) }.joined()
        }
        return UUID().uuidString.replacingOccurrences(of: "-", with: "")
            + UUID().uuidString.replacingOccurrences(of: "-", with: "")
    }

    public static func streamableHTTPClientConfigJSON(port: UInt16, token: String, requireAuth: Bool) -> String {
        if requireAuth {
            return """
            {
              "mcpServers": {
                "zdmcpterm": {
                  "url": "http://127.0.0.1:\(port)/mcp",
                  "headers": {
                    "Authorization": "Bearer \(token)"
                  }
                }
              }
            }
            """
        } else {
            return """
            {
              "mcpServers": {
                "zdmcpterm": {
                  "url": "http://127.0.0.1:\(port)/mcp"
                }
              }
            }
            """
        }
    }

    public static func stdioBridgeClientConfigJSON(helperPath: String) -> String {
        """
        {
          "mcpServers": {
            "zdmcpterm": {
              "command": "\(helperPath)"
            }
          }
        }
        """
    }
}
