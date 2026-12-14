import Foundation

@MainActor
public final class MCPToolRouter {
    private let store: WorkspaceStore
    private let sessionManager: any TerminalSessionManaging
    private let approvalManager: MCPApprovalManager
    private let specialKeyStore: SpecialKeyStore
    private let specialKeyApprovalManager: SpecialKeyApprovalManager
    private var pendingInputBySession: [UUID: String] = [:]

    public init(
        store: WorkspaceStore,
        sessionManager: any TerminalSessionManaging,
        approvalManager: MCPApprovalManager,
        specialKeyStore: SpecialKeyStore = SpecialKeyStore(),
        specialKeyApprovalManager: SpecialKeyApprovalManager = SpecialKeyApprovalManager()
    ) {
        self.store = store
        self.sessionManager = sessionManager
        self.approvalManager = approvalManager
        self.specialKeyStore = specialKeyStore
        self.specialKeyApprovalManager = specialKeyApprovalManager
    }

    /// Handles a single JSON-RPC 2.0 request. Returns `nil` for notifications (requests without `id`).
    public func handle(_ request: JSONRPCRequest) async -> JSONRPCResponse? {
        if request.id == nil && request.method.hasPrefix("notifications/") {
            return nil
        }

        switch request.method {
        case "initialize":
            let result: JSONValue = .object([
                "protocolVersion": .string(MCPConstants.protocolVersion),
                "capabilities": .object([
                    "tools": .object(["listChanged": .bool(true)]),
                    "resources": .object(["subscribe": .bool(false), "listChanged": .bool(true)]),
                ]),
                "serverInfo": .object([
                    "name": .string(MCPConstants.serverName),
                    "version": .string(MCPConstants.serverVersion),
                ]),
            ])
            return JSONRPCResponse(id: request.id, result: result)

        case "ping":
            return JSONRPCResponse(id: request.id, result: .object([:]))

        case "tools/list":
            return JSONRPCResponse(id: request.id, result: .object([
                "tools": .array(MCPToolRegistry.allTools()),
            ]))

        case "resources/list":
            var resources = MCPToolRegistry.allResources()
            for profile in store.profiles {
                let encodedName = profile.uniqueName.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed) ?? profile.uniqueName
                resources.append(.object([
                    "uri": .string("zdmcpterm://terminals/\(encodedName)/screen"),
                    "name": .string("\(profile.uniqueName) (Screen)"),
                    "description": .string("Current live screen of '\(profile.uniqueName)'"),
                    "mimeType": .string("text/plain"),
                ]))
            }
            return JSONRPCResponse(id: request.id, result: .object([
                "resources": .array(resources),
            ]))

        case "resources/templates/list":
            return JSONRPCResponse(id: request.id, result: .object([
                "resourceTemplates": .array(MCPToolRegistry.allResourceTemplates()),
            ]))

        case "resources/read":
            return handleResourceRead(request)

        case "tools/call":
            return await handleToolCall(request)

        default:
            return JSONRPCResponse(
                id: request.id,
                error: JSONRPCErrorObject(code: -32601, message: "Method not found: \(request.method)")
            )
        }
    }

    // MARK: - Resources

    private func handleResourceRead(_ request: JSONRPCRequest) -> JSONRPCResponse {
        guard let uri = request.params?["uri"]?.stringValue else {
            return JSONRPCResponse(
                id: request.id,
                error: JSONRPCErrorObject(code: -32602, message: "Missing required parameter 'uri'")
            )
        }

        if uri == "zdmcpterm://groups" {
            let payload = buildGroupsOverviewJSON()
            return JSONRPCResponse(id: request.id, result: .object([
                "contents": .array([
                    .object([
                        "uri": .string(uri),
                        "mimeType": .string("application/json"),
                        "text": .string(payload),
                    ]),
                ]),
            ]))
        }

        if uri.hasPrefix("zdmcpterm://terminals/") {
            let remainder = String(uri.dropFirst("zdmcpterm://terminals/".count))
            let parts = remainder.split(separator: "/", maxSplits: 1).map(String.init)
            guard parts.count == 2, let decodedKey = parts[0].removingPercentEncoding else {
                return JSONRPCResponse(
                    id: request.id,
                    error: JSONRPCErrorObject(code: -32002, message: "Terminal resource not found: \(uri)")
                )
            }

            let resolved: Result<ResolvedLiveSession, TargetResolutionError>
            if let uuid = UUID(uuidString: decodedKey), sessionManager.liveSession(bySessionId: uuid) != nil {
                resolved = resolveLiveSession(from: ["session_id": .string(decodedKey)])
            } else {
                resolved = resolveLiveSession(from: ["unique_name": .string(decodedKey)])
            }

            switch resolved {
            case .failure(let err):
                return JSONRPCResponse(
                    id: request.id,
                    error: JSONRPCErrorObject(code: -32002, message: err.message)
                )
            case .success(let target):
                do {
                    let text: String
                    switch parts[1] {
                    case "screen":
                        text = try sessionManager.readScreen(forSessionId: target.session.id, maxLines: 150, includeANSI: false).text
                    case "log":
                        text = try sessionManager.readOutput(forSessionId: target.session.id, sinceSeq: 0, stripANSI: true).text
                    default:
                        return JSONRPCResponse(
                            id: request.id,
                            error: JSONRPCErrorObject(code: -32002, message: "Unknown terminal resource suffix: \(parts[1])")
                        )
                    }
                    let scrubbedText = specialKeyStore.redactSecrets(in: text)
                    return JSONRPCResponse(id: request.id, result: .object([
                        "contents": .array([
                            .object([
                                "uri": .string(uri),
                                "mimeType": .string("text/plain"),
                                "text": .string(scrubbedText),
                            ]),
                        ]),
                    ]))
                } catch {
                    return JSONRPCResponse(
                        id: request.id,
                        error: JSONRPCErrorObject(code: -32000, message: error.localizedDescription)
                    )
                }
            }
        }

        return JSONRPCResponse(
            id: request.id,
            error: JSONRPCErrorObject(code: -32002, message: "Resource not found: \(uri)")
        )
    }

    // MARK: - Tool Dispatch

    private func handleToolCall(_ request: JSONRPCRequest) async -> JSONRPCResponse {
        guard let toolName = request.params?["name"]?.stringValue else {
            return JSONRPCResponse(
                id: request.id,
                error: JSONRPCErrorObject(code: -32602, message: "Missing tool 'name'")
            )
        }
        let args = request.params?["arguments"]?.objectValue ?? [:]

        switch toolName {
        case "list_groups":
            return toolSuccess(id: request.id, jsonString: buildGroupsOverviewJSON())
        case "list_terminals":
            return handleListTerminals(id: request.id, args: args)
        case "create_terminal":
            return await handleCreateTerminal(id: request.id, args: args)
        case "open_terminal":
            return await handleOpenTerminal(id: request.id, args: args)
        case "reconnect_terminal":
            return await handleReconnectTerminal(id: request.id, args: args)
        case "close_terminal":
            return await handleCloseTerminal(id: request.id, args: args)
        case "rename_terminal":
            return await handleRenameTerminal(id: request.id, args: args)
        case "read_terminal_screen":
            return handleReadScreen(id: request.id, args: args)
        case "read_focused_terminal":
            return handleReadFocused(id: request.id, args: args)
        case "read_terminal_output":
            return handleReadOutput(id: request.id, args: args)
        case "send_input":
            return await handleSendInput(id: request.id, args: args)
        case "run_command":
            return await handleRunCommand(id: request.id, args: args)
        case "broadcast_to_group":
            return await handleBroadcast(id: request.id, args: args)
        case "list_special_keys":
            return handleListSpecialKeys(id: request.id)
        case "send_special_key":
            return await handleSendSpecialKey(id: request.id, args: args)
        case "request_terminal_approval":
            return await handleRequestTerminalApproval(id: request.id, args: args)
        case "request_special_key_approval":
            return await handleRequestSpecialKeyApproval(id: request.id, args: args)
        case "list_terminal_snapshots":
            return handleListTerminalSnapshots(id: request.id)
        case "export_terminals":
            return await handleExportTerminals(id: request.id, args: args)
        case "import_terminals":
            return await handleImportTerminals(id: request.id, args: args)
        case "reset_terminals":
            return await handleResetTerminals(id: request.id, args: args)
        default:
            return toolError(id: request.id, message: "Unknown tool: \(toolName)")
        }
    }

    // MARK: - Strict Target Resolution (1:N session_id / terminal_id / unique_name)

    private struct TargetResolutionError: Error {
        let message: String
    }

    private struct ResolvedLiveSession {
        let profile: TerminalProfile
        let session: LiveSessionSummary

        var label: String {
            let base = session.sessionIndex > 1
                ? "\(profile.uniqueName) · #\(session.sessionIndex)"
                : profile.uniqueName
            if let customTitle = session.customTitle {
                return "\(customTitle) (\(base)) [#\(session.shortId)]"
            }
            return "\(base) [#\(session.shortId)]"
        }
    }

    private func paneChoiceDescription(_ session: LiveSessionSummary, profile: TerminalProfile, detail: String) -> String {
        let title = session.title(profileName: profile.uniqueName)
        return "pane #\(session.sessionIndex) \"\(title)\": session_id=\(session.id.uuidString) (\(detail))"
    }

    private func extractIdArg(from args: [String: JSONValue]) -> String? {
        for key in ["session_id", "terminal_id"] {
            if let raw = args[key]?.stringValue?.trimmingCharacters(in: .whitespacesAndNewlines), !raw.isEmpty {
                return raw.hasPrefix("#") ? String(raw.dropFirst()) : raw
            }
        }
        return nil
    }

    /// Resolves a saved profile (accepts profile UUID/prefix, live session UUID/prefix, or unique_name).
    private func resolveProfile(from args: [String: JSONValue]) -> Result<TerminalProfile, TargetResolutionError> {
        if let idStr = extractIdArg(from: args) {
            if let uuid = UUID(uuidString: idStr) {
                if let exactProfile = store.profile(byId: uuid) {
                    return .success(exactProfile)
                }
                if let live = sessionManager.liveSession(bySessionId: uuid),
                   let owner = store.profile(byId: live.profileId)
                {
                    return .success(owner)
                }
                return .failure(TargetResolutionError(message: "Terminal not found for id: \(idStr)"))
            }
            let lowered = idStr.lowercased()
            let liveMatches = sessionManager.allLiveSessions().filter { $0.id.uuidString.lowercased().hasPrefix(lowered) }
            if liveMatches.count == 1, let owner = store.profile(byId: liveMatches[0].profileId) {
                return .success(owner)
            }
            let profileMatches = store.profiles.filter { $0.id.uuidString.lowercased().hasPrefix(lowered) }
            if profileMatches.count == 1 {
                return .success(profileMatches[0])
            } else if profileMatches.count > 1 || liveMatches.count > 1 {
                return .failure(TargetResolutionError(message: "Ambiguous id prefix '\(idStr)'. Provide full UUID."))
            }
            return .failure(TargetResolutionError(message: "Terminal not found for id: \(idStr)"))
        }

        if let uniqueName = args["unique_name"]?.stringValue?.trimmingCharacters(in: .whitespacesAndNewlines), !uniqueName.isEmpty {
            if let profile = store.profile(named: uniqueName) {
                return .success(profile)
            }
            return .failure(TargetResolutionError(message: "Terminal not found: \(uniqueName)"))
        }

        return .failure(TargetResolutionError(message: "Either 'session_id'/'terminal_id' or 'unique_name' is required."))
    }

    /// Strictly resolves a SINGLE live session so split panes for the same host NEVER mix up!
    private func resolveLiveSession(from args: [String: JSONValue]) -> Result<ResolvedLiveSession, TargetResolutionError> {
        let allLive = sessionManager.allLiveSessions()

        if let idStr = extractIdArg(from: args) {
            // 1. Exact live session UUID match
            if let uuid = UUID(uuidString: idStr) {
                if let live = sessionManager.liveSession(bySessionId: uuid),
                   let profile = store.profile(byId: live.profileId)
                {
                    return .success(ResolvedLiveSession(profile: profile, session: live))
                }
                // 2. Exact profile UUID match -> only unambiguous if <= 1 live session
                if let profile = store.profile(byId: uuid) {
                    return pickUnambiguousLiveSession(for: profile)
                }
                return .failure(TargetResolutionError(message: "Live session not found for id: \(idStr)"))
            }

            // 3. Prefix match against live session IDs first
            let lowered = idStr.lowercased()
            let livePrefixMatches = allLive.filter { $0.id.uuidString.lowercased().hasPrefix(lowered) }
            if livePrefixMatches.count == 1, let profile = store.profile(byId: livePrefixMatches[0].profileId) {
                return .success(ResolvedLiveSession(profile: profile, session: livePrefixMatches[0]))
            } else if livePrefixMatches.count > 1 {
                let desc = livePrefixMatches.map { "#\($0.shortId) (\($0.id.uuidString))" }.joined(separator: ", ")
                return .failure(TargetResolutionError(message: "Ambiguous session_id prefix '\(idStr)': \(desc). Provide full session_id."))
            }

            // 4. Prefix match against saved profile IDs
            let profilePrefixMatches = store.profiles.filter { $0.id.uuidString.lowercased().hasPrefix(lowered) }
            if profilePrefixMatches.count == 1 {
                return pickUnambiguousLiveSession(for: profilePrefixMatches[0])
            } else if profilePrefixMatches.count > 1 {
                return .failure(TargetResolutionError(message: "Ambiguous terminal_id prefix '\(idStr)'. Provide full session_id."))
            }
            return .failure(TargetResolutionError(message: "Live session not found for id: \(idStr)"))
        }

        if let uniqueName = args["unique_name"]?.stringValue?.trimmingCharacters(in: .whitespacesAndNewlines), !uniqueName.isEmpty {
            guard let profile = store.profile(named: uniqueName) else {
                return .failure(TargetResolutionError(message: "Terminal not found: \(uniqueName)"))
            }
            return pickUnambiguousLiveSession(for: profile)
        }

        return .failure(TargetResolutionError(message: "Either 'session_id'/'terminal_id' (preferred) or 'unique_name' is required."))
    }

    private func pickUnambiguousLiveSession(for profile: TerminalProfile) -> Result<ResolvedLiveSession, TargetResolutionError> {
        let sessions = sessionManager.liveSessions(for: profile.id)
        let activeSessions = sessions.filter { $0.status.isActive }
        let candidates = activeSessions.isEmpty ? sessions : activeSessions

        guard !candidates.isEmpty else {
            return .failure(TargetResolutionError(
                message: TerminalSessionError.sessionNotRunning(profile.uniqueName).localizedDescription
            ))
        }
        if candidates.count == 1 {
            return .success(ResolvedLiveSession(profile: profile, session: candidates[0]))
        }

        let choices = candidates.map {
            paneChoiceDescription($0, profile: profile, detail: "#\($0.shortId), \($0.cols)x\($0.rows)")
        }.joined(separator: "; ")
        return .failure(TargetResolutionError(
            message: "Multiple live split sessions are open for '\(profile.uniqueName)'. Specify 'session_id' or 'terminal_id' to avoid mixing terminals: [\(choices)]"
        ))
    }

    // MARK: - Tool Implementations

    private func buildGroupsOverviewJSON() -> String {
        let items: [JSONValue] = store.groups.map { group in
            let members = store.profiles(in: group.id)
            let activeSessionCount = members.reduce(0) { acc, profile in
                acc + sessionManager.liveSessions(for: profile.id).filter { $0.status.isActive }.count
            }
            return .object([
                "name": .string(group.name),
                "icon": .string(group.iconName),
                "total_terminals": .int(Int64(members.count)),
                "active_sessions": .int(Int64(activeSessionCount)),
                "active_terminals": .int(Int64(activeSessionCount)),
                "default_mcp_access": .string(group.defaultMCPAccess.rawValue),
                "terminals": .array(members.map { profile in
                    let live = sessionManager.liveSessions(for: profile.id)
                    return .object([
                        "profile_id": .string(profile.id.uuidString),
                        "short_id": .string(profile.shortId),
                        "unique_name": .string(profile.uniqueName),
                        "open_sessions": .array(live.map {
                            .object([
                                "session_id": .string($0.id.uuidString),
                                "short_id": .string($0.shortId),
                                "session_index": .int(Int64($0.sessionIndex)),
                                "title": .string($0.title(profileName: profile.uniqueName)),
                                "custom_title": $0.customTitle.map { .string($0) } ?? .null,
                                "status": .string($0.status.statusString),
                            ])
                        }),
                    ])
                }),
            ])
        }
        return encodeJSON(.object(["groups": .array(items)]))
    }

    private func handleListTerminals(id: JSONRPCId?, args: [String: JSONValue]) -> JSONRPCResponse {
        let groupFilter = args["group"]?.stringValue?.lowercased()
        let statusFilter = args["status"]?.stringValue?.lowercased()
        let kindFilter = args["kind"]?.stringValue?.lowercased()

        var results: [JSONValue] = []
        for profile in store.profiles {
            let groupName = store.group(byId: profile.groupId)?.name ?? "Unknown"
            if let groupFilter, groupName.lowercased() != groupFilter { continue }
            if let kindFilter, profile.kind.rawValue != kindFilter { continue }

            let liveSessions = sessionManager.liveSessions(for: profile.id)
            if liveSessions.isEmpty {
                let status = TerminalSessionStatus.idle.statusString
                if let statusFilter, status != statusFilter { continue }

                var obj: [String: JSONValue] = [
                    "terminal_id": .string(profile.id.uuidString),
                    "profile_id": .string(profile.id.uuidString),
                    "session_id": .null,
                    "session_index": .int(0),
                    "session_count": .int(0),
                    "short_id": .string(profile.shortId),
                    "unique_name": .string(profile.uniqueName),
                    "title": .null,
                    "custom_title": .null,
                    "group": .string(groupName),
                    "kind": .string(profile.kind.rawValue),
                    "status": .string(status),
                    "is_open_in_tab": .bool(false),
                    "cols": .int(100),
                    "rows": .int(32),
                    "mcp_access": .string(store.effectiveMCPAccess(for: profile).rawValue),
                ]
                appendSSHFields(from: profile, into: &obj)
                results.append(.object(obj))
            } else {
                // Emit one entry per live split/tab session so every pane has its own session_id/terminal_id
                for live in liveSessions {
                    let status = live.status.statusString
                    if let statusFilter, status != statusFilter { continue }

                    let activity = sessionManager.activity(forSessionId: live.id)
                    var obj: [String: JSONValue] = [
                        "terminal_id": .string(live.id.uuidString),
                        "session_id": .string(live.id.uuidString),
                        "profile_id": .string(profile.id.uuidString),
                        "session_index": .int(Int64(live.sessionIndex)),
                        "session_count": .int(Int64(liveSessions.count)),
                        "short_id": .string(live.shortId),
                        "unique_name": .string(profile.uniqueName),
                        "title": .string(live.title(profileName: profile.uniqueName)),
                        "custom_title": live.customTitle.map { .string($0) } ?? .null,
                        "group": .string(groupName),
                        "kind": .string(profile.kind.rawValue),
                        "status": .string(status),
                        "connected": .bool(live.status == .running),
                        "disconnected": .bool(live.status.isDisconnected),
                        "exit_code": live.status.exitCode.map { .int(Int64($0)) } ?? .null,
                        "busy": activity.busy.map { .bool($0) } ?? .null,
                        "foreground_process": activity.foregroundProcess.map { .string($0) } ?? .null,
                        "is_open_in_tab": .bool(live.isOpenInTab),
                        "cols": .int(Int64(live.cols)),
                        "rows": .int(Int64(live.rows)),
                        "mcp_access": .string(store.effectiveMCPAccess(for: profile).rawValue),
                    ]
                    appendSSHFields(from: profile, into: &obj)
                    results.append(.object(obj))
                }
            }
        }

        approvalManager.recordActivity(MCPActivityEntry(
            toolName: "list_terminals",
            targetDescription: groupFilter ?? "all",
            outcome: .succeeded,
            detail: L10n.tr("router.list_terminals.detail", results.count)
        ))
        return toolSuccess(id: id, jsonString: encodeJSON(.object(["terminals": .array(results)])))
    }

    private func appendSSHFields(from profile: TerminalProfile, into obj: inout [String: JSONValue]) {
        if let ssh = profile.ssh {
            obj["ssh_host"] = .string(ssh.host)
            obj["ssh_port"] = .int(Int64(ssh.port))
            if let user = ssh.username {
                obj["ssh_user"] = .string(user)
            }
        }
    }

    private func handleCreateTerminal(id: JSONRPCId?, args: [String: JSONValue]) async -> JSONRPCResponse {
        guard let uniqueName = args["unique_name"]?.stringValue,
              let groupName = args["group"]?.stringValue,
              let kindRaw = args["kind"]?.stringValue,
              let kind = TerminalKind(rawValue: kindRaw)
        else {
            return toolError(id: id, message: "create_terminal requires 'unique_name', 'group', and 'kind' ('local'|'ssh').")
        }

        let openNow = args["open_now"]?.boolValue ?? true
        let focusTab = args["focus"]?.boolValue ?? false
        let startupCmd = args["startup_command"]?.stringValue
        let trimmedStartup = startupCmd?.trimmingCharacters(in: .whitespacesAndNewlines)
        let hasStartup = (trimmedStartup?.isEmpty == false)
        let shellArg = args["shell"]?.stringValue?.trimmingCharacters(in: .whitespacesAndNewlines)
        if let shellArg, shellArg.rangeOfCharacter(from: .controlCharacters) != nil {
            return toolError(id: id, message: "INVALID_SHELL: 'shell' must not contain control characters.")
        }
        let isCustomShell = (kind == .local && !SSHCommandBuilder.isStandardTrustedShell(shellArg))

        let sshHost = args["ssh_host"]?.stringValue
        if kind == .ssh && (sshHost == nil || sshHost!.trimmingCharacters(in: .whitespaces).isEmpty) {
            return toolError(id: id, message: "When kind is 'ssh', 'ssh_host' is required.")
        }

        let sshConfig: SSHConfig? = kind == .ssh ? SSHConfig(
            host: sshHost!,
            port: args["ssh_port"]?.intValue ?? 22,
            username: args["ssh_user"]?.stringValue,
            identityFile: args["ssh_identity_file"]?.stringValue,
            proxyJump: args["ssh_proxy_jump"]?.stringValue,
            useSSHConfigAlias: args["use_ssh_config_alias"]?.boolValue ?? false
        ) : nil

        if let sshConfig, let validationError = SSHCommandBuilder.validateSSHConfig(sshConfig) {
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "create_terminal",
                targetDescription: uniqueName,
                commandPreview: sshConfig.host,
                outcome: .blocked,
                detail: validationError
            ))
            return toolError(id: id, message: validationError)
        }

        let existingGroup = store.group(named: groupName)
        let groupAccess = existingGroup?.defaultMCPAccess ?? .inheritPolicy

        var previewParts: [String] = []
        if kind == .ssh, let sshConfig {
            previewParts.append("ssh \(sshConfig.displayEndpoint)")
        } else if let shellArg, !shellArg.isEmpty {
            previewParts.append(shellArg)
        } else {
            previewParts.append("local shell")
        }
        if let trimmedStartup, !trimmedStartup.isEmpty {
            previewParts.append("&& \(trimmedStartup)")
        }
        let gateCommand = previewParts.joined(separator: " ")
        let extraReasons = isCustomShell ? [L10n.tr("risk.custom_shell", shellArg ?? "")] : []

        let needsGate = openNow
            || hasStartup
            || isCustomShell
            || groupAccess == .readOnly
            || groupAccess == .alwaysAsk
            || store.securityPolicy.mode == .strict

        if needsGate {
            let gate = await checkSecurityGate(
                toolName: "create_terminal",
                command: gateCommand,
                profile: nil,
                effectiveAccessOverride: groupAccess,
                extraRiskReasons: extraReasons,
                targetName: uniqueName,
                targetGroup: existingGroup?.name ?? groupName,
                targetKind: kind,
                isBroadcast: false
            )
            if let denial = gate {
                return toolError(id: id, message: denial)
            }
        }

        do {
            let group = try store.findOrCreateGroup(named: groupName)
            let profile = try store.createProfile(
                uniqueName: uniqueName,
                groupId: group.id,
                kind: kind,
                localShell: shellArg,
                workingDirectory: args["working_dir"]?.stringValue,
                startupCommand: startupCmd,
                ssh: sshConfig
            )

            var openedSessionId: UUID?
            if openNow {
                openedSessionId = try sessionManager.openSession(for: profile, focusTab: focusTab, forceNew: true)
            }

            let effectiveId = openedSessionId ?? profile.id
            let effectiveShort = String(effectiveId.uuidString.prefix(8)).lowercased()

            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "create_terminal",
                targetDescription: "\(profile.uniqueName) [#\(effectiveShort)] (\(group.name))",
                outcome: .succeeded,
                detail: openNow ? L10n.tr("router.create.opened_detail") : L10n.tr("router.create.saved_detail")
            ))
            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "created": .bool(true),
                "terminal_id": .string(effectiveId.uuidString),
                "session_id": openedSessionId.map { .string($0.uuidString) } ?? .null,
                "profile_id": .string(profile.id.uuidString),
                "short_id": .string(effectiveShort),
                "unique_name": .string(profile.uniqueName),
                "group": .string(group.name),
                "kind": .string(profile.kind.rawValue),
                "opened": .bool(openNow),
            ])))
        } catch {
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "create_terminal",
                targetDescription: uniqueName,
                outcome: .failed,
                detail: error.localizedDescription
            ))
            return toolError(id: id, message: error.localizedDescription)
        }
    }

    private func handleOpenTerminal(id: JSONRPCId?, args: [String: JSONValue]) async -> JSONRPCResponse {
        let profile: TerminalProfile
        switch resolveProfile(from: args) {
        case .success(let p): profile = p
        case .failure(let err): return toolError(id: id, message: err.message)
        }
        let focusTab = args["focus"]?.boolValue ?? false
        let forceNew = args["new_session"]?.boolValue ?? false
        let waitUntilConnected = args["wait_until_connected"]?.boolValue ?? true
        let waitSeconds = min(max(args["timeout_seconds"]?.doubleValue ?? 30, 1), 600)

        if profile.kind == .ssh, let ssh = profile.ssh, let validationError = SSHCommandBuilder.validateSSHConfig(ssh) {
            return toolError(id: id, message: validationError)
        }

        let willSpawnProcess = forceNew || sessionManager.liveSessions(for: profile.id).isEmpty
        if willSpawnProcess {
            let trimmedStartup = profile.startupCommand?.trimmingCharacters(in: .whitespacesAndNewlines)
            let hasStartup = (trimmedStartup?.isEmpty == false)
            let isCustomShell = (profile.kind == .local && !SSHCommandBuilder.isStandardTrustedShell(profile.localShell))
            let effectiveAccess = store.effectiveMCPAccess(for: profile)

            if effectiveAccess == .readOnly && (hasStartup || isCustomShell) {
                let reason = L10n.tr("risk.read_only")
                approvalManager.recordActivity(MCPActivityEntry(
                    toolName: "open_terminal",
                    targetDescription: profile.uniqueName,
                    commandPreview: trimmedStartup ?? profile.localShell,
                    outcome: .blocked,
                    detail: reason
                ))
                return toolError(id: id, message: "MCP_ACCESS_DENIED: \(reason)")
            }

            if hasStartup || isCustomShell || profile.kind == .ssh || store.securityPolicy.mode == .strict || effectiveAccess == .alwaysAsk {
                var previewParts: [String] = []
                if profile.kind == .ssh {
                    previewParts.append("ssh \(profile.ssh?.displayEndpoint ?? profile.uniqueName)")
                } else {
                    previewParts.append(profile.localShell ?? "local shell")
                }
                if let trimmedStartup, !trimmedStartup.isEmpty {
                    previewParts.append("&& \(trimmedStartup)")
                }
                let extraReasons = isCustomShell ? [L10n.tr("risk.custom_shell", profile.localShell ?? "")] : []
                if effectiveAccess != .readOnly {
                    let gate = await checkSecurityGate(
                        toolName: "open_terminal",
                        command: previewParts.joined(separator: " "),
                        profile: profile,
                        extraRiskReasons: extraReasons,
                        targetName: profile.uniqueName,
                        targetGroup: store.group(byId: profile.groupId)?.name,
                        targetKind: profile.kind,
                        isBroadcast: false
                    )
                    if let denial = gate {
                        return toolError(id: id, message: denial)
                    }
                }
            }
        }

        do {
            // The output of an earlier connection in the same session says nothing about this one.
            let previousSeqs = Dictionary(uniqueKeysWithValues: sessionManager.liveSessions(for: profile.id)
                .filter { !$0.status.isActive }
                .map { ($0.id, (try? sessionManager.readOutput(forSessionId: $0.id, sinceSeq: 0, stripANSI: false).nextSeq) ?? 0) })
            let sessionId = try sessionManager.openSession(for: profile, focusTab: focusTab, forceNew: forceNew)
            let connection = waitUntilConnected
                ? try await waitForConnection(of: sessionId, sinceSeq: previousSeqs[sessionId] ?? 0, timeoutSeconds: waitSeconds)
                : ConnectionWait()
            let live = sessionManager.liveSession(bySessionId: sessionId)
            let shortId = live?.shortId ?? String(sessionId.uuidString.prefix(8)).lowercased()

            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "open_terminal",
                targetDescription: "\(profile.uniqueName) [#\(shortId)]",
                outcome: .succeeded,
                detail: forceNew ? L10n.tr("router.open.new_detail") : L10n.tr("router.open.existing_detail")
            ))
            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "opened": .bool(true),
                "terminal_id": .string(sessionId.uuidString),
                "session_id": .string(sessionId.uuidString),
                "profile_id": .string(profile.id.uuidString),
                "session_index": .int(Int64(live?.sessionIndex ?? 1)),
                "short_id": .string(shortId),
                "unique_name": .string(profile.uniqueName),
                "status": .string(live?.status.statusString ?? "idle"),
                "connected": .bool(live?.status == .running),
                "disconnected": .bool(live?.status.isDisconnected ?? false),
                "exit_code": live?.status.exitCode.map { .int(Int64($0)) } ?? .null,
                "timed_out": .bool(connection.timedOut),
                "requires_interaction": .bool(connection.prompt != nil),
                "interaction_prompt": connection.prompt.map { .string($0.rawValue) } ?? .null,
                "fatal_error": connection.fatalError.map { .string($0.rawValue) } ?? .null,
            ])))
        } catch {
            return toolError(id: id, message: error.localizedDescription)
        }
    }

    private struct ConnectionWait {
        var timedOut = false
        var prompt: SSHInteractivePromptKind?
        var fatalError: SSHFatalErrorKind?
    }

    /// Waits while an SSH session connects: until its remote shell answers, `ssh` asks for something such as a
    /// password, the connection fails, or the time is up. Unlike `reconnect_terminal` it does not try again.
    private func waitForConnection(of sessionId: UUID, sinceSeq: UInt64, timeoutSeconds: Double) async throws -> ConnectionWait {
        let deadline = Date().addingTimeInterval(timeoutSeconds)
        var lastSeq = sinceSeq
        var lastOutputAt = Date()
        while let status = sessionManager.liveSession(bySessionId: sessionId)?.status {
            guard status == .connecting || status.isDisconnected else { break }
            let output = try sessionManager.readOutput(forSessionId: sessionId, sinceSeq: sinceSeq, stripANSI: true)
            if status.isDisconnected {
                return ConnectionWait(fatalError: SSHConnectionStateDetector.detectFatalError(inStrippedText: output.text))
            }
            if output.nextSeq != lastSeq {
                lastSeq = output.nextSeq
                lastOutputAt = Date()
            } else if Date().timeIntervalSince(lastOutputAt) >= 0.45,
                      let prompt = SSHConnectionStateDetector.detectInteractivePrompt(inStrippedText: output.text)
            {
                return ConnectionWait(prompt: prompt)
            }
            if Date() >= deadline {
                return ConnectionWait(timedOut: true)
            }
            try await Task.sleep(nanoseconds: 100_000_000)
        }
        return ConnectionWait()
    }

    private func handleReconnectTerminal(id: JSONRPCId?, args: [String: JSONValue]) async -> JSONRPCResponse {
        var targetSessionId: UUID?
        let profile: TerminalProfile

        // 1. Check if caller supplied an exact live/disconnected session_id or prefix
        if let idStr = extractIdArg(from: args) {
            if let uuid = UUID(uuidString: idStr),
               let live = sessionManager.liveSession(bySessionId: uuid),
               let owner = store.profile(byId: live.profileId)
            {
                targetSessionId = live.id
                profile = owner
            } else {
                let lowered = idStr.lowercased()
                let livePrefixMatches = sessionManager.allLiveSessions().filter {
                    $0.id.uuidString.lowercased().hasPrefix(lowered)
                }
                if livePrefixMatches.count == 1,
                   let owner = store.profile(byId: livePrefixMatches[0].profileId)
                {
                    targetSessionId = livePrefixMatches[0].id
                    profile = owner
                } else if livePrefixMatches.count > 1 {
                    let desc = livePrefixMatches.map { "#\($0.shortId) (\($0.id.uuidString))" }.joined(separator: ", ")
                    return toolError(id: id, message: "Ambiguous session_id prefix '\(idStr)': \(desc). Provide full session_id.")
                } else {
                    switch resolveProfile(from: args) {
                    case .success(let p): profile = p
                    case .failure(let err): return toolError(id: id, message: err.message)
                    }
                }
            }
        } else {
            switch resolveProfile(from: args) {
            case .success(let p): profile = p
            case .failure(let err): return toolError(id: id, message: err.message)
            }
        }

        // 2. If only profile was specified, prefer a single disconnected session; fail cleanly if ambiguous
        if targetSessionId == nil {
            let sessions = sessionManager.liveSessions(for: profile.id)
            let disconnected = sessions.filter { $0.status.isDisconnected }
            if disconnected.count == 1 {
                targetSessionId = disconnected[0].id
            } else if disconnected.count > 1 {
                let choices = disconnected.map {
                    paneChoiceDescription($0, profile: profile, detail: "#\($0.shortId)")
                }.joined(separator: "; ")
                return toolError(
                    id: id,
                    message: "Multiple disconnected sessions exist for '\(profile.uniqueName)'. Specify 'session_id': [\(choices)]"
                )
            } else if sessions.count == 1 {
                targetSessionId = sessions[0].id
            } else if sessions.count > 1 {
                let choices = sessions.map {
                    paneChoiceDescription($0, profile: profile, detail: "#\($0.shortId), \($0.status.statusString)")
                }.joined(separator: "; ")
                return toolError(
                    id: id,
                    message: "Multiple live split sessions are open for '\(profile.uniqueName)'. Specify 'session_id': [\(choices)]"
                )
            }
        }

        let waitUntilConnected = args["wait_until_connected"]?.boolValue ?? true
        let timeoutSeconds = args["timeout_seconds"]?.doubleValue ?? 120.0
        let retryIntervalSeconds = args["retry_interval_seconds"]?.doubleValue ?? 3.0
        let initialDelaySeconds = args["initial_delay_seconds"]?.doubleValue ?? 0.0
        let force = args["force"]?.boolValue ?? false
        let focusTab = args["focus"]?.boolValue ?? false

        if profile.kind == .ssh, let ssh = profile.ssh, let validationError = SSHCommandBuilder.validateSSHConfig(ssh) {
            return toolError(id: id, message: validationError)
        }

        let hasStartup = (profile.startupCommand?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty == false)
        if store.effectiveMCPAccess(for: profile) == .readOnly && (force || hasStartup) {
            let reason = L10n.tr("risk.read_only")
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "reconnect_terminal",
                targetDescription: profile.uniqueName,
                outcome: .blocked,
                detail: reason
            ))
            return toolError(id: id, message: "MCP_ACCESS_DENIED: \(reason)")
        }

        do {
            let result = try await sessionManager.reconnectSession(
                sessionId: targetSessionId,
                profile: profile,
                focusTab: focusTab,
                force: force,
                waitUntilConnected: waitUntilConnected,
                initialDelaySeconds: initialDelaySeconds,
                timeoutSeconds: timeoutSeconds,
                retryIntervalSeconds: retryIntervalSeconds
            )
            let shortId = String(result.sessionId.uuidString.prefix(8)).lowercased()
            let detail: String
            if result.alreadyConnected {
                detail = L10n.tr("router.reconnect.already")
            } else if result.connected {
                detail = L10n.tr("router.reconnect.ok", result.attempts, result.elapsedSeconds)
            } else if result.requiresInteraction, let prompt = result.interactionPrompt {
                detail = L10n.tr("router.reconnect.prompt", prompt.rawValue)
            } else if let fatal = result.fatalError {
                detail = L10n.tr("router.reconnect.fatal", fatal.rawValue)
            } else if result.timedOut {
                detail = L10n.tr("router.reconnect.timeout", result.attempts)
            } else {
                detail = L10n.tr("router.reconnect.started", result.status.statusString)
            }

            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "reconnect_terminal",
                targetDescription: "\(profile.uniqueName) [#\(shortId)]",
                outcome: (result.connected || !waitUntilConnected || result.requiresInteraction) ? .succeeded : .failed,
                detail: detail
            ))

            var payload: [String: JSONValue] = [
                "reconnected": .bool(result.reconnected),
                "connected": .bool(result.connected),
                "already_connected": .bool(result.alreadyConnected),
                "terminal_id": .string(result.sessionId.uuidString),
                "session_id": .string(result.sessionId.uuidString),
                "profile_id": .string(result.profileId.uuidString),
                "session_index": .int(Int64(result.sessionIndex)),
                "short_id": .string(shortId),
                "unique_name": .string(profile.uniqueName),
                "status": .string(result.status.statusString),
                "disconnected": .bool(result.status.isDisconnected),
                "exit_code": result.status.exitCode.map { .int(Int64($0)) } ?? .null,
                "attempts": .int(Int64(result.attempts)),
                "elapsed_seconds": .double((result.elapsedSeconds * 10).rounded() / 10),
                "timed_out": .bool(result.timedOut),
                "requires_interaction": .bool(result.requiresInteraction),
                "interaction_prompt": result.interactionPrompt.map { .string($0.rawValue) } ?? .null,
                "fatal_error": result.fatalError.map { .string($0.rawValue) } ?? .null,
                "output": .string(specialKeyStore.redactSecrets(in: result.output)),
                "next_seq": .int(Int64(result.nextSeq)),
            ]
            if args["include_screen_tail"]?.boolValue ?? false {
                payload["screen_tail"] = .string(specialKeyStore.redactSecrets(in: result.screenTail))
            }
            if let message = result.message {
                payload["message"] = .string(message)
            }
            return toolSuccess(id: id, jsonString: encodeJSON(.object(payload)))
        } catch {
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "reconnect_terminal",
                targetDescription: profile.uniqueName,
                outcome: .failed,
                detail: error.localizedDescription
            ))
            return toolError(id: id, message: error.localizedDescription)
        }
    }

    private func handleCloseTerminal(id: JSONRPCId?, args: [String: JSONValue]) async -> JSONRPCResponse {
        let deleteProfile = args["delete_profile"]?.boolValue ?? false

        // If exact live session_id was given and delete_profile is false, close ONLY that single split session
        if !deleteProfile, let idStr = extractIdArg(from: args) {
            let exactLive: LiveSessionSummary?
            if let uuid = UUID(uuidString: idStr) {
                exactLive = sessionManager.liveSession(bySessionId: uuid)
            } else {
                let lowered = idStr.lowercased()
                let matches = sessionManager.allLiveSessions().filter { $0.id.uuidString.lowercased().hasPrefix(lowered) }
                exactLive = matches.count == 1 ? matches[0] : nil
            }
            if let live = exactLive, let profile = store.profile(byId: live.profileId) {
                let gate = await checkSecurityGate(
                    toolName: "close_terminal",
                    command: "close session '\(profile.uniqueName)' [#\(live.shortId)]",
                    profile: profile,
                    targetName: "\(profile.uniqueName) [#\(live.shortId)]",
                    targetGroup: store.group(byId: profile.groupId)?.name,
                    targetKind: profile.kind,
                    isBroadcast: false
                )
                if let denial = gate {
                    return toolError(id: id, message: denial)
                }
                sessionManager.closeSession(bySessionId: live.id)
                approvalManager.recordActivity(MCPActivityEntry(
                    toolName: "close_terminal",
                    targetDescription: "\(profile.uniqueName) [#\(live.shortId)]",
                    outcome: .succeeded,
                    detail: L10n.tr("router.close.single")
                ))
                return toolSuccess(id: id, jsonString: encodeJSON(.object([
                    "closed": .bool(true),
                    "terminal_id": .string(live.id.uuidString),
                    "session_id": .string(live.id.uuidString),
                    "profile_id": .string(profile.id.uuidString),
                    "short_id": .string(live.shortId),
                    "unique_name": .string(profile.uniqueName),
                    "deleted_profile": .bool(false),
                ])))
            }
        }

        let profile: TerminalProfile
        switch resolveProfile(from: args) {
        case .success(let p): profile = p
        case .failure(let err): return toolError(id: id, message: err.message)
        }

        let gate = await checkSecurityGate(
            toolName: "close_terminal",
            command: deleteProfile ? "close & delete profile '\(profile.uniqueName)'" : "close all sessions of '\(profile.uniqueName)'",
            profile: profile,
            targetName: profile.uniqueName,
            targetGroup: store.group(byId: profile.groupId)?.name,
            targetKind: profile.kind,
            isBroadcast: false
        )
        if let denial = gate {
            return toolError(id: id, message: denial)
        }

        sessionManager.closeSessions(for: profile.id)
        if deleteProfile {
            store.deleteProfile(id: profile.id)
        }
        approvalManager.recordActivity(MCPActivityEntry(
            toolName: "close_terminal",
            targetDescription: "\(profile.uniqueName) [#\(profile.shortId)]",
            outcome: .succeeded,
            detail: deleteProfile ? L10n.tr("router.close.deleted") : L10n.tr("router.close.all")
        ))
        return toolSuccess(id: id, jsonString: encodeJSON(.object([
            "closed": .bool(true),
            "terminal_id": .string(profile.id.uuidString),
            "profile_id": .string(profile.id.uuidString),
            "short_id": .string(profile.shortId),
            "unique_name": .string(profile.uniqueName),
            "deleted_profile": .bool(deleteProfile),
        ])))
    }

    private func handleRenameTerminal(id: JSONRPCId?, args: [String: JSONValue]) async -> JSONRPCResponse {
        let profile: TerminalProfile
        switch resolveProfile(from: args) {
        case .success(let p): profile = p
        case .failure(let err): return toolError(id: id, message: err.message)
        }

        let currentAccess = store.effectiveMCPAccess(for: profile)
        if currentAccess == .readOnly {
            let reason = L10n.tr("risk.read_only")
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "rename_terminal",
                targetDescription: profile.uniqueName,
                outcome: .blocked,
                detail: reason
            ))
            return toolError(id: id, message: "MCP_ACCESS_DENIED: \(reason)")
        }

        let requestedGroupName = args["new_group"]?.stringValue?.trimmingCharacters(in: .whitespacesAndNewlines)
        let existingTargetGroup = requestedGroupName.flatMap { store.group(named: $0) }
        let elevatesToAutoApprove = (profile.mcpAccess == .inheritPolicy && existingTargetGroup?.defaultMCPAccess == .autoApprove && currentAccess != .autoApprove)

        if elevatesToAutoApprove || store.securityPolicy.mode == .strict || currentAccess == .alwaysAsk {
            let extra = elevatesToAutoApprove ? [L10n.tr("risk.privilege_change")] : []
            let movePreview = "rename/move '\(profile.uniqueName)' -> name='\(args["new_unique_name"]?.stringValue ?? profile.uniqueName)', group='\(requestedGroupName ?? store.group(byId: profile.groupId)?.name ?? "")'"
            let gate = await checkSecurityGate(
                toolName: "rename_terminal",
                command: movePreview,
                profile: profile,
                extraRiskReasons: extra,
                targetName: profile.uniqueName,
                targetGroup: store.group(byId: profile.groupId)?.name,
                targetKind: profile.kind,
                isBroadcast: false
            )
            if let denial = gate {
                return toolError(id: id, message: denial)
            }
        }

        do {
            var targetGroupId: UUID?
            if let newGroupName = args["new_group"]?.stringValue {
                targetGroupId = try store.findOrCreateGroup(named: newGroupName).id
            }
            let updated = try store.renameProfile(
                id: profile.id,
                newUniqueName: args["new_unique_name"]?.stringValue,
                newGroupId: targetGroupId
            )
            let groupName = store.group(byId: updated.groupId)?.name ?? ""
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "rename_terminal",
                targetDescription: "\(profile.uniqueName) -> \(updated.uniqueName) [#\(updated.shortId)]",
                outcome: .succeeded,
                detail: L10n.tr("router.rename.detail", groupName)
            ))
            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "terminal_id": .string(updated.id.uuidString),
                "profile_id": .string(updated.id.uuidString),
                "short_id": .string(updated.shortId),
                "unique_name": .string(updated.uniqueName),
                "group": .string(groupName),
            ])))
        } catch {
            return toolError(id: id, message: error.localizedDescription)
        }
    }

    private func handleReadScreen(id: JSONRPCId?, args: [String: JSONValue]) -> JSONRPCResponse {
        let target: ResolvedLiveSession
        switch resolveLiveSession(from: args) {
        case .success(let t): target = t
        case .failure(let err): return toolError(id: id, message: err.message)
        }
        let maxLines = max(1, min(args["lines"]?.intValue ?? 100, 2000))
        let includeANSI = args["include_ansi"]?.boolValue ?? false

        do {
            let snapshot = try sessionManager.readScreen(forSessionId: target.session.id, maxLines: maxLines, includeANSI: includeANSI)
            let activity = sessionManager.activity(forSessionId: target.session.id)
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "read_terminal_screen",
                targetDescription: target.label,
                outcome: .succeeded,
                detail: L10n.tr("router.read_screen.detail", snapshot.cols, snapshot.rows, snapshot.nextSeq)
            ))
            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "terminal_id": .string(target.session.id.uuidString),
                "session_id": .string(target.session.id.uuidString),
                "profile_id": .string(target.profile.id.uuidString),
                "session_index": .int(Int64(target.session.sessionIndex)),
                "short_id": .string(target.session.shortId),
                "unique_name": .string(target.profile.uniqueName),
                "status": .string(snapshot.status.statusString),
                "connected": .bool(snapshot.status == .running),
                "disconnected": .bool(snapshot.status.isDisconnected),
                "exit_code": snapshot.status.exitCode.map { .int(Int64($0)) } ?? .null,
                "busy": activity.busy.map { .bool($0) } ?? .null,
                "foreground_process": activity.foregroundProcess.map { .string($0) } ?? .null,
                "cols": .int(Int64(snapshot.cols)),
                "rows": .int(Int64(snapshot.rows)),
                "next_seq": .int(Int64(snapshot.nextSeq)),
                "screen": .string(specialKeyStore.redactSecrets(in: snapshot.text)),
            ])))
        } catch {
            return toolError(id: id, message: error.localizedDescription)
        }
    }

    /// The session the user is looking at: its screen, tab title, and, for local sessions, the shell's working
    /// directory. Voice and AI tools use it as context; reading needs no approval, like `read_terminal_screen`.
    private func handleReadFocused(id: JSONRPCId?, args: [String: JSONValue]) -> JSONRPCResponse {
        guard let sessionId = sessionManager.focusedSessionId,
              let session = sessionManager.liveSession(bySessionId: sessionId),
              let profile = store.profile(byId: session.profileId)
        else {
            return toolSuccess(id: id, jsonString: encodeJSON(.object(["focused": .bool(false)])))
        }
        let maxLines = max(1, min(args["lines"]?.intValue ?? 200, 2000))
        let target = ResolvedLiveSession(profile: profile, session: session)

        do {
            let snapshot = try sessionManager.readScreen(forSessionId: sessionId, maxLines: maxLines, includeANSI: false)
            let activity = sessionManager.activity(forSessionId: sessionId)
            let directory = profile.kind == .local ? sessionManager.workingDirectory(forSessionId: sessionId) : nil
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "read_focused_terminal",
                targetDescription: target.label,
                outcome: .succeeded,
                detail: L10n.tr("router.read_screen.detail", snapshot.cols, snapshot.rows, snapshot.nextSeq)
            ))
            var obj: [String: JSONValue] = [
                "focused": .bool(true),
                "terminal_id": .string(sessionId.uuidString),
                "session_id": .string(sessionId.uuidString),
                "profile_id": .string(profile.id.uuidString),
                "session_index": .int(Int64(session.sessionIndex)),
                "short_id": .string(session.shortId),
                "unique_name": .string(profile.uniqueName),
                "title": .string(session.title(profileName: profile.uniqueName)),
                "custom_title": session.customTitle.map { .string($0) } ?? .null,
                "group": .string(store.group(byId: profile.groupId)?.name ?? "Unknown"),
                "kind": .string(profile.kind.rawValue),
                "status": .string(snapshot.status.statusString),
                "busy": activity.busy.map { .bool($0) } ?? .null,
                "foreground_process": activity.foregroundProcess.map { .string($0) } ?? .null,
                "working_directory": directory.map { .string($0) } ?? .null,
                "cols": .int(Int64(snapshot.cols)),
                "rows": .int(Int64(snapshot.rows)),
                "next_seq": .int(Int64(snapshot.nextSeq)),
                "screen": .string(specialKeyStore.redactSecrets(in: snapshot.text)),
            ]
            appendSSHFields(from: profile, into: &obj)
            return toolSuccess(id: id, jsonString: encodeJSON(.object(obj)))
        } catch {
            return toolError(id: id, message: error.localizedDescription)
        }
    }

    private func handleReadOutput(id: JSONRPCId?, args: [String: JSONValue]) -> JSONRPCResponse {
        let target: ResolvedLiveSession
        switch resolveLiveSession(from: args) {
        case .success(let t): target = t
        case .failure(let err): return toolError(id: id, message: err.message)
        }
        let sinceSeq = UInt64(max(0, args["since_seq"]?.intValue ?? 0))
        let stripANSI = args["strip_ansi"]?.boolValue ?? true

        do {
            let output = try sessionManager.readOutput(forSessionId: target.session.id, sinceSeq: sinceSeq, stripANSI: stripANSI)
            let liveStatus = sessionManager.liveSession(bySessionId: target.session.id)?.status ?? target.session.status
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "read_terminal_output",
                targetDescription: target.label,
                outcome: .succeeded,
                detail: "since_seq=\(sinceSeq) -> next_seq=\(output.nextSeq)"
            ))
            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "terminal_id": .string(target.session.id.uuidString),
                "session_id": .string(target.session.id.uuidString),
                "profile_id": .string(target.profile.id.uuidString),
                "session_index": .int(Int64(target.session.sessionIndex)),
                "short_id": .string(target.session.shortId),
                "unique_name": .string(target.profile.uniqueName),
                "status": .string(liveStatus.statusString),
                "connected": .bool(liveStatus == .running),
                "disconnected": .bool(liveStatus.isDisconnected),
                "exit_code": liveStatus.exitCode.map { .int(Int64($0)) } ?? .null,
                "output": .string(specialKeyStore.redactSecrets(in: output.text)),
                "next_seq": .int(Int64(output.nextSeq)),
                "truncated": .bool(output.truncated),
            ])))
        } catch {
            return toolError(id: id, message: error.localizedDescription)
        }
    }

    private func handleSendInput(id: JSONRPCId?, args: [String: JSONValue]) async -> JSONRPCResponse {
        let target: ResolvedLiveSession
        switch resolveLiveSession(from: args) {
        case .success(let t): target = t
        case .failure(let err): return toolError(id: id, message: err.message)
        }
        if case .disconnected(let exitCode) = target.session.status {
            return toolError(
                id: id,
                message: TerminalSessionError.sessionDisconnected(name: target.label, exitCode: exitCode).localizedDescription
            )
        }

        let text = args["text"]?.stringValue
        let key = args["key"]?.stringValue
        guard text != nil || key != nil else {
            return toolError(id: id, message: "send_input requires 'text' or 'key'.")
        }

        var payload = Data()
        if let text {
            payload.append(Data(text.utf8))
        }
        if let key {
            guard let encoded = TerminalControlKey.encode(key) else {
                return toolError(id: id, message: TerminalSessionError.invalidControlKey(key).localizedDescription)
            }
            payload.append(encoded)
        }

        let normalizedKey = key?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let priorBuffered = pendingInputBySession[target.session.id] ?? ""
        let combinedLine = priorBuffered + (text ?? "")
        let preview = [text, key.map { "<\($0)>" }].compactMap { $0 }.joined(separator: " ")
        let evaluationText = [combinedLine.isEmpty ? nil : combinedLine, key.map { "<\($0)>" }]
            .compactMap { $0 }
            .joined(separator: " ")

        let gate = await checkSecurityGate(
            toolName: "send_input",
            command: evaluationText,
            profile: target.profile,
            targetName: target.label,
            targetGroup: store.group(byId: target.profile.groupId)?.name,
            targetKind: target.profile.kind,
            isBroadcast: false
        )
        if let denial = gate {
            pendingInputBySession.removeValue(forKey: target.session.id)
            return toolError(id: id, message: denial)
        }

        let submitsOrInterrupts = (text?.contains("\r") == true)
            || (text?.contains("\n") == true)
            || normalizedKey == "enter"
            || normalizedKey == "return"
            || normalizedKey == "ctrl+c"
            || normalizedKey == "ctrl+d"
            || normalizedKey == "ctrl+u"
        if submitsOrInterrupts {
            pendingInputBySession.removeValue(forKey: target.session.id)
        } else if !combinedLine.isEmpty {
            pendingInputBySession[target.session.id] = String(combinedLine.suffix(2048))
        }

        do {
            try sessionManager.sendInput(toSessionId: target.session.id, data: payload)
            let liveStatus = sessionManager.liveSession(bySessionId: target.session.id)?.status ?? target.session.status
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "send_input",
                targetDescription: target.label,
                commandPreview: preview,
                outcome: .succeeded,
                detail: L10n.tr("router.send_input.detail", payload.count)
            ))
            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "sent": .bool(true),
                "terminal_id": .string(target.session.id.uuidString),
                "session_id": .string(target.session.id.uuidString),
                "profile_id": .string(target.profile.id.uuidString),
                "session_index": .int(Int64(target.session.sessionIndex)),
                "short_id": .string(target.session.shortId),
                "unique_name": .string(target.profile.uniqueName),
                "status": .string(liveStatus.statusString),
                "bytes": .int(Int64(payload.count)),
            ])))
        } catch {
            return toolError(id: id, message: error.localizedDescription)
        }
    }

    private func handleRunCommand(id: JSONRPCId?, args: [String: JSONValue]) async -> JSONRPCResponse {
        let target: ResolvedLiveSession
        switch resolveLiveSession(from: args) {
        case .success(let t): target = t
        case .failure(let err): return toolError(id: id, message: err.message)
        }
        if case .disconnected(let exitCode) = target.session.status {
            return toolError(
                id: id,
                message: TerminalSessionError.sessionDisconnected(name: target.label, exitCode: exitCode).localizedDescription
            )
        }
        guard let command = args["command"]?.stringValue else {
            return toolError(id: id, message: "run_command requires 'command'.")
        }
        let waitFor = args["wait_for"]?.stringValue.flatMap { $0.isEmpty ? nil : $0 }
        if let waitFor, (try? NSRegularExpression(pattern: waitFor)) == nil {
            return toolError(id: id, message: "run_command: 'wait_for' is not a valid regular expression.")
        }
        let request = CommandRunRequest(
            command: command,
            timeoutSeconds: args["timeout_seconds"]?.doubleValue ?? 5.0,
            waitForPattern: waitFor,
            allowBusy: args["allow_busy"]?.boolValue ?? false,
            includeScreenTail: args["include_screen_tail"]?.boolValue ?? false
        )
        // Checked again when the command is sent; this spares the user an approval for a command that cannot run.
        let activity = sessionManager.activity(forSessionId: target.session.id)
        if activity.busy == true, !request.allowBusy {
            let error = TerminalSessionError.sessionBusy(name: target.label, process: activity.foregroundProcess)
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "run_command",
                targetDescription: target.label,
                commandPreview: command,
                outcome: .failed,
                detail: error.localizedDescription
            ))
            return toolError(id: id, message: error.localizedDescription)
        }

        let gate = await checkSecurityGate(
            toolName: "run_command",
            command: command,
            profile: target.profile,
            targetName: target.label,
            targetGroup: store.group(byId: target.profile.groupId)?.name,
            targetKind: target.profile.kind,
            isBroadcast: false
        )
        if let denial = gate {
            return toolError(id: id, message: denial)
        }

        do {
            let result = try await sessionManager.runCommand(onSessionId: target.session.id, request: request)
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "run_command",
                targetDescription: target.label,
                commandPreview: command,
                outcome: .succeeded,
                detail: runDetail(for: result)
            ))
            var responseObj: [String: JSONValue] = [
                "terminal_id": .string(target.session.id.uuidString),
                "session_id": .string(target.session.id.uuidString),
                "profile_id": .string(target.profile.id.uuidString),
                "session_index": .int(Int64(target.session.sessionIndex)),
                "short_id": .string(target.session.shortId),
                "unique_name": .string(target.profile.uniqueName),
                "command": .string(specialKeyStore.redactSecrets(in: command)),
                "status": .string(result.status.statusString),
                "connected": .bool(result.status == .running),
                "disconnected": .bool(result.disconnected),
                "exit_code": result.exitCode.map { .int(Int64($0)) } ?? .null,
                "completed": result.completed.map { .bool($0) } ?? .null,
                "command_exit_code": result.commandExitCode.map { .int(Int64($0)) } ?? .null,
                "output": .string(specialKeyStore.redactSecrets(in: result.output)),
                "truncated": .bool(result.truncated),
                "next_seq": .int(Int64(result.nextSeq)),
                "timed_out": .bool(result.timedOut),
            ]
            if let matched = result.waitForMatched {
                responseObj["wait_for_matched"] = .bool(matched)
            }
            if let screenTail = result.screenTail {
                responseObj["screen_tail"] = .string(specialKeyStore.redactSecrets(in: screenTail))
            }
            if result.disconnected {
                let codeDesc = result.exitCode.map(String.init) ?? "unknown"
                responseObj["hint"] = .string(
                    "Session disconnected during command execution (exit_code=\(codeDesc)). If the host is rebooting, call reconnect_terminal with session_id='\(target.session.id.uuidString)' (e.g., initial_delay_seconds=5, timeout_seconds=180) to automatically wait and reconnect."
                )
            }
            return toolSuccess(id: id, jsonString: encodeJSON(.object(responseObj)))
        } catch {
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "run_command",
                targetDescription: target.label,
                commandPreview: command,
                outcome: .failed,
                detail: error.localizedDescription
            ))
            return toolError(id: id, message: error.localizedDescription)
        }
    }

    private func runDetail(for result: CommandRunResult) -> String {
        if result.disconnected {
            return L10n.tr("router.run.disconnected", result.exitCode.map(String.init) ?? "?")
        }
        if result.waitForMatched == true {
            return L10n.tr("router.run.matched")
        }
        if result.timedOut {
            return L10n.tr("router.run.timed_out")
        }
        guard result.completed == true else {
            return L10n.tr("router.run.settled")
        }
        return result.commandExitCode.map { L10n.tr("router.run.completed_code", String($0)) } ?? L10n.tr("router.run.completed")
    }

    private func handleBroadcast(id: JSONRPCId?, args: [String: JSONValue]) async -> JSONRPCResponse {
        guard let groupName = args["group"]?.stringValue,
              let group = store.group(named: groupName),
              let command = args["command"]?.stringValue
        else {
            return toolError(id: id, message: "broadcast_to_group requires valid 'group' and 'command'.")
        }

        let excluded = Set((args["exclude"]?.arrayValue ?? []).compactMap { $0.stringValue?.lowercased() })
        var writableTargets: [ResolvedLiveSession] = []
        var anyActive = false

        for profile in store.profiles(in: group.id) {
            let liveList = sessionManager.liveSessions(for: profile.id).filter { $0.status.isActive }
            for live in liveList {
                if excluded.contains(profile.uniqueName.lowercased())
                    || excluded.contains(live.id.uuidString.lowercased())
                    || excluded.contains(live.shortId.lowercased())
                {
                    continue
                }
                anyActive = true
                if store.effectiveMCPAccess(for: profile) != .readOnly {
                    writableTargets.append(ResolvedLiveSession(profile: profile, session: live))
                }
            }
        }

        guard anyActive else {
            return toolError(id: id, message: L10n.tr("router.broadcast.no_active", group.name))
        }
        guard !writableTargets.isEmpty else {
            return toolError(id: id, message: L10n.tr("router.broadcast.all_readonly", group.name))
        }

        let hasSSH = writableTargets.contains { $0.profile.kind == .ssh }
        let gate = await checkSecurityGate(
            toolName: "broadcast_to_group",
            command: command,
            profile: nil,
            targetName: "Group: \(group.name) (\(writableTargets.count) sessions)",
            targetGroup: group.name,
            targetKind: hasSSH ? .ssh : .local,
            isBroadcast: true
        )
        if let denial = gate {
            return toolError(id: id, message: denial)
        }

        var perSessionResults: [JSONValue] = []
        let payload = Data((command + "\r").utf8)
        for target in writableTargets {
            do {
                try sessionManager.sendInput(toSessionId: target.session.id, data: payload)
                perSessionResults.append(.object([
                    "terminal_id": .string(target.session.id.uuidString),
                    "session_id": .string(target.session.id.uuidString),
                    "profile_id": .string(target.profile.id.uuidString),
                    "session_index": .int(Int64(target.session.sessionIndex)),
                    "short_id": .string(target.session.shortId),
                    "unique_name": .string(target.profile.uniqueName),
                    "sent": .bool(true),
                ]))
            } catch {
                perSessionResults.append(.object([
                    "terminal_id": .string(target.session.id.uuidString),
                    "session_id": .string(target.session.id.uuidString),
                    "profile_id": .string(target.profile.id.uuidString),
                    "short_id": .string(target.session.shortId),
                    "unique_name": .string(target.profile.uniqueName),
                    "sent": .bool(false),
                    "error": .string(error.localizedDescription),
                ]))
            }
        }

        approvalManager.recordActivity(MCPActivityEntry(
            toolName: "broadcast_to_group",
            targetDescription: L10n.tr("router.broadcast.target_desc", group.name, writableTargets.count),
            commandPreview: command,
            outcome: .succeeded,
            detail: L10n.tr("router.broadcast.detail")
        ))
        return toolSuccess(id: id, jsonString: encodeJSON(.object([
            "group": .string(group.name),
            "command": .string(command),
            "results": .array(perSessionResults),
        ])))
    }

    // MARK: - Ephemeral Special Keys (1..3)

    private func formatDurationShort(_ minutes: Int) -> String {
        if minutes >= 60 && minutes % 60 == 0 {
            return L10n.tr("common.hours_short", minutes / 60)
        }
        return L10n.tr("common.minutes_short", minutes)
    }

    private func handleListSpecialKeys(id: JSONRPCId?) -> JSONRPCResponse {
        let now = Date()
        specialKeyStore.pruneExpiredGrants(at: now)
        let isoFormatter = ISO8601DateFormatter()

        let items: [JSONValue] = specialKeyStore.slots.map { slot in
            let grant = specialKeyStore.activeGrant(forSlot: slot.slot, at: now)
            let grantKind = grant?.mcpGrantKind ?? "none"
            let remaining = grant?.remainingSeconds(at: now).map { JSONValue.int(Int64($0)) } ?? .null
            let expiresAt = grant?.expiresAt.map { JSONValue.string(isoFormatter.string(from: $0)) } ?? .null

            return .object([
                "slot": .int(Int64(slot.slot)),
                "configured": .bool(slot.isConfigured),
                "label": .string(slot.displayName),
                "append_enter": .bool(slot.appendEnter),
                "mcp_grant": .string(grantKind),
                "remaining_seconds": remaining,
                "expires_at": expiresAt,
            ])
        }

        approvalManager.recordActivity(MCPActivityEntry(
            toolName: "list_special_keys",
            targetDescription: L10n.tr("router.list_keys.target"),
            outcome: .succeeded,
            detail: L10n.tr("router.list_keys.detail", specialKeyStore.slots.filter(\.isConfigured).count)
        ))
        return toolSuccess(id: id, jsonString: encodeJSON(.object([
            "special_keys": .array(items),
        ])))
    }

    private func handleSendSpecialKey(id: JSONRPCId?, args: [String: JSONValue]) async -> JSONRPCResponse {
        guard let slotNumber = args["slot"]?.intValue,
              SpecialKeyStore.validSlots.contains(slotNumber)
        else {
            return toolError(
                id: id,
                message: L10n.tr("router.key.invalid_slot")
            )
        }

        let target: ResolvedLiveSession
        switch resolveLiveSession(from: args) {
        case .success(let t): target = t
        case .failure(let err): return toolError(id: id, message: err.message)
        }

        if case .disconnected(let exitCode) = target.session.status {
            return toolError(
                id: id,
                message: TerminalSessionError.sessionDisconnected(name: target.label, exitCode: exitCode).localizedDescription
            )
        }

        if store.effectiveMCPAccess(for: target.profile) == .readOnly {
            let reason = L10n.tr("risk.read_only")
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "send_special_key",
                targetDescription: target.label,
                commandPreview: L10n.tr("special_keys.slot_title", slotNumber),
                outcome: .blocked,
                detail: reason
            ))
            return toolError(id: id, message: "MCP_ACCESS_DENIED: \(reason)")
        }

        guard let initialSlot = specialKeyStore.slot(slotNumber), initialSlot.isConfigured else {
            let msg = L10n.tr("router.key.not_configured", slotNumber)
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "send_special_key",
                targetDescription: target.label,
                commandPreview: L10n.tr("special_keys.slot_title", slotNumber),
                outcome: .failed,
                detail: L10n.tr("router.key.not_configured_detail")
            ))
            return toolError(id: id, message: msg)
        }

        let pressEnterOverride = args["press_enter"]?.boolValue
        let maskedPreview = initialSlot.maskedSummary(pressEnterOverride: pressEnterOverride)
        let now = Date()
        specialKeyStore.pruneExpiredGrants(at: now)

        var grantLabelForResponse: String
        if let active = specialKeyStore.activeGrant(forSlot: slotNumber, at: now) {
            grantLabelForResponse = active.mcpGrantKind
        } else {
            var reasons = [L10n.tr("router.key.reason_required", slotNumber, initialSlot.displayName)]
            if target.profile.kind == .ssh {
                reasons.append(L10n.tr("router.key.reason_ssh"))
            }

            let req = SpecialKeyApprovalRequest(
                slot: slotNumber,
                keyLabel: initialSlot.displayName,
                maskedPreview: maskedPreview,
                targetTerminalId: target.profile.id,
                targetName: target.label,
                targetGroup: store.group(byId: target.profile.groupId)?.name,
                targetKind: target.profile.kind,
                reasons: reasons,
                timeoutSeconds: store.securityPolicy.approvalTimeoutSeconds
            )

            let decision = await specialKeyApprovalManager.requestApproval(req)
            switch decision {
            case .approvedOnce:
                grantLabelForResponse = "once"
                approvalManager.recordActivity(MCPActivityEntry(
                    toolName: "send_special_key",
                    targetDescription: target.label,
                    commandPreview: maskedPreview,
                    outcome: .approved,
                    detail: L10n.tr("router.key.approved_once", slotNumber)
                ))

            case .approvedForDuration(let mins):
                specialKeyStore.grantMCPAccess(forSlot: slotNumber, minutes: mins)
                grantLabelForResponse = "temporary"
                let durationText = formatDurationShort(mins)
                approvalManager.recordActivity(MCPActivityEntry(
                    toolName: "send_special_key",
                    targetDescription: target.label,
                    commandPreview: maskedPreview,
                    outcome: .approved,
                    detail: L10n.tr("router.key.approved_duration", slotNumber, durationText)
                ))

            case .approvedUntilAppExit:
                specialKeyStore.grantMCPAccessUntilExit(forSlot: slotNumber)
                grantLabelForResponse = "until_exit"
                approvalManager.recordActivity(MCPActivityEntry(
                    toolName: "send_special_key",
                    targetDescription: target.label,
                    commandPreview: maskedPreview,
                    outcome: .approved,
                    detail: L10n.tr("router.key.approved_until_quit", slotNumber)
                ))

            case .rejected(let reason):
                approvalManager.recordActivity(MCPActivityEntry(
                    toolName: "send_special_key",
                    targetDescription: target.label,
                    commandPreview: maskedPreview,
                    outcome: .rejected,
                    detail: reason
                ))
                return toolError(id: id, message: "USER_REJECTED: \(reason)")

            case .timedOut:
                approvalManager.recordActivity(MCPActivityEntry(
                    toolName: "send_special_key",
                    targetDescription: target.label,
                    commandPreview: maskedPreview,
                    outcome: .rejected,
                    detail: L10n.tr("router.key.timeout_detail")
                ))
                return toolError(
                    id: id,
                    message: L10n.tr("router.key.timeout_err", slotNumber, store.securityPolicy.approvalTimeoutSeconds)
                )
            }
        }

        // Re-verify slot and live session after awaiting interactive approval
        guard let liveSlot = specialKeyStore.slot(slotNumber),
              liveSlot.isConfigured,
              let payload = specialKeyStore.payloadData(forSlot: slotNumber, pressEnterOverride: pressEnterOverride)
        else {
            return toolError(
                id: id,
                message: L10n.tr("router.key.cleared_during_approval", slotNumber)
            )
        }

        if let currentLive = sessionManager.liveSession(bySessionId: target.session.id),
           case .disconnected(let exitCode) = currentLive.status
        {
            return toolError(
                id: id,
                message: TerminalSessionError.sessionDisconnected(name: target.label, exitCode: exitCode).localizedDescription
            )
        }

        do {
            try sessionManager.sendInput(toSessionId: target.session.id, data: payload)
            specialKeyStore.consumeSingleUseGrantIfNeeded(forSlot: slotNumber)
            let enterSent = pressEnterOverride ?? liveSlot.appendEnter
            let liveStatus = sessionManager.liveSession(bySessionId: target.session.id)?.status ?? target.session.status
            let activeGrantAfter = specialKeyStore.activeGrant(forSlot: slotNumber)
            let isoFormatter = ISO8601DateFormatter()

            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "send_special_key",
                targetDescription: target.label,
                commandPreview: liveSlot.maskedSummary(pressEnterOverride: pressEnterOverride),
                outcome: .succeeded,
                detail: L10n.tr("router.key.sent_detail", slotNumber, payload.count)
            ))

            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "sent": .bool(true),
                "slot": .int(Int64(slotNumber)),
                "label": .string(liveSlot.displayName),
                "enter_sent": .bool(enterSent),
                "bytes": .int(Int64(payload.count)),
                "mcp_grant": .string(grantLabelForResponse),
                "expires_at": activeGrantAfter?.expiresAt.map { .string(isoFormatter.string(from: $0)) } ?? .null,
                "terminal_id": .string(target.session.id.uuidString),
                "session_id": .string(target.session.id.uuidString),
                "profile_id": .string(target.profile.id.uuidString),
                "session_index": .int(Int64(target.session.sessionIndex)),
                "short_id": .string(target.session.shortId),
                "unique_name": .string(target.profile.uniqueName),
                "status": .string(liveStatus.statusString),
            ])))
        } catch {
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "send_special_key",
                targetDescription: target.label,
                commandPreview: liveSlot.maskedSummary(pressEnterOverride: pressEnterOverride),
                outcome: .failed,
                detail: error.localizedDescription
            ))
            return toolError(id: id, message: error.localizedDescription)
        }
    }

    // MARK: - Advance Pre-Approval Tools (Terminal vs Special Key)

    private func handleRequestTerminalApproval(id: JSONRPCId?, args: [String: JSONValue]) async -> JSONRPCResponse {
        let profile: TerminalProfile
        switch resolveProfile(from: args) {
        case .success(let p): profile = p
        case .failure(let err): return toolError(id: id, message: err.message)
        }

        let effectiveAccess = store.effectiveMCPAccess(for: profile)
        let groupName = store.group(byId: profile.groupId)?.name
        let isoFormatter = ISO8601DateFormatter()

        if effectiveAccess == .readOnly {
            let reason = L10n.tr("risk.read_only")
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "request_terminal_approval",
                targetDescription: profile.uniqueName,
                outcome: .blocked,
                detail: reason
            ))
            return toolError(id: id, message: "MCP_ACCESS_DENIED: \(reason)")
        }

        if effectiveAccess == .autoApprove || (store.securityPolicy.mode == .autoApprove && effectiveAccess != .alwaysAsk) {
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "request_terminal_approval",
                targetDescription: profile.uniqueName,
                outcome: .succeeded,
                detail: L10n.tr("router.pre_term.already_always")
            ))
            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "approved": .bool(true),
                "already_approved": .bool(true),
                "grant_type": .string("always"),
                "profile_id": .string(profile.id.uuidString),
                "unique_name": .string(profile.uniqueName),
                "group": groupName.map { .string($0) } ?? .null,
                "expires_at": .null,
                "remaining_seconds": .null,
            ])))
        }

        if effectiveAccess != .alwaysAsk,
           approvalManager.hasSingleUseGrant(for: profile.id)
        {
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "request_terminal_approval",
                targetDescription: profile.uniqueName,
                outcome: .succeeded,
                detail: L10n.tr("router.pre_term.already_once")
            ))
            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "approved": .bool(true),
                "already_approved": .bool(true),
                "grant_type": .string("once"),
                "profile_id": .string(profile.id.uuidString),
                "unique_name": .string(profile.uniqueName),
                "group": groupName.map { .string($0) } ?? .null,
                "expires_at": .null,
                "remaining_seconds": .null,
            ])))
        }

        if effectiveAccess != .alwaysAsk,
           let expiresAt = approvalManager.temporaryGrantExpiration(for: profile.id)
        {
            let remaining = max(0, Int(ceil(expiresAt.timeIntervalSinceNow)))
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "request_terminal_approval",
                targetDescription: profile.uniqueName,
                outcome: .succeeded,
                detail: L10n.tr("router.pre_term.already_temp", remaining)
            ))
            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "approved": .bool(true),
                "already_approved": .bool(true),
                "grant_type": .string("temporary"),
                "profile_id": .string(profile.id.uuidString),
                "unique_name": .string(profile.uniqueName),
                "group": groupName.map { .string($0) } ?? .null,
                "expires_at": .string(isoFormatter.string(from: expiresAt)),
                "remaining_seconds": .int(Int64(remaining)),
            ])))
        }

        let userReason = args["reason"]?.stringValue?.trimmingCharacters(in: .whitespacesAndNewlines)
        let requestedMinutes = args["duration_minutes"]?.intValue.map { min(max($0, 1), 480) }
        let preview = (userReason?.isEmpty == false)
            ? userReason!
            : L10n.tr("router.pre_term.default_preview")

        var reasons = [L10n.tr("router.pre_term.reason")]
        if profile.kind == .ssh {
            reasons.append(L10n.tr("router.pre_term.reason_ssh"))
        }
        if effectiveAccess == .alwaysAsk {
            reasons.append(L10n.tr("router.pre_term.reason_always_ask"))
        }

        let req = MCPApprovalRequest(
            toolName: "request_terminal_approval",
            targetTerminalId: profile.id,
            targetName: profile.uniqueName,
            targetGroup: groupName,
            targetKind: profile.kind,
            commandPreview: preview,
            reasons: reasons,
            timeoutSeconds: store.securityPolicy.approvalTimeoutSeconds,
            isPreApproval: true,
            requestedDurationMinutes: requestedMinutes
        )

        let decision = await approvalManager.requestApproval(req)
        switch decision {
        case .approvedAlways:
            if var latest = store.profile(byId: profile.id), latest.mcpAccess != .autoApprove {
                latest.mcpAccess = .autoApprove
                try? store.updateProfile(latest)
            }
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "request_terminal_approval",
                targetDescription: profile.uniqueName,
                commandPreview: preview,
                outcome: .approved,
                detail: L10n.tr("router.pre_term.approved_always")
            ))
            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "approved": .bool(true),
                "already_approved": .bool(false),
                "grant_type": .string("always"),
                "profile_id": .string(profile.id.uuidString),
                "unique_name": .string(profile.uniqueName),
                "group": groupName.map { .string($0) } ?? .null,
                "expires_at": .null,
                "remaining_seconds": .null,
            ])))

        case .approvedForSession(let mins):
            let expiresAt = approvalManager.temporaryGrantExpiration(for: profile.id)
            let remaining = expiresAt.map { max(0, Int(ceil($0.timeIntervalSinceNow))) }
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "request_terminal_approval",
                targetDescription: profile.uniqueName,
                commandPreview: preview,
                outcome: .approved,
                detail: L10n.tr("router.pre_term.approved_temp", mins)
            ))
            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "approved": .bool(true),
                "already_approved": .bool(false),
                "grant_type": .string("temporary"),
                "granted_minutes": .int(Int64(mins)),
                "profile_id": .string(profile.id.uuidString),
                "unique_name": .string(profile.uniqueName),
                "group": groupName.map { .string($0) } ?? .null,
                "expires_at": expiresAt.map { .string(isoFormatter.string(from: $0)) } ?? .null,
                "remaining_seconds": remaining.map { .int(Int64($0)) } ?? .null,
            ])))

        case .approvedOnce:
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "request_terminal_approval",
                targetDescription: profile.uniqueName,
                commandPreview: preview,
                outcome: .approved,
                detail: L10n.tr("router.pre_term.approved_once")
            ))
            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "approved": .bool(true),
                "already_approved": .bool(false),
                "grant_type": .string("once"),
                "profile_id": .string(profile.id.uuidString),
                "unique_name": .string(profile.uniqueName),
                "group": groupName.map { .string($0) } ?? .null,
                "expires_at": .null,
                "remaining_seconds": .null,
            ])))

        case .rejected(let reason):
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "request_terminal_approval",
                targetDescription: profile.uniqueName,
                commandPreview: preview,
                outcome: .rejected,
                detail: reason
            ))
            return toolError(id: id, message: "USER_REJECTED: \(reason)")

        case .timedOut:
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "request_terminal_approval",
                targetDescription: profile.uniqueName,
                commandPreview: preview,
                outcome: .rejected,
                detail: L10n.tr("router.pre_term.timeout_detail")
            ))
            return toolError(
                id: id,
                message: L10n.tr("router.pre_term.timeout_err", profile.uniqueName, store.securityPolicy.approvalTimeoutSeconds)
            )
        }
    }

    private func handleRequestSpecialKeyApproval(id: JSONRPCId?, args: [String: JSONValue]) async -> JSONRPCResponse {
        guard let slotNumber = args["slot"]?.intValue,
              SpecialKeyStore.validSlots.contains(slotNumber)
        else {
            return toolError(
                id: id,
                message: L10n.tr("router.key.invalid_slot")
            )
        }

        // Optional terminal context (if provided, verify it isn't readOnly)
        var targetProfile: TerminalProfile?
        if extractIdArg(from: args) != nil || args["unique_name"]?.stringValue?.isEmpty == false {
            switch resolveProfile(from: args) {
            case .success(let p):
                if store.effectiveMCPAccess(for: p) == .readOnly {
                    let reason = L10n.tr("risk.read_only")
                    approvalManager.recordActivity(MCPActivityEntry(
                        toolName: "request_special_key_approval",
                        targetDescription: p.uniqueName,
                        commandPreview: L10n.tr("special_keys.slot_title", slotNumber),
                        outcome: .blocked,
                        detail: reason
                    ))
                    return toolError(id: id, message: "MCP_ACCESS_DENIED: \(reason)")
                }
                targetProfile = p
            case .failure(let err):
                return toolError(id: id, message: err.message)
            }
        }

        guard let slotObj = specialKeyStore.slot(slotNumber), slotObj.isConfigured else {
            let msg = L10n.tr("router.key.not_configured", slotNumber)
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "request_special_key_approval",
                targetDescription: targetProfile?.uniqueName ?? L10n.tr("special_keys.slot_title", slotNumber),
                commandPreview: L10n.tr("special_keys.slot_title", slotNumber),
                outcome: .failed,
                detail: L10n.tr("router.pre_key.not_configured_detail")
            ))
            return toolError(id: id, message: msg)
        }

        let now = Date()
        specialKeyStore.pruneExpiredGrants(at: now)
        let isoFormatter = ISO8601DateFormatter()

        if let active = specialKeyStore.activeGrant(forSlot: slotNumber, at: now) {
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "request_special_key_approval",
                targetDescription: targetProfile?.uniqueName ?? L10n.tr("special_keys.slot_title", slotNumber),
                commandPreview: slotObj.maskedSummary(),
                outcome: .succeeded,
                detail: L10n.tr("router.pre_key.already_active", slotNumber, active.statusDescription(at: now))
            ))
            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "approved": .bool(true),
                "already_approved": .bool(true),
                "slot": .int(Int64(slotNumber)),
                "label": .string(slotObj.displayName),
                "mcp_grant": .string(active.mcpGrantKind),
                "expires_at": active.expiresAt.map { .string(isoFormatter.string(from: $0)) } ?? .null,
                "remaining_seconds": active.remainingSeconds(at: now).map { .int(Int64($0)) } ?? .null,
            ])))
        }

        let userReason = args["reason"]?.stringValue?.trimmingCharacters(in: .whitespacesAndNewlines)
        let requestedMinutes = args["duration_minutes"]?.intValue.map { min(max($0, 1), 480) }
        var maskedPreview = slotObj.maskedSummary()
        if let userReason, !userReason.isEmpty {
            maskedPreview += "\n" + L10n.tr("router.pre_key.reason_prefix", userReason)
        }

        var reasons = [L10n.tr("router.pre_key.reason", slotNumber, slotObj.displayName)]
        if targetProfile?.kind == .ssh {
            reasons.append(L10n.tr("router.pre_key.reason_ssh"))
        }

        let targetName = targetProfile?.uniqueName ?? L10n.tr("router.pre_key.no_target")
        let targetGroup = targetProfile.flatMap { store.group(byId: $0.groupId)?.name }

        let req = SpecialKeyApprovalRequest(
            slot: slotNumber,
            keyLabel: slotObj.displayName,
            maskedPreview: maskedPreview,
            targetTerminalId: targetProfile?.id,
            targetName: targetName,
            targetGroup: targetGroup,
            targetKind: targetProfile?.kind,
            reasons: reasons,
            timeoutSeconds: store.securityPolicy.approvalTimeoutSeconds,
            isPreApproval: true,
            requestedDurationMinutes: requestedMinutes
        )

        let decision = await specialKeyApprovalManager.requestApproval(req)
        switch decision {
        case .approvedOnce:
            specialKeyStore.grantMCPSingleUse(forSlot: slotNumber)
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "request_special_key_approval",
                targetDescription: targetName,
                commandPreview: slotObj.maskedSummary(),
                outcome: .approved,
                detail: L10n.tr("router.pre_key.approved_once", slotNumber)
            ))
            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "approved": .bool(true),
                "already_approved": .bool(false),
                "slot": .int(Int64(slotNumber)),
                "label": .string(slotObj.displayName),
                "mcp_grant": .string("once"),
                "expires_at": .null,
                "remaining_seconds": .null,
            ])))

        case .approvedForDuration(let mins):
            specialKeyStore.grantMCPAccess(forSlot: slotNumber, minutes: mins)
            let grant = specialKeyStore.activeGrant(forSlot: slotNumber)
            let durationText = formatDurationShort(mins)
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "request_special_key_approval",
                targetDescription: targetName,
                commandPreview: slotObj.maskedSummary(),
                outcome: .approved,
                detail: L10n.tr("router.pre_key.approved_duration", slotNumber, durationText)
            ))
            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "approved": .bool(true),
                "already_approved": .bool(false),
                "slot": .int(Int64(slotNumber)),
                "label": .string(slotObj.displayName),
                "mcp_grant": .string("temporary"),
                "granted_minutes": .int(Int64(mins)),
                "expires_at": grant?.expiresAt.map { .string(isoFormatter.string(from: $0)) } ?? .null,
                "remaining_seconds": grant?.remainingSeconds().map { .int(Int64($0)) } ?? .null,
            ])))

        case .approvedUntilAppExit:
            specialKeyStore.grantMCPAccessUntilExit(forSlot: slotNumber)
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "request_special_key_approval",
                targetDescription: targetName,
                commandPreview: slotObj.maskedSummary(),
                outcome: .approved,
                detail: L10n.tr("router.pre_key.approved_until_quit", slotNumber)
            ))
            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "approved": .bool(true),
                "already_approved": .bool(false),
                "slot": .int(Int64(slotNumber)),
                "label": .string(slotObj.displayName),
                "mcp_grant": .string("until_exit"),
                "expires_at": .null,
                "remaining_seconds": .null,
            ])))

        case .rejected(let reason):
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "request_special_key_approval",
                targetDescription: targetName,
                commandPreview: slotObj.maskedSummary(),
                outcome: .rejected,
                detail: reason
            ))
            return toolError(id: id, message: "USER_REJECTED: \(reason)")

        case .timedOut:
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "request_special_key_approval",
                targetDescription: targetName,
                commandPreview: slotObj.maskedSummary(),
                outcome: .rejected,
                detail: L10n.tr("router.pre_key.timeout_detail")
            ))
            return toolError(
                id: id,
                message: L10n.tr("router.pre_key.timeout_err", slotNumber, store.securityPolicy.approvalTimeoutSeconds)
            )
        }
    }

    // MARK: - Group & Terminal Inventory Snapshots / Export / Import

    private func handleListTerminalSnapshots(id: JSONRPCId?) -> JSONRPCResponse {
        let isoFormatter = ISO8601DateFormatter()
        let snapshots = store.listSnapshots()
        let items: [JSONValue] = snapshots.map { snap in
            .object([
                "name": .string(snap.name),
                "file_path": .string(snap.fileURL.path),
                "updated_at": .string(isoFormatter.string(from: snap.updatedAt)),
                "group_count": .int(Int64(snap.groupCount)),
                "terminal_count": .int(Int64(snap.terminalCount)),
            ])
        }
        approvalManager.recordActivity(MCPActivityEntry(
            toolName: "list_terminal_snapshots",
            targetDescription: "snapshots",
            outcome: .succeeded,
            detail: L10n.tr("router.snapshots.listed", snapshots.count)
        ))
        return toolSuccess(id: id, jsonString: encodeJSON(.object([
            "snapshots_dir": .string(store.snapshotsDirectoryURL.path),
            "snapshots": .array(items),
        ])))
    }

    private func handleExportTerminals(id: JSONRPCId?, args: [String: JSONValue]) async -> JSONRPCResponse {
        let snapshotName = args["snapshot_name"]?.stringValue?.trimmingCharacters(in: .whitespacesAndNewlines)
        let rawFilePath = args["file_path"]?.stringValue?.trimmingCharacters(in: .whitespacesAndNewlines)
        let groupArray = (args["groups"]?.arrayValue ?? []).compactMap { $0.stringValue?.trimmingCharacters(in: .whitespacesAndNewlines) }.filter { !$0.isEmpty }
        let groupFilter: Set<String>? = groupArray.isEmpty ? nil : Set(groupArray)

        let hasSnapshot = (snapshotName?.isEmpty == false)
        let hasFilePath = (rawFilePath?.isEmpty == false)
        let includeJSON = args["include_json"]?.boolValue ?? (!hasSnapshot && !hasFilePath)

        var resolvedFileURL: URL?
        if let rawFilePath, !rawFilePath.isEmpty {
            if rawFilePath.rangeOfCharacter(from: .controlCharacters) != nil {
                return toolError(id: id, message: "INVALID_PATH: 'file_path' must not contain control characters.")
            }
            let expanded = SSHCommandBuilder.expandTilde(rawFilePath)
            let url = URL(fileURLWithPath: expanded).standardizedFileURL
            if store.isProtectedInternalURL(url) {
                return toolError(id: id, message: WorkspaceImportError.protectedFilePath(url.path).localizedDescription)
            }
            // Writing outside the internal snapshots dir via arbitrary file_path requires approval in strict/smart modes
            if store.securityPolicy.mode != .autoApprove {
                let gate = await checkSecurityGate(
                    toolName: "export_terminals",
                    command: "export terminals -> \(url.path)",
                    profile: nil,
                    extraRiskReasons: [L10n.tr("risk.file_export", url.path)],
                    targetName: url.lastPathComponent,
                    targetGroup: nil,
                    targetKind: .local,
                    isBroadcast: false
                )
                if let denial = gate {
                    return toolError(id: id, message: denial)
                }
            }
            resolvedFileURL = url
        }

        do {
            let bundle = store.exportInventory(groupFilter: groupFilter)
            var savedSnapshotPath: String?
            var savedFilePath: String?

            if let snapshotName, !snapshotName.isEmpty {
                let summary = try store.saveSnapshot(named: snapshotName, groupFilter: groupFilter)
                savedSnapshotPath = summary.fileURL.path
            }
            if let resolvedFileURL {
                _ = try store.exportInventoryToFile(url: resolvedFileURL, groupFilter: groupFilter)
                savedFilePath = resolvedFileURL.path
            }

            let targetDesc = savedSnapshotPath ?? savedFilePath ?? "inline JSON"
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "export_terminals",
                targetDescription: targetDesc,
                outcome: .succeeded,
                detail: L10n.tr("router.export.detail", bundle.groups.count, bundle.totalTerminalCount)
            ))

            var response: [String: JSONValue] = [
                "exported": .bool(true),
                "group_count": .int(Int64(bundle.groups.count)),
                "terminal_count": .int(Int64(bundle.totalTerminalCount)),
                "snapshot_path": savedSnapshotPath.map { .string($0) } ?? .null,
                "file_path": savedFilePath.map { .string($0) } ?? .null,
            ]
            if includeJSON,
               let data = try? bundle.encodedJSONData(),
               let inventoryVal = try? JSONDecoder().decode(JSONValue.self, from: data)
            {
                response["inventory"] = inventoryVal
            }
            return toolSuccess(id: id, jsonString: encodeJSON(.object(response)))
        } catch {
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "export_terminals",
                targetDescription: snapshotName ?? rawFilePath ?? "export",
                outcome: .failed,
                detail: error.localizedDescription
            ))
            return toolError(id: id, message: error.localizedDescription)
        }
    }

    private func handleImportTerminals(id: JSONRPCId?, args: [String: JSONValue]) async -> JSONRPCResponse {
        let snapshotName = args["snapshot_name"]?.stringValue?.trimmingCharacters(in: .whitespacesAndNewlines)
        let rawFilePath = args["file_path"]?.stringValue?.trimmingCharacters(in: .whitespacesAndNewlines)
        let inlineJSON = args["json"]?.stringValue?.trimmingCharacters(in: .whitespacesAndNewlines)
        let modeRaw = args["mode"]?.stringValue ?? WorkspaceImportMode.mergeUpdate.rawValue
        guard let mode = WorkspaceImportMode(rawValue: modeRaw) else {
            return toolError(id: id, message: "Invalid 'mode': expected 'merge_update', 'merge_skip', or 'replace'.")
        }

        let sourceLabel: String
        let bundle: WorkspaceInventoryBundle
        do {
            if let snapshotName, !snapshotName.isEmpty {
                let loaded = try store.loadSnapshotBundle(named: snapshotName)
                bundle = loaded.bundle
                sourceLabel = "snapshot:\(snapshotName)"
            } else if let rawFilePath, !rawFilePath.isEmpty {
                if rawFilePath.rangeOfCharacter(from: .controlCharacters) != nil {
                    return toolError(id: id, message: "INVALID_PATH: 'file_path' must not contain control characters.")
                }
                let expanded = SSHCommandBuilder.expandTilde(rawFilePath)
                let url = URL(fileURLWithPath: expanded).standardizedFileURL
                guard FileManager.default.fileExists(atPath: url.path) else {
                    return toolError(id: id, message: L10n.tr("err.backup.file_not_found", url.path))
                }
                let data = try Data(contentsOf: url)
                bundle = try WorkspaceInventoryBundle.decodeFlexible(from: data)
                sourceLabel = url.lastPathComponent
            } else if let inlineJSON, !inlineJSON.isEmpty {
                bundle = try WorkspaceInventoryBundle.decodeFlexible(from: Data(inlineJSON.utf8))
                sourceLabel = "inline JSON"
            } else {
                return toolError(id: id, message: "import_terminals requires one of 'snapshot_name', 'file_path', or 'json'.")
            }

            // Validate bundle upfront before prompting user approval
            _ = try WorkspaceStore.validateInventoryBundle(bundle)
        } catch {
            return toolError(id: id, message: error.localizedDescription)
        }

        // Security assessment: build transparent preview and risk reasons for user confirmation
        let normalizedGroups: [ExportedGroupEntry]
        do {
            normalizedGroups = try WorkspaceStore.validateInventoryBundle(bundle)
        } catch {
            return toolError(id: id, message: error.localizedDescription)
        }

        let allTerms = normalizedGroups.flatMap(\.terminals)
        let hasSSH = allTerms.contains { $0.kind == .ssh }
        let hasAutoApprove = normalizedGroups.contains { $0.defaultMCPAccess == .autoApprove }
            || allTerms.contains { $0.mcpAccess == .autoApprove }
        let hasStartupOrCustomShell = allTerms.contains {
            ($0.startupCommand?.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty == false)
                || ($0.kind == .local && !SSHCommandBuilder.isStandardTrustedShell($0.localShell))
        }

        var extraReasons: [String] = [
            L10n.tr("risk.import_summary", normalizedGroups.count, allTerms.count, mode.rawValue),
        ]
        if mode == .replace {
            extraReasons.append(L10n.tr("risk.import_replace"))
        }
        if hasAutoApprove {
            extraReasons.append(L10n.tr("risk.privilege_change"))
        }
        if hasStartupOrCustomShell {
            extraReasons.append(L10n.tr("risk.import_startup_or_shell"))
        }

        let groupNamesPreview = normalizedGroups.map { "\($0.name) (\($0.terminals.count))" }.joined(separator: ", ")
        let preview = "import_terminals [\(mode.rawValue)] from \(sourceLabel): \(groupNamesPreview)"

        if store.securityPolicy.mode != .autoApprove || mode == .replace || hasAutoApprove {
            let effectiveOverride: MCPAccessLevel = (mode == .replace || hasAutoApprove) ? .alwaysAsk : .inheritPolicy
            let gate = await checkSecurityGate(
                toolName: "import_terminals",
                command: preview,
                profile: nil,
                effectiveAccessOverride: effectiveOverride,
                extraRiskReasons: extraReasons,
                targetName: sourceLabel,
                targetGroup: nil,
                targetKind: hasSSH ? .ssh : .local,
                isBroadcast: false
            )
            if let denial = gate {
                return toolError(id: id, message: denial)
            }
        }

        do {
            let result = try store.importInventory(
                bundle,
                mode: mode,
                enforceReadOnlyProtection: true
            )
            for removedId in result.removedProfileIds {
                sessionManager.closeSessions(for: removedId)
            }

            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "import_terminals",
                targetDescription: sourceLabel,
                commandPreview: preview,
                outcome: .succeeded,
                detail: L10n.tr(
                    "router.import.detail",
                    result.groupsCreated + result.groupsUpdated,
                    result.terminalsCreated,
                    result.terminalsUpdated
                )
            ))

            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "imported": .bool(true),
                "source": .string(sourceLabel),
                "mode": .string(result.mode.rawValue),
                "groups_created": .int(Int64(result.groupsCreated)),
                "groups_updated": .int(Int64(result.groupsUpdated)),
                "groups_removed": .int(Int64(result.groupsRemoved)),
                "terminals_created": .int(Int64(result.terminalsCreated)),
                "terminals_updated": .int(Int64(result.terminalsUpdated)),
                "terminals_skipped": .int(Int64(result.terminalsSkipped)),
                "terminals_removed": .int(Int64(result.terminalsRemoved)),
            ])))
        } catch {
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "import_terminals",
                targetDescription: sourceLabel,
                outcome: .failed,
                detail: error.localizedDescription
            ))
            return toolError(id: id, message: error.localizedDescription)
        }
    }

    private func handleResetTerminals(id: JSONRPCId?, args: [String: JSONValue]) async -> JSONRPCResponse {
        let saveBackup = args["save_backup"]?.boolValue ?? true

        // Check Read-Only protection upfront before prompting user
        for prof in store.profiles where store.effectiveMCPAccess(for: prof) == .readOnly {
            let reason = L10n.tr("risk.read_only")
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "reset_terminals",
                targetDescription: prof.uniqueName,
                outcome: .blocked,
                detail: reason
            ))
            return toolError(id: id, message: "MCP_ACCESS_DENIED: \(reason)")
        }
        for grp in store.groups where grp.defaultMCPAccess == .readOnly {
            let reason = L10n.tr("risk.read_only")
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "reset_terminals",
                targetDescription: grp.name,
                outcome: .blocked,
                detail: reason
            ))
            return toolError(id: id, message: "MCP_ACCESS_DENIED: \(reason)")
        }

        let currentGroupCount = store.groups.count
        let currentProfileCount = store.profiles.count
        let hasSSH = store.profiles.contains { $0.kind == .ssh }
        let preview = "reset_terminals -> Local (local-main), SSH [save_backup=\(saveBackup)]"

        // Always require explicit user confirmation on destructive inventory reset
        let gate = await checkSecurityGate(
            toolName: "reset_terminals",
            command: preview,
            profile: nil,
            effectiveAccessOverride: .alwaysAsk,
            extraRiskReasons: [
                L10n.tr("risk.reset_terminals", currentGroupCount, currentProfileCount),
            ],
            targetName: "All Groups & Terminals",
            targetGroup: nil,
            targetKind: hasSSH ? .ssh : .local,
            isBroadcast: false
        )
        if let denial = gate {
            return toolError(id: id, message: denial)
        }

        do {
            let (result, backupName) = try store.resetInventoryToDefaults(
                saveBackupSnapshot: saveBackup,
                enforceReadOnlyProtection: true
            )
            for removedId in result.removedProfileIds {
                sessionManager.closeSessions(for: removedId)
            }
            approvalManager.revokeTemporaryGrants()

            let detail = backupName.map { L10n.tr("router.reset.detail_with_backup", $0) }
                ?? L10n.tr("router.reset.detail")
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "reset_terminals",
                targetDescription: "Local (local-main), SSH",
                commandPreview: preview,
                outcome: .succeeded,
                detail: detail
            ))

            return toolSuccess(id: id, jsonString: encodeJSON(.object([
                "reset": .bool(true),
                "backup_snapshot": backupName.map { .string($0) } ?? .null,
                "groups": .array([.string("Local"), .string("SSH")]),
                "default_terminal": .string("local-main"),
                "terminals_removed": .int(Int64(result.terminalsRemoved)),
                "groups_removed": .int(Int64(result.groupsRemoved)),
            ])))
        } catch {
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: "reset_terminals",
                targetDescription: "workspace",
                outcome: .failed,
                detail: error.localizedDescription
            ))
            return toolError(id: id, message: error.localizedDescription)
        }
    }

    // MARK: - Security Gate

    private func checkSecurityGate(
        toolName: String,
        command: String?,
        profile: TerminalProfile?,
        effectiveAccessOverride: MCPAccessLevel? = nil,
        extraRiskReasons: [String] = [],
        targetName: String,
        targetGroup: String?,
        targetKind: TerminalKind?,
        isBroadcast: Bool
    ) async -> String? {
        let access = effectiveAccessOverride ?? profile.map { store.effectiveMCPAccess(for: $0) } ?? .inheritPolicy
        let tempGrant = approvalManager.hasActiveTemporaryGrant(for: profile?.id)
        let evaluation = CommandRiskClassifier.evaluate(
            toolName: toolName,
            command: command,
            targetKind: targetKind,
            isBroadcast: isBroadcast,
            effectiveAccess: access,
            policy: store.securityPolicy,
            hasTemporaryApproval: tempGrant,
            extraRiskReasons: extraRiskReasons
        )

        switch evaluation {
        case .safe:
            if approvalManager.temporaryGrantExpiration(for: profile?.id) == nil {
                approvalManager.consumeSingleUseGrantIfNeeded(for: profile?.id)
            }
            return nil

        case .blocked(let reason):
            approvalManager.recordActivity(MCPActivityEntry(
                toolName: toolName,
                targetDescription: targetName,
                commandPreview: command,
                outcome: .blocked,
                detail: reason
            ))
            return "MCP_ACCESS_DENIED: \(reason)"

        case .requiresConfirmation(let reasons):
            let req = MCPApprovalRequest(
                toolName: toolName,
                targetTerminalId: profile?.id,
                targetName: targetName,
                targetGroup: targetGroup,
                targetKind: targetKind,
                commandPreview: command ?? "(empty)",
                reasons: reasons,
                timeoutSeconds: store.securityPolicy.approvalTimeoutSeconds
            )
            let decision = await approvalManager.requestApproval(req)
            switch decision {
            case .approvedOnce:
                approvalManager.recordActivity(MCPActivityEntry(
                    toolName: toolName,
                    targetDescription: targetName,
                    commandPreview: command,
                    outcome: .approved,
                    detail: L10n.tr("router.gate.approved_once")
                ))
                return nil
            case .approvedForSession(let mins):
                approvalManager.recordActivity(MCPActivityEntry(
                    toolName: toolName,
                    targetDescription: targetName,
                    commandPreview: command,
                    outcome: .approved,
                    detail: L10n.tr("router.gate.approved_temp", mins)
                ))
                return nil
            case .approvedAlways:
                approvalManager.recordActivity(MCPActivityEntry(
                    toolName: toolName,
                    targetDescription: targetName,
                    commandPreview: command,
                    outcome: .approved,
                    detail: L10n.tr("router.gate.approved_always")
                ))
                return nil
            case .rejected(let reason):
                approvalManager.recordActivity(MCPActivityEntry(
                    toolName: toolName,
                    targetDescription: targetName,
                    commandPreview: command,
                    outcome: .rejected,
                    detail: reason
                ))
                return "USER_REJECTED: \(reason)"
            case .timedOut:
                approvalManager.recordActivity(MCPActivityEntry(
                    toolName: toolName,
                    targetDescription: targetName,
                    commandPreview: command,
                    outcome: .rejected,
                    detail: L10n.tr("router.gate.timeout_detail")
                ))
                return L10n.tr("router.gate.timeout_err", store.securityPolicy.approvalTimeoutSeconds)
            }
        }
    }

    // MARK: - Formatting Helpers

    private func toolSuccess(id: JSONRPCId?, jsonString: String) -> JSONRPCResponse {
        JSONRPCResponse(id: id, result: .object([
            "content": .array([
                .object([
                    "type": .string("text"),
                    "text": .string(jsonString),
                ]),
            ]),
            "isError": .bool(false),
        ]))
    }

    private func toolError(id: JSONRPCId?, message: String) -> JSONRPCResponse {
        JSONRPCResponse(id: id, result: .object([
            "content": .array([
                .object([
                    "type": .string("text"),
                    "text": .string(message),
                ]),
            ]),
            "isError": .bool(true),
        ]))
    }

    private func encodeJSON(_ value: JSONValue) -> String {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        guard let data = try? encoder.encode(value),
              let string = String(data: data, encoding: .utf8)
        else {
            return "{}"
        }
        return string
    }
}
