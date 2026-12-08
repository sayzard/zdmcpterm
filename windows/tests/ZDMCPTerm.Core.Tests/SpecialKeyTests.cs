using System.Collections.Concurrent;
using System.Text;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Security;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// Port of <c>Tests/ZDMCPTermCoreTests/SpecialKeyTests.swift</c>. The two tests that drive <c>MCPToolRouter</c> run a
/// real shell on Windows (cmd.exe, where macOS runs /bin/sh) and an echoing stand-in elsewhere. In the language
/// collection because the grant status test checks English text.
/// </summary>
[Collection(nameof(LanguageCollection))]
public sealed class SpecialKeyTests
{
    [Fact]
    public void SpecialKeyStoreInMemoryLifecycleAndGrantRevocation()
    {
        var store = new SpecialKeyStore();
        Assert.Equal([1, 2, 3], store.Slots.Select(slot => slot.Slot));
        Assert.All(store.Slots, slot => Assert.False(slot.IsConfigured));

        const string secret1 = "SudoRoot!Pass#998877";
        const string secret2 = "sha256:9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08";
        store.Update(1, "root 비번", secret1, appendEnter: true);
        store.Update(2, "배포 해시", secret2, appendEnter: false);

        var slot1 = store.Slot(1)!;
        Assert.True(slot1.IsConfigured);
        Assert.Equal("root 비번", slot1.DisplayName);
        Assert.DoesNotContain(secret1, slot1.MaskedSummary());
        Assert.Contains("#1", slot1.MaskedSummary());
        Assert.Contains(L10n.Tr("toolbar.special_key.enter_tag"), slot1.MaskedSummary());

        Assert.Equal(Encoding.UTF8.GetBytes(secret1 + "\r"), store.PayloadData(1));
        Assert.Equal(Encoding.UTF8.GetBytes(secret1), store.PayloadData(1, pressEnterOverride: false));
        Assert.Equal(Encoding.UTF8.GetBytes(secret2), store.PayloadData(2));
        Assert.Equal(Encoding.UTF8.GetBytes(secret2 + "\r"), store.PayloadData(2, pressEnterOverride: true));
        Assert.Null(store.PayloadData(3));

        // A one-hour grant is active before 60 minutes and gone after.
        var t0 = DateTimeOffset.UtcNow;
        store.GrantMCPAccess(1, minutes: 60, from: t0);
        store.GrantMCPAccessUntilExit(2);

        Assert.True(store.HasActiveMCPGrant(1, t0.AddSeconds(3599)));
        Assert.False(store.HasActiveMCPGrant(1, t0.AddSeconds(3601)));
        Assert.True(store.HasActiveMCPGrant(2, t0.AddSeconds(86_400)));
        Assert.False(store.HasActiveMCPGrant(3, t0));

        // A new label keeps slot 1's grant; a new value revokes only slot 1's.
        store.Update(1, "prod root", secret1, appendEnter: true);
        Assert.True(store.HasActiveMCPGrant(1, t0.AddSeconds(60)));

        store.Update(1, "prod root", "NewRootPass!123", appendEnter: true);
        Assert.False(store.HasActiveMCPGrant(1, t0.AddSeconds(60)));
        Assert.True(store.HasActiveMCPGrant(2, t0.AddSeconds(60)));

        // Clearing slot 2 removes both the secret and the grant.
        store.Clear(2);
        Assert.False(store.Slot(2)!.IsConfigured);
        Assert.False(store.HasActiveMCPGrant(2));
    }

