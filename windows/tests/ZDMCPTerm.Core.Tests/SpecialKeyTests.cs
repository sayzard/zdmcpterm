using System.Collections.Concurrent;
using System.Text;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Security;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// Port of <c>Tests/ZDMCPTermCoreTests/SpecialKeyTests.swift</c>. The two tests that drive <c>MCPToolRouter</c>
/// (approval separation, pre-approval tools) come with slice 5. In the language collection because the grant status
/// test checks English text.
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
}
