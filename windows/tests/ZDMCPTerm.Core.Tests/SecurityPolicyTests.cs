using System.Collections.Concurrent;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Security;

namespace ZDMCPTerm.Core.Tests;

/// <summary>Port of <c>Tests/ZDMCPTermCoreTests/SecurityPolicyTests.swift</c>, plus checks of the approval queue.</summary>
public sealed class SecurityPolicyTests
{
    private static CommandRiskEvaluation Evaluate(string toolName, string command, TerminalKind kind, bool isBroadcast,
        MCPAccessLevel access, MCPSecurityPolicy policy, bool hasTemporaryApproval = false) =>
        CommandRiskClassifier.Evaluate(toolName, command, kind, isBroadcast, access, policy, hasTemporaryApproval);

    private static MCPApprovalRequest Request(Guid? terminalId = null, int timeoutSeconds = 10) => new()
    {
        ToolName = "run_command",
        TargetTerminalId = terminalId ?? Guid.NewGuid(),
        TargetName = "prod-1",
        TargetKind = TerminalKind.Ssh,
        CommandPreview = "uptime",
        Reasons = ["원격 SSH 세션"],
        TimeoutSeconds = timeoutSeconds,
    };

    [Fact]
    public void SmartModeAllowsSafeLocalAndPromptsSSHAndDangerous()
    {
        var policy = new MCPSecurityPolicy { Mode = MCPSecurityMode.Smart };

        Assert.Equal(new CommandRiskEvaluation.Safe(),
            Evaluate("run_command", "git status && ls -la", TerminalKind.Local, false, MCPAccessLevel.InheritPolicy, policy));

        var dangerousLocal = Evaluate("run_command", "sudo rm -rf /tmp/foo", TerminalKind.Local, false, MCPAccessLevel.InheritPolicy, policy);
        Assert.True(Assert.IsType<CommandRiskEvaluation.RequiresConfirmation>(dangerousLocal).Reasons.Count >= 2);

        var sshSafe = Evaluate("run_command", "uptime", TerminalKind.Ssh, false, MCPAccessLevel.InheritPolicy, policy);
        Assert.Contains(Assert.IsType<CommandRiskEvaluation.RequiresConfirmation>(sshSafe).Reasons, reason => reason.Contains("SSH"));

        var broadcast = Evaluate("broadcast_to_group", "date", TerminalKind.Local, true, MCPAccessLevel.InheritPolicy, policy);
        Assert.IsType<CommandRiskEvaluation.RequiresConfirmation>(broadcast);
    }

    [Fact]
    public void ReadOnlyBlocksAndAlwaysAskOverridesAutoApprove()
    {
        var autoPolicy = new MCPSecurityPolicy { Mode = MCPSecurityMode.AutoApprove, BlockedPatterns = ["shutdown"] };

        Assert.IsType<CommandRiskEvaluation.Blocked>(
            Evaluate("run_command", "ls", TerminalKind.Local, false, MCPAccessLevel.ReadOnly, autoPolicy));
        Assert.IsType<CommandRiskEvaluation.Blocked>(
            Evaluate("run_command", "shutdown -h now", TerminalKind.Local, false, MCPAccessLevel.InheritPolicy, autoPolicy));
        Assert.IsType<CommandRiskEvaluation.RequiresConfirmation>(
            Evaluate("run_command", "ls", TerminalKind.Local, false, MCPAccessLevel.AlwaysAsk, autoPolicy));

        var smartWithBlock = new MCPSecurityPolicy { Mode = MCPSecurityMode.Smart, BlockedPatterns = ["shutdown"] };
        Assert.Equal(new CommandRiskEvaluation.Safe(),
            Evaluate("run_command", "sudo -u postgres psql -c 'SELECT 1;'", TerminalKind.Ssh, false, MCPAccessLevel.AutoApprove, smartWithBlock));
        Assert.IsType<CommandRiskEvaluation.Blocked>(
            Evaluate("run_command", "shutdown -h now", TerminalKind.Ssh, false, MCPAccessLevel.AutoApprove, smartWithBlock));
        Assert.Equal(new CommandRiskEvaluation.Safe(),
            Evaluate("run_command", "sudo systemctl status postgresql", TerminalKind.Ssh, false, MCPAccessLevel.InheritPolicy, smartWithBlock,
                hasTemporaryApproval: true));
    }