    [Fact]
    public async Task SpecialKeyApprovalManagerTimeoutResolvesCleanly()
    {
        var manager = new SpecialKeyApprovalManager();
        var resolved = new ConcurrentQueue<(Guid, SpecialKeyApprovalDecision)>();
        manager.ApprovalResolved += (request, decision) => resolved.Enqueue((request.Id, decision));

        var request = new SpecialKeyApprovalRequest
        {
            Slot = 1, KeyLabel = "root", MaskedPreview = "특수키 #1 [••••]", TargetName = "prod-1",
            Reasons = ["특수키 승인 필요"], TimeoutSeconds = 1,
        };
        var decision = await manager.RequestApprovalAsync(request).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(new SpecialKeyApprovalDecision.TimedOut(), decision);
        Assert.Empty(manager.PendingRequests);
        var (id, recorded) = Assert.Single(resolved);
        Assert.Equal(request.Id, id);
        Assert.Equal(new SpecialKeyApprovalDecision.TimedOut(), recorded);
    }

    // Windows port.

    [Fact]
    public void NeverPrintsTheSecretInText()
    {
        const string secret = "TopSecret!123";
        var slot = new SpecialKeySlot(1, "sudo", secret, appendEnter: true);
        Assert.DoesNotContain(secret, slot.ToString());
        Assert.Contains("IsConfigured = True", slot.ToString());
        Assert.DoesNotContain(secret, (slot with { Label = "other" }).ToString());

        var store = new SpecialKeyStore();
        store.Update(1, "sudo", secret, appendEnter: false);
        Assert.DoesNotContain(secret, string.Join(", ", store.Slots));
    }

    [Fact]
    public void RedactsLongerSecretsFirstAndLeavesShortOnes()
    {
        var store = new SpecialKeyStore();
        store.Update(1, "", "abc", appendEnter: false);
        store.Update(2, "", "abcdef", appendEnter: false);
        store.Update(3, "", "xy", appendEnter: false);

        Assert.Equal("[REDACTED_SPECIAL_KEY_#2] [REDACTED_SPECIAL_KEY_#1] xy", store.RedactSecrets("abcdef abc xy"));
        Assert.Equal("", store.RedactSecrets(""));
        Assert.Equal("ABC", store.RedactSecrets("ABC"));
    }

    [Fact]
    public void GrantsAreOnlyForSlotsOneToThreeAndSingleUseGrantsAreConsumed()
    {
        var clock = new ManualTimeProvider();
        var store = new SpecialKeyStore(clock);
        store.GrantMCPSingleUse(4);
        store.GrantMCPAccessUntilExit(0);
        store.Update(4, "x", "secret", appendEnter: false);
        Assert.Empty(store.McpGrants);
        Assert.Null(store.Slot(4));

        store.GrantMCPSingleUse(1);
        store.GrantMCPAccess(2, minutes: 0);
        Assert.Equal("once", store.ActiveGrant(1)!.McpGrantKind);
        Assert.Equal(clock.GetUtcNow().AddMinutes(1), store.ActiveGrant(2)!.ExpiresAt);

        store.ConsumeSingleUseGrantIfNeeded(2);
        Assert.True(store.HasActiveMCPGrant(2));
        store.ConsumeSingleUseGrantIfNeeded(1);
        Assert.False(store.HasActiveMCPGrant(1));

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(store.HasActiveMCPGrant(2));
        Assert.True(store.McpGrants.ContainsKey(2));
        store.PruneExpiredGrants();
        Assert.Empty(store.McpGrants);
    }

    [Fact]
    public void GrantStatusCountsDownInWholeUnits()
    {
        var previous = L10n.Language;
        try
        {
            L10n.SetLanguage(AppLanguage.English);
            var now = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
            SpecialKeyGrant In(TimeSpan span) => new SpecialKeyGrant.Until(now + span);

            Assert.Equal("1h 30m left", In(TimeSpan.FromMinutes(90)).StatusDescription(now));
            Assert.Equal("2h left", In(TimeSpan.FromHours(2)).StatusDescription(now));
            Assert.Equal("5m left", In(TimeSpan.FromSeconds(299)).StatusDescription(now));
            Assert.Equal("45s left", In(TimeSpan.FromSeconds(45)).StatusDescription(now));
            Assert.Equal("1s left", In(TimeSpan.FromMilliseconds(200)).StatusDescription(now));
            Assert.Equal("Expired", In(TimeSpan.Zero).StatusDescription(now));
            Assert.Equal("Allowed once", new SpecialKeyGrant.SingleUse().StatusDescription(now));
            Assert.Equal("Until quit", new SpecialKeyGrant.UntilAppExit().StatusDescription(now));

            Assert.Equal(1, In(TimeSpan.FromMilliseconds(200)).RemainingSeconds(now));
            Assert.Equal(0, In(TimeSpan.FromSeconds(-5)).RemainingSeconds(now));
            Assert.Null(new SpecialKeyGrant.UntilAppExit().RemainingSeconds(now));
            Assert.Equal(["once", "temporary", "until_exit"],
                new SpecialKeyGrant[] { new SpecialKeyGrant.SingleUse(), In(TimeSpan.FromMinutes(1)), new SpecialKeyGrant.UntilAppExit() }
                    .Select(grant => grant.McpGrantKind));
        }
        finally
        {
            L10n.SetLanguage(previous);
        }
    }

