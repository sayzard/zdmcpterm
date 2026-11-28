import Foundation
import Testing
@testable import ZDMCPTermCore

struct SecurityPolicyTests {
    @Test func smartModeAllowsSafeLocalAndPromptsSSHAndDangerous() {
        let policy = MCPSecurityPolicy(mode: .smart)

        let safeLocal = CommandRiskClassifier.evaluate(
            toolName: "run_command",
            command: "git status && ls -la",
            targetKind: .local,
            isBroadcast: false,
            effectiveAccess: .inheritPolicy,
            policy: policy
        )
        #expect(safeLocal == .safe)

        let dangerousLocal = CommandRiskClassifier.evaluate(
            toolName: "run_command",
            command: "sudo rm -rf /tmp/foo",
            targetKind: .local,
            isBroadcast: false,
            effectiveAccess: .inheritPolicy,
            policy: policy
        )
        if case .requiresConfirmation(let reasons) = dangerousLocal {
            #expect(reasons.count >= 2)
        } else {
            Issue.record("Expected dangerous local command to require confirmation")
        }

        let sshSafe = CommandRiskClassifier.evaluate(
            toolName: "run_command",
            command: "uptime",
            targetKind: .ssh,
            isBroadcast: false,
            effectiveAccess: .inheritPolicy,
            policy: policy
        )
        if case .requiresConfirmation(let reasons) = sshSafe {
            #expect(reasons.contains(where: { $0.contains("SSH") }))
        } else {
            Issue.record("Expected SSH command to require confirmation in Smart mode")
        }

        let broadcast = CommandRiskClassifier.evaluate(
            toolName: "broadcast_to_group",
            command: "date",
            targetKind: .local,
            isBroadcast: true,
            effectiveAccess: .inheritPolicy,
            policy: policy
        )
        if case .requiresConfirmation = broadcast {} else {
            Issue.record("Expected broadcast to require confirmation in Smart mode")
        }
    }

    @Test func readOnlyBlocksAndAlwaysAskOverridesAutoApprove() {
        let autoPolicy = MCPSecurityPolicy(mode: .autoApprove, blockedPatterns: [#"shutdown"#])

        let readOnlyResult = CommandRiskClassifier.evaluate(
            toolName: "run_command",
            command: "ls",
            targetKind: .local,
            isBroadcast: false,
            effectiveAccess: .readOnly,
            policy: autoPolicy
        )
        if case .blocked = readOnlyResult {} else {
            Issue.record("Expected readOnly terminal to be blocked")
        }

        let blockedPattern = CommandRiskClassifier.evaluate(
            toolName: "run_command",
            command: "shutdown -h now",
            targetKind: .local,
            isBroadcast: false,
            effectiveAccess: .inheritPolicy,
            policy: autoPolicy
        )
        if case .blocked = blockedPattern {} else {
            Issue.record("Expected blocked pattern to deny command even in autoApprove")
        }

        let alwaysAsk = CommandRiskClassifier.evaluate(
            toolName: "run_command",
            command: "ls",
            targetKind: .local,
            isBroadcast: false,
            effectiveAccess: .alwaysAsk,
            policy: autoPolicy
        )
        if case .requiresConfirmation = alwaysAsk {} else {
            Issue.record("Expected alwaysAsk to override autoApprove")
        }

        let smartWithBlock = MCPSecurityPolicy(mode: .smart, blockedPatterns: [#"shutdown"#])
        let trustedSSH = CommandRiskClassifier.evaluate(
            toolName: "run_command",
            command: "sudo -u postgres psql -c 'SELECT 1;'",
            targetKind: .ssh,
            isBroadcast: false,
            effectiveAccess: .autoApprove,
            policy: smartWithBlock
        )
        #expect(trustedSSH == .safe)

        let trustedBlocked = CommandRiskClassifier.evaluate(
            toolName: "run_command",
            command: "shutdown -h now",
            targetKind: .ssh,
            isBroadcast: false,
            effectiveAccess: .autoApprove,
            policy: smartWithBlock
        )
        if case .blocked = trustedBlocked {} else {
            Issue.record("Expected blocked pattern to remain blocked even with per-terminal autoApprove")
        }

        let tempApprovedSSH = CommandRiskClassifier.evaluate(
            toolName: "run_command",
            command: "sudo systemctl status postgresql",
            targetKind: .ssh,
            isBroadcast: false,
            effectiveAccess: .inheritPolicy,
            policy: smartWithBlock,
            hasTemporaryApproval: true
        )
        #expect(tempApprovedSSH == .safe)
    }

    @MainActor
    @Test func approvalManagerSuspendsUntilApprovedOrRejected() async {
        let manager = MCPApprovalManager()
        let terminalId = UUID()
        let req1 = MCPApprovalRequest(
            toolName: "run_command",
            targetTerminalId: terminalId,
            targetName: "prod-1",
            targetKind: .ssh,
            commandPreview: "uptime",
            reasons: ["원격 SSH 세션"],
            timeoutSeconds: 10
        )

        let decisionTask = Task { @MainActor in
            await manager.requestApproval(req1)
        }
        try? await Task.sleep(nanoseconds: 50_000_000)
        #expect(manager.pendingRequests.count == 1)

        manager.approveTemporarily(requestId: req1.id, minutes: 10)
        let decision = await decisionTask.value
        #expect(decision == .approvedForSession(minutes: 10))
        #expect(manager.pendingRequests.isEmpty)
        #expect(manager.hasActiveTemporaryGrant(for: terminalId))

        let req2 = MCPApprovalRequest(
            toolName: "run_command",
            targetTerminalId: terminalId,
            targetName: "prod-1",
            targetKind: .ssh,
            commandPreview: "rm -rf /",
            reasons: ["위험 명령"],
            timeoutSeconds: 10
        )
        let rejectTask = Task { @MainActor in
            await manager.requestApproval(req2)
        }
        try? await Task.sleep(nanoseconds: 50_000_000)
        manager.reject(requestId: req2.id, reason: "Denied by test")
        let rejectDecision = await rejectTask.value
        #expect(rejectDecision == .rejected(reason: "Denied by test"))
    }

    @MainActor
    @Test func approvalManagerFiresOnApprovalResolvedOnTimeout() async {
        let manager = MCPApprovalManager()
        let terminalId = UUID()
        var resolvedEvents: [(UUID, MCPApprovalDecision)] = []
        manager.onApprovalResolved = { req, decision in
            resolvedEvents.append((req.id, decision))
        }

        let req = MCPApprovalRequest(
            toolName: "run_command",
            targetTerminalId: terminalId,
            targetName: "timeout-box",
            targetKind: .ssh,
            commandPreview: "sudo reboot",
            reasons: ["원격 SSH 세션"],
            timeoutSeconds: 1
        )

        let decision = await manager.requestApproval(req)
        #expect(decision == .timedOut)
        #expect(manager.pendingRequests.isEmpty)
        #expect(resolvedEvents.count == 1)
        #expect(resolvedEvents[0].0 == req.id)
        #expect(resolvedEvents[0].1 == .timedOut)
    }
}
