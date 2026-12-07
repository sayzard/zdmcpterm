import Foundation
import Testing
@testable import ZDMCPTermCore

/// Pins the JSON that `workspace.json` and inventory exports are written in, so the Windows app (C#, `windows/`)
/// reads and writes the same files. The fixtures in `Tests/Fixtures/workspace/` are checked in:
///
/// - `*-macos.json` come from this app's encoders. Run with `ZD_WRITE_FIXTURES=1` to write them again after a
///   deliberate format change, then make the Windows tests pass with them.
/// - `*-windows.json` come from the Windows app's encoders; this suite checks that macOS decodes them.
/// - The rest are written by hand: a missing required key, unknown keys, and values left to their defaults.
///
/// Files are compared as decoded values, never as bytes: key order, indentation and escaping may differ.
struct CrossPlatformFixtureTests {
    static let fixtures = URL(fileURLWithPath: #filePath)
        .deletingLastPathComponent()
        .deletingLastPathComponent()
        .appendingPathComponent("Fixtures/workspace", isDirectory: true)

    static let localGroupId = UUID(uuidString: "11111111-1111-4111-8111-111111111111")!
    static let serverGroupId = UUID(uuidString: "22222222-2222-4222-8222-222222222222")!

    /// Every field set at least once, optional fields both set and left out, and non-ASCII text.
    static let snapshot = WorkspaceSnapshot(
        groups: [
            TerminalGroup(
                id: localGroupId, name: "Local", iconName: "laptopcomputer", accentColor: "#34D399",
                sortOrder: 0, isExpanded: true, defaultMCPAccess: .inheritPolicy
            ),
            TerminalGroup(
                id: serverGroupId, name: "운영 서버", iconName: "server.rack", accentColor: "#5E9EFF",
                sortOrder: 1, isExpanded: false, defaultMCPAccess: .alwaysAsk
            ),
        ],
        profiles: [
            TerminalProfile(
                id: UUID(uuidString: "AAAAAAAA-0000-4000-8000-000000000001")!,
                uniqueName: "local-main", groupId: localGroupId, sortOrder: 0, kind: .local
            ),
            TerminalProfile(
                id: UUID(uuidString: "AAAAAAAA-0000-4000-8000-000000000002")!,
                uniqueName: "build-box", groupId: localGroupId, sortOrder: 1, kind: .local,
                localShell: "/bin/zsh", workingDirectory: "~/src/app", startupCommand: "make watch",
                mcpAccess: .autoApprove, colorTag: "#F59E0B"
            ),
            TerminalProfile(
                id: UUID(uuidString: "AAAAAAAA-0000-4000-8000-000000000003")!,
                uniqueName: "prod-db", groupId: serverGroupId, sortOrder: 0, kind: .ssh,
                ssh: SSHConfig(
                    host: "db.example.internal", port: 2222, username: "deploy",
                    identityFile: "~/.ssh/id_ed25519", proxyJump: "bastion.example.internal",
                    extraArgs: ["-o", "ServerAliveInterval=30"], useSSHConfigAlias: false
                ),
                mcpAccess: .readOnly
            ),
            TerminalProfile(
                id: UUID(uuidString: "AAAAAAAA-0000-4000-8000-000000000004")!,
                uniqueName: "jump-alias", groupId: serverGroupId, sortOrder: 1, kind: .ssh,
                ssh: SSHConfig(host: "bastion", useSSHConfigAlias: true),
                mcpAccess: .alwaysAsk
            ),
        ],
        securityPolicy: MCPSecurityPolicy(
            mode: .strict, approvalTimeoutSeconds: 45, temporaryApprovalMinutes: 5, notifyOnApproval: false,
            customConfirmPatterns: [#"\bterraform\s+apply\b"#], blockedPatterns: [#"\brm\s+-rf\s+/"#],
            requireAuthToken: true, serverPort: 24581, autoStartServer: false
        ),
        appearance: TerminalAppearance(
            themeName: "Catppuccin Mocha", fontFamily: "SF Mono", fontSize: 13.5, backgroundOpacity: 0.95,
            language: .korean
        )
    )

    /// The export of `snapshot`, the way `WorkspaceStore.exportInventory` builds it, at a fixed time.
    static let bundle = WorkspaceInventoryBundle(
        exportedAt: "2026-12-07T12:00:00Z",
        groups: snapshot.groups.map { group in
            ExportedGroupEntry(
                name: group.name, iconName: group.iconName, accentColor: group.accentColor,
                isExpanded: group.isExpanded, defaultMCPAccess: group.defaultMCPAccess,
                terminals: snapshot.profiles.filter { $0.groupId == group.id }.map(ExportedTerminalEntry.init(from:))
            )
        }
    )

    /// The encoder `WorkspaceStore.save()` uses.
    static func encodeSnapshot(_ value: WorkspaceSnapshot) throws -> Data {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        return try encoder.encode(value)
    }

    static func read(_ name: String) throws -> Data {
        try Data(contentsOf: fixtures.appendingPathComponent(name))
    }

    /// Writes the fixture when asked to, otherwise checks the encoding still matches it as a JSON value.
    static func pin(_ data: Data, as name: String) throws {
        let url = fixtures.appendingPathComponent(name)
        if ProcessInfo.processInfo.environment["ZD_WRITE_FIXTURES"] == "1" {
            try FileManager.default.createDirectory(at: fixtures, withIntermediateDirectories: true)
            try data.write(to: url)
            return
        }
        let expected = try JSONSerialization.jsonObject(with: Data(contentsOf: url)) as? NSDictionary
        let actual = try JSONSerialization.jsonObject(with: data) as? NSDictionary
        #expect(actual == expected, "\(name) no longer matches; if the format change is deliberate, rewrite it")
    }

    @Test func workspaceEncodingMatchesTheFixture() throws {
        try Self.pin(Self.encodeSnapshot(Self.snapshot), as: "workspace-macos.json")
    }

    @Test func inventoryEncodingMatchesTheFixture() throws {
        try Self.pin(Self.bundle.encodedJSONData(), as: "inventory-macos.json")
    }

    @Test func decodesTheWindowsWorkspace() throws {
        let decoded = try JSONDecoder().decode(WorkspaceSnapshot.self, from: Self.read("workspace-windows.json"))
        #expect(decoded == Self.snapshot)
    }

    @Test func decodesTheWindowsInventory() throws {
        let decoded = try WorkspaceInventoryBundle.decodeFlexible(from: Self.read("inventory-windows.json"))
        #expect(decoded == Self.bundle)
    }

    @Test func rejectsAWorkspaceMissingARequiredKey() throws {
        // A profile with no "kind": the whole file fails to decode (WorkspaceStore.load then keeps nothing).
        let data = try Self.read("workspace-missing-required.json")
        #expect(throws: DecodingError.self) {
            try JSONDecoder().decode(WorkspaceSnapshot.self, from: data)
        }
    }

    @Test func ignoresUnknownKeys() throws {
        let decoded = try JSONDecoder().decode(WorkspaceSnapshot.self, from: Self.read("workspace-unknown-keys.json"))
        #expect(decoded == Self.snapshot)
    }

    @Test func fillsDefaultsForOptionalSettings() throws {
        // securityPolicy and appearance are present but empty; their decoders fill every default.
        let decoded = try JSONDecoder().decode(WorkspaceSnapshot.self, from: Self.read("workspace-defaults.json"))
        #expect(decoded.securityPolicy == MCPSecurityPolicy())
        #expect(decoded.appearance == TerminalAppearance())
        #expect(decoded.groups.count == 1)
        #expect(decoded.profiles.isEmpty)
    }

    @Test func decodesALooseInventory() throws {
        // Only "groups", and entries with only their required keys.
        let decoded = try WorkspaceInventoryBundle.decodeFlexible(from: Self.read("inventory-loose.json"))
        #expect(decoded.format == WorkspaceInventoryBundle.currentFormat)
        #expect(decoded.version == WorkspaceInventoryBundle.currentVersion)
        #expect(decoded.groups == [
            ExportedGroupEntry(name: "Imported", terminals: [ExportedTerminalEntry(uniqueName: "web-1", kind: .local)]),
        ])
    }
}