    [Fact]
    public async Task ApprovalManagerSuspendsUntilApprovedOrRejected()
    {
        var manager = new MCPApprovalManager();
        var terminalId = Guid.NewGuid();

        var request1 = Request(terminalId);
        var decision1 = manager.RequestApprovalAsync(request1);
        Assert.Single(manager.PendingRequests);
        Assert.False(decision1.IsCompleted);

        Assert.True(manager.ApproveTemporarily(request1.Id, minutes: 10));
        Assert.Equal(new MCPApprovalDecision.ApprovedForSession(10), await decision1);
        Assert.Empty(manager.PendingRequests);
        Assert.True(manager.HasActiveTemporaryGrant(terminalId));

        var request2 = Request(terminalId) with { CommandPreview = "rm -rf /", Reasons = ["위험 명령"] };
        var decision2 = manager.RequestApprovalAsync(request2);
        Assert.True(manager.Reject(request2.Id, "Denied by test"));
        Assert.Equal(new MCPApprovalDecision.Rejected("Denied by test"), await decision2);
    }

    [Fact]
    public async Task ApprovalManagerFiresOnApprovalResolvedOnTimeout()
    {
        var manager = new MCPApprovalManager();
        var resolved = new ConcurrentQueue<(Guid, MCPApprovalDecision)>();
        manager.ApprovalResolved += (request, decision) => resolved.Enqueue((request.Id, decision));

        var request = Request(timeoutSeconds: 1) with { TargetName = "timeout-box", CommandPreview = "sudo reboot" };
        var decision = await manager.RequestApprovalAsync(request).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(new MCPApprovalDecision.TimedOut(), decision);
        Assert.Empty(manager.PendingRequests);
        Assert.Equal([(request.Id, (MCPApprovalDecision)new MCPApprovalDecision.TimedOut())], resolved.ToArray());
    }

    [Fact]
    public void SecurityPolicyDecodesLegacyJSONWithNotifyOnApprovalDefaultTrue()
    {
        var legacyJson = """
            {
              "approvalTimeoutSeconds": 60,
              "autoStartServer": true,
              "blockedPatterns": [],
              "customConfirmPatterns": [],
              "mode": "smart",
              "requireAuthToken": true,
              "serverPort": 24580,
              "temporaryApprovalMinutes": 10
            }
            """u8.ToArray();

        var decoded = SwiftJson.Deserialize<MCPSecurityPolicy>(legacyJson);
        Assert.True(decoded.NotifyOnApproval);
        Assert.Equal(10, decoded.TemporaryApprovalMinutes);

        var updated = decoded with { NotifyOnApproval = false, TemporaryApprovalMinutes = 120 };
        var roundTripped = SwiftJson.Deserialize<MCPSecurityPolicy>(SwiftJson.Serialize(updated));
        Assert.False(roundTripped.NotifyOnApproval);
        Assert.Equal(120, roundTripped.TemporaryApprovalMinutes);
    }

    [Fact]
    public async Task PreApprovalSupportsSingleUseAndSelectableDurations()
    {
        var manager = new MCPApprovalManager();
        var terminalId = Guid.NewGuid();
        var preRequest = Request(terminalId) with
        {
            ToolName = "request_terminal_approval",
            TargetName = "ssh-prod",
            CommandPreview = "Pre-approve once",
            Reasons = ["Advance approval"],
            IsPreApproval = true,
            RequestedDurationMinutes = 240,
        };

        var decision1 = manager.RequestApprovalAsync(preRequest);
        Assert.True(manager.ApproveOnce(preRequest.Id));
        Assert.Equal(new MCPApprovalDecision.ApprovedOnce(), await decision1);
        Assert.True(manager.HasSingleUseGrant(terminalId));
        Assert.True(manager.HasActiveTemporaryGrant(terminalId));

        // Consuming the single-use grant clears it at once.
        Assert.True(manager.ConsumeSingleUseGrantIfNeeded(terminalId));
        Assert.False(manager.HasSingleUseGrant(terminalId));
        Assert.False(manager.HasActiveTemporaryGrant(terminalId));

        // The user picks 30 minutes instead of the suggested 240.
        var preRequest2 = preRequest with { Id = Guid.NewGuid(), CommandPreview = "Pre-approve 30m" };
        var decision2 = manager.RequestApprovalAsync(preRequest2);
        Assert.True(manager.ApproveTemporarily(preRequest2.Id, minutes: 30));
        Assert.Equal(new MCPApprovalDecision.ApprovedForSession(30), await decision2);
        Assert.True(manager.HasActiveTemporaryGrant(terminalId));
        var expiration = manager.TemporaryGrantExpiration(terminalId);
        Assert.NotNull(expiration);
        var remaining = expiration.Value - DateTimeOffset.UtcNow;
        Assert.True(remaining > TimeSpan.FromMinutes(29) && remaining <= TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(5));
    }