    [Fact]
    public async Task SpecialKeyApprovalsAreStrictlySeparatedFromMCPApprovals()
    {
        using var harness = new RouterHarness(TestSessions.Create());
        // Global MCP policy: approve everything.
        harness.Mode = MCPSecurityMode.AutoApprove;
        var mcpApprovalCount = 0;
        harness.Approvals.ApprovalRequested += _ => mcpApprovalCount++;
        var keyApprovalCount = 0;
        Action<SpecialKeyApprovalRequest>? onKeyRequest = null;
        harness.SpecialKeyApprovals.ApprovalRequested += request =>
        {
            keyApprovalCount++;
            onKeyRequest?.Invoke(request);
        };

        const string secret1 = "SUPER_SECRET_ROOT_9911";
        const string secret2 = "HASH_SECRET_ABCDEF_4422";
        harness.SpecialKeys.Update(1, "root 비번", secret1, appendEnter: true);
        harness.SpecialKeys.Update(2, "해시 토큰", secret2, appendEnter: false);

        // 1. list_special_keys shows what each slot is, never its value.
        var list = await harness.CallAsync("list_special_keys");
        Assert.False(list.IsError);
        Assert.DoesNotContain(secret1, list.Text);
        Assert.DoesNotContain(secret2, list.Text);
        var listed = list.Json!["special_keys"]!.AsArray();
        Assert.Equal(3, listed.Count);
        Assert.True((bool)listed[0]!["configured"]!);
        Assert.Equal("root 비번", (string)listed[0]!["label"]!);
        Assert.Equal("none", (string)listed[0]!["mcp_grant"]!);
        Assert.False((bool)listed[2]!["configured"]!);

        // A real local shell (an echoing stand-in off Windows), its terminal set to always allow.
        var create = await harness.CallAsync("create_terminal", new JSONObject
        {
            ["unique_name"] = "secret-box",
            ["group"] = "SecTest",
            ["kind"] = "local",
            ["shell"] = TestSessions.Shell,
            ["open_now"] = true,
        });
        Assert.False(create.IsError, create.Text);
        var sessionId = (string)create.Json!["session_id"]!;
        harness.Store.UpdateProfile(harness.Store.ProfileNamed("secret-box")! with { McpAccess = MCPAccessLevel.AutoApprove });

        // 2. A slot out of range or an empty slot fails without asking anyone.
        var invalidSlot = await harness.CallAsync("send_special_key", new JSONObject { ["session_id"] = sessionId, ["slot"] = 4 });
        Assert.True(invalidSlot.IsError);
        Assert.Contains("INVALID_SPECIAL_KEY_SLOT", invalidSlot.Text);
        var unconfiguredSlot = await harness.CallAsync("send_special_key", new JSONObject { ["session_id"] = sessionId, ["slot"] = 3 });
        Assert.True(unconfiguredSlot.IsError);
        Assert.Contains("SPECIAL_KEY_NOT_CONFIGURED", unconfiguredSlot.Text);
        Assert.Equal(0, keyApprovalCount);
        Assert.Equal(0, mcpApprovalCount);

        // 3. Even with MCP approving everything, the first use of slot 1 asks the special key approvals, not MCP's.
        SpecialKeyApprovalRequest? slot1Request = null;
        onKeyRequest = request =>
        {
            slot1Request = request;
            harness.SpecialKeyApprovals.ApproveForDuration(request.Id, 60);
        };
        Assert.False((await harness.CallAsync("send_input", new JSONObject { ["session_id"] = sessionId, ["text"] = "echo FIRST_" })).IsError);
        var send1 = await harness.CallAsync("send_special_key", new JSONObject { ["session_id"] = sessionId, ["slot"] = 1 });
        Assert.False(send1.IsError, send1.Text);
        Assert.Equal(1, keyApprovalCount);
        Assert.Equal(0, mcpApprovalCount);
        Assert.Equal(1, slot1Request?.Slot);
        Assert.DoesNotContain(secret1, slot1Request!.MaskedPreview);
        Assert.DoesNotContain(secret1, send1.Text);
        Assert.True((bool)send1.Json!["sent"]!);
        Assert.Equal(1, (int)send1.Json!["slot"]!);
        Assert.Equal("temporary", (string)send1.Json!["mcp_grant"]!);
        Assert.True((bool)send1.Json!["enter_sent"]!);
        Assert.All(harness.Approvals.ActivityLog, entry =>
        {
            Assert.DoesNotContain(secret1, entry.CommandPreview ?? "");
            Assert.DoesNotContain(secret1, entry.Detail);
        });

        // The shell got the value ("FIRST_<secret1>"); what MCP reads back has it masked.
        var screen1 = await WaitForScreenAsync(harness, sessionId, "FIRST_[REDACTED_SPECIAL_KEY_#1]");
        Assert.DoesNotContain(secret1, screen1);

        // 4. Revoking MCP's temporary grants leaves special key grants alone.
        harness.Approvals.RevokeTemporaryGrants();
        Assert.True(harness.SpecialKeys.HasActiveMCPGrant(1));
        Assert.False((await harness.CallAsync("send_special_key", new JSONObject { ["session_id"] = sessionId, ["slot"] = 1 })).IsError);
        Assert.Equal(1, keyApprovalCount);

        // 5. Slot 2 asks on its own; allowed until the app quits.
        SpecialKeyApprovalRequest? slot2Request = null;
        onKeyRequest = request =>
        {
            slot2Request = request;
            harness.SpecialKeyApprovals.ApproveUntilAppExit(request.Id);
        };
        var send2 = await harness.CallAsync("send_special_key", new JSONObject
        {
            ["session_id"] = sessionId,
            ["slot"] = 2,
            ["press_enter"] = true,
        });
        Assert.False(send2.IsError, send2.Text);
        Assert.Equal(2, keyApprovalCount);
        Assert.Equal(0, mcpApprovalCount);
        Assert.Equal(2, slot2Request?.Slot);
        Assert.DoesNotContain(secret2, slot2Request!.MaskedPreview);
        Assert.DoesNotContain(secret2, send2.Text);
        Assert.Equal("until_exit", (string)send2.Json!["mcp_grant"]!);
        Assert.True((bool)send2.Json!["enter_sent"]!);
        Assert.False((await harness.CallAsync("send_special_key", new JSONObject { ["session_id"] = sessionId, ["slot"] = 2 })).IsError);
        Assert.Equal(2, keyApprovalCount);

        // 6. A new value for slot 1 drops its grant, so the next use asks again (and is refused here).
        harness.SpecialKeys.Update(1, "root 비번", "ROTATED_SECRET_777", appendEnter: true);
        onKeyRequest = request => harness.SpecialKeyApprovals.Reject(request.Id, "Rotated secret denied");
        var send1AfterRotate = await harness.CallAsync("send_special_key", new JSONObject { ["session_id"] = sessionId, ["slot"] = 1 });
        Assert.True(send1AfterRotate.IsError);
        Assert.Contains("USER_REJECTED", send1AfterRotate.Text);
        Assert.Equal(3, keyApprovalCount);
        Assert.Equal(0, mcpApprovalCount);

        // 7. A read-only terminal refuses special keys before asking.
        harness.Store.UpdateProfile(harness.Store.ProfileNamed("secret-box")! with { McpAccess = MCPAccessLevel.ReadOnly });
        var sendReadOnly = await harness.CallAsync("send_special_key", new JSONObject { ["session_id"] = sessionId, ["slot"] = 2 });
        Assert.True(sendReadOnly.IsError);
        Assert.Contains("MCP_ACCESS_DENIED", sendReadOnly.Text);

        // 8. workspace.json never holds a special key value.
        var saved = File.ReadAllText(harness.StorePath);
        Assert.DoesNotContain(secret1, saved);
        Assert.DoesNotContain(secret2, saved);
        Assert.DoesNotContain("ROTATED_SECRET_777", saved);

        harness.Sessions.CloseSession(Guid.Parse(sessionId));
    }

    [Fact]
    public async Task PreApprovalToolsAuthorizeTerminalAndSpecialKeysIndependently()
    {
        using var harness = new RouterHarness(TestSessions.Create());
        // Every write asks unless approved in advance.
        harness.Mode = MCPSecurityMode.Strict;

        var group = harness.Store.FindOrCreateGroup("PreApprove");
        var profile = harness.Store.CreateProfile("install-host", group.Id, TerminalKind.Local, localShell: TestSessions.Shell);
        var sessionId = harness.Sessions.OpenSession(profile, focusTab: false, forceNew: true);
        var sessionText = SwiftText.UuidString(sessionId);

        const string secret1 = "PREAPPROVE_ROOT_PASS_123";
        const string secret2 = "SINGLE_USE_TOKEN_456";
        harness.SpecialKeys.Update(1, "root 비번", secret1, appendEnter: true);
        harness.SpecialKeys.Update(2, "1회용 토큰", secret2, appendEnter: false);

        var mcpPromptCount = 0;
        var keyPromptCount = 0;
        MCPApprovalRequest? terminalRequest = null;
        Action<SpecialKeyApprovalRequest>? onKeyRequest = null;
        harness.Approvals.ApprovalRequested += request =>
        {
            mcpPromptCount++;
            terminalRequest = request;
            harness.Approvals.ApproveTemporarily(request.Id, request.RequestedDurationMinutes ?? 30);
        };
        harness.SpecialKeyApprovals.ApprovalRequested += request =>
        {
            keyPromptCount++;
            onKeyRequest?.Invoke(request);
        };

        // 1. request_terminal_approval asks MCP's approvals only.
        var terminalPre = await harness.CallAsync("request_terminal_approval", new JSONObject
        {
            ["unique_name"] = "install-host",
            ["reason"] = "패키지 설치 및 리부팅 자동화",
            ["duration_minutes"] = 30,
        });
        Assert.False(terminalPre.IsError, terminalPre.Text);
        Assert.True((bool)terminalPre.Json!["approved"]!);
        Assert.False((bool)terminalPre.Json!["already_approved"]!);
        Assert.Equal("temporary", (string)terminalPre.Json!["grant_type"]!);
        Assert.Equal(30, (int)terminalPre.Json!["granted_minutes"]!);
        Assert.Equal(1, mcpPromptCount);
        Assert.Equal(0, keyPromptCount);
        Assert.True(terminalRequest?.IsPreApproval);
        Assert.Equal(30, terminalRequest?.RequestedDurationMinutes);

        var terminalPreAgain = await harness.CallAsync("request_terminal_approval", new JSONObject { ["session_id"] = sessionText });
        Assert.False(terminalPreAgain.IsError);
        Assert.True((bool)terminalPreAgain.Json!["already_approved"]!);
        Assert.Equal(1, mcpPromptCount);

        // A command in strict mode now runs without asking again.
        var run = await harness.CallAsync("run_command", new JSONObject
        {
            ["session_id"] = sessionText,
            ["command"] = "echo PREAPPROVED_CMD_OK",
            ["timeout_seconds"] = 3,
        });
        Assert.False(run.IsError, run.Text);
        Assert.Contains("PREAPPROVED_CMD_OK", run.Text);
        Assert.Equal(1, mcpPromptCount);

        // 2. Slot 1 approved in advance for an hour asks the special key approvals only.
        SpecialKeyApprovalRequest? key1Request = null;
        onKeyRequest = request =>
        {
            key1Request = request;
            harness.SpecialKeyApprovals.ApproveForDuration(request.Id, request.RequestedDurationMinutes ?? 60);
        };
        var key1Pre = await harness.CallAsync("request_special_key_approval", new JSONObject
        {
            ["slot"] = 1,
            ["reason"] = "sudo 설치 작업용 1시간 허가",
            ["duration_minutes"] = 60,
            ["unique_name"] = "install-host",
        });
        Assert.False(key1Pre.IsError, key1Pre.Text);
        Assert.True((bool)key1Pre.Json!["approved"]!);
        Assert.False((bool)key1Pre.Json!["already_approved"]!);
        Assert.Equal("temporary", (string)key1Pre.Json!["mcp_grant"]!);
        Assert.Equal(60, (int)key1Pre.Json!["granted_minutes"]!);
        Assert.DoesNotContain(secret1, key1Pre.Text);
        Assert.Equal(1, keyPromptCount);
        Assert.Equal(1, mcpPromptCount);
        Assert.True(key1Request?.IsPreApproval);
        Assert.Equal(60, key1Request?.RequestedDurationMinutes);
        Assert.DoesNotContain(secret1, key1Request!.MaskedPreview);

        var key1PreAgain = await harness.CallAsync("request_special_key_approval", new JSONObject { ["slot"] = 1 });
        Assert.False(key1PreAgain.IsError);
        Assert.True((bool)key1PreAgain.Json!["already_approved"]!);
        Assert.Equal(1, keyPromptCount);

        var send1 = await harness.CallAsync("send_special_key", new JSONObject { ["session_id"] = sessionText, ["slot"] = 1 });
        Assert.False(send1.IsError, send1.Text);
        Assert.True((bool)send1.Json!["sent"]!);
        Assert.Equal(1, keyPromptCount);

        // 3. Slot 2 allowed once: the grant is used up by one send.
        onKeyRequest = request => harness.SpecialKeyApprovals.ApproveOnce(request.Id);
        var key2Pre = await harness.CallAsync("request_special_key_approval", new JSONObject
        {
            ["slot"] = 2,
            ["reason"] = "1회성 배포 토큰",
        });
        Assert.False(key2Pre.IsError);
        Assert.Equal("once", (string)key2Pre.Json!["mcp_grant"]!);
        Assert.Equal(2, keyPromptCount);

        Assert.False((await harness.CallAsync("send_special_key", new JSONObject { ["session_id"] = sessionText, ["slot"] = 2 })).IsError);
        Assert.Equal(2, keyPromptCount);
        Assert.False((await harness.CallAsync("send_special_key", new JSONObject { ["session_id"] = sessionText, ["slot"] = 2 })).IsError);
        Assert.Equal(3, keyPromptCount);

        harness.Sessions.CloseSession(sessionId);
    }

    /// <summary>The session's screen as MCP reads it, once it shows <paramref name="expected"/> (or after 10 seconds).</summary>
    private static async Task<string> WaitForScreenAsync(RouterHarness harness, string sessionId, string expected)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var screen = await harness.CallAsync("read_terminal_screen", new JSONObject { ["session_id"] = sessionId, ["lines"] = 50 });
            if (screen.Text.Contains(expected, StringComparison.Ordinal) || clock.Elapsed > TimeSpan.FromSeconds(10))
            {
                Assert.Contains(expected, screen.Text);
                return screen.Text;
            }
            await Task.Delay(100, TestContext.Current.CancellationToken);
        }
    }
}