    // Windows port: the queue under concurrency, and grants on a controlled clock.

    [Fact]
    public async Task ResolvesEachRequestExactlyOnceWhenAnApprovalRacesTheTimeout()
    {
        for (var round = 0; round < 200; round++)
        {
            var clock = new ManualTimeProvider();
            var manager = new MCPApprovalManager(clock);
            var resolved = new ConcurrentQueue<MCPApprovalDecision>();
            manager.ApprovalResolved += (_, decision) => resolved.Enqueue(decision);
            var request = Request(timeoutSeconds: 1);
            var waiting = manager.RequestApprovalAsync(request);

            using var start = new Barrier(2);
            var approve = Task.Run(() =>
            {
                start.SignalAndWait();
                return manager.ApproveOnce(request.Id);
            }, TestContext.Current.CancellationToken);
            var timeout = Task.Run(() =>
            {
                start.SignalAndWait();
                clock.Advance(TimeSpan.FromSeconds(1));
            }, TestContext.Current.CancellationToken);
            await Task.WhenAll(approve, timeout);

            var decision = await waiting;
            Assert.Equal(decision, Assert.Single(resolved));
            Assert.Equal(decision is MCPApprovalDecision.ApprovedOnce, await approve);
            Assert.Empty(manager.PendingRequests);
        }
    }

    [Fact]
    public async Task AHandlerCanAnswerARequestWhileItIsBeingRaised()
    {
        var manager = new MCPApprovalManager();
        manager.ApprovalRequested += request => manager.ApproveOnce(request.Id);

        var decision = await manager.RequestApprovalAsync(Request(timeoutSeconds: 30)).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(new MCPApprovalDecision.ApprovedOnce(), decision);
        Assert.Empty(manager.PendingRequests);
    }

    [Fact]
    public async Task AnswersAfterTheTimeoutChangeNothing()
    {
        var clock = new ManualTimeProvider();
        var manager = new MCPApprovalManager(clock);
        var resolvedCount = 0;
        manager.ApprovalResolved += (_, _) => Interlocked.Increment(ref resolvedCount);
        var terminalId = Guid.NewGuid();
        var request = Request(terminalId, timeoutSeconds: 5) with { IsPreApproval = true };

        var waiting = manager.RequestApprovalAsync(request);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.False(waiting.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(new MCPApprovalDecision.TimedOut(), await waiting);

        Assert.False(manager.ApproveOnce(request.Id));
        Assert.False(manager.ApproveTemporarily(request.Id, 30));
        Assert.False(manager.Reject(request.Id));
        Assert.Equal(1, resolvedCount);
        Assert.False(manager.HasActiveTemporaryGrant(terminalId));
    }

    [Fact]
    public async Task TimedGrantsEndOnTheClock()
    {
        var clock = new ManualTimeProvider();
        var manager = new MCPApprovalManager(clock);
        var terminalId = Guid.NewGuid();
        var request = Request(terminalId);

        var waiting = manager.RequestApprovalAsync(request);
        Assert.True(manager.ApproveTemporarily(request.Id, minutes: 0));
        Assert.Equal(new MCPApprovalDecision.ApprovedForSession(1), await waiting);
        Assert.Equal(clock.GetUtcNow().AddMinutes(1), manager.TemporaryGrantExpiration(terminalId));

        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.True(manager.HasActiveTemporaryGrant(terminalId));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(manager.TemporaryGrantExpiration(terminalId));
        Assert.False(manager.HasActiveTemporaryGrant(terminalId));
    }

    [Fact]
    public void RefusesTheSameRequestTwiceAndKeepsTheNewest300ActivityEntries()
    {
        var manager = new MCPApprovalManager();
        var request = Request(timeoutSeconds: 60);
        _ = manager.RequestApprovalAsync(request);
        Assert.Throws<InvalidOperationException>(() => { _ = manager.RequestApprovalAsync(request); });
        Assert.True(manager.Reject(request.Id));

        for (var index = 0; index < MCPApprovalManager.MaxActivityEntries + 5; index++)
        {
            manager.RecordActivity(new MCPActivityEntry
            {
                ToolName = "run_command", TargetDescription = $"t{index}", Outcome = MCPActivityOutcome.Succeeded, Detail = "",
            });
        }
        var log = manager.ActivityLog;
        Assert.Equal(MCPApprovalManager.MaxActivityEntries, log.Count);
        Assert.Equal($"t{MCPApprovalManager.MaxActivityEntries + 4}", log[0].TargetDescription);
        Assert.Equal("t5", log[^1].TargetDescription);

        manager.ClearActivityLog();
        Assert.Empty(manager.ActivityLog);
    }
}
