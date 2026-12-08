using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.Models;
using ZDMCPTerm.Core.Security;
using ZDMCPTerm.Core.Storage;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// The Windows side of <c>Tests/ZDMCPTermCoreTests/CrossPlatformFixtureTests.swift</c>: the same workspace and
/// inventory, checked against the files macOS wrote (<c>*-macos.json</c>) and pinned as the files this app writes
/// (<c>*-windows.json</c>, which the Swift suite decodes). Run with <c>ZD_WRITE_FIXTURES=1</c> to write the Windows
/// files again after a deliberate format change. Files are compared as JSON values, not bytes.
/// </summary>
public sealed class CrossPlatformFixtureTests
{
    private static readonly Guid LocalGroupId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid ServerGroupId = Guid.Parse("22222222-2222-4222-8222-222222222222");

    /// <summary>The same values as the Swift suite's <c>snapshot</c>.</summary>
    internal static readonly WorkspaceSnapshot Snapshot = new()
    {
        Groups =
        [
            new TerminalGroup
            {
                Id = LocalGroupId, Name = "Local", IconName = "laptopcomputer", AccentColor = "#34D399",
                SortOrder = 0, IsExpanded = true, DefaultMCPAccess = MCPAccessLevel.InheritPolicy,
            },
            new TerminalGroup
            {
                Id = ServerGroupId, Name = "운영 서버", IconName = "server.rack", AccentColor = "#5E9EFF",
                SortOrder = 1, IsExpanded = false, DefaultMCPAccess = MCPAccessLevel.AlwaysAsk,
            },
        ],
        Profiles =
        [
            new TerminalProfile
            {
                Id = Guid.Parse("AAAAAAAA-0000-4000-8000-000000000001"),
                UniqueName = "local-main", GroupId = LocalGroupId, SortOrder = 0, Kind = TerminalKind.Local,
            },
            new TerminalProfile
            {
                Id = Guid.Parse("AAAAAAAA-0000-4000-8000-000000000002"),
                UniqueName = "build-box", GroupId = LocalGroupId, SortOrder = 1, Kind = TerminalKind.Local,
                LocalShell = "/bin/zsh", WorkingDirectory = "~/src/app", StartupCommand = "make watch",
                McpAccess = MCPAccessLevel.AutoApprove, ColorTag = "#F59E0B",
            },
            new TerminalProfile
            {
                Id = Guid.Parse("AAAAAAAA-0000-4000-8000-000000000003"),
                UniqueName = "prod-db", GroupId = ServerGroupId, SortOrder = 0, Kind = TerminalKind.Ssh,
                Ssh = new SSHConfig
                {
                    Host = "db.example.internal", Port = 2222, Username = "deploy",
                    IdentityFile = "~/.ssh/id_ed25519", ProxyJump = "bastion.example.internal",
                    ExtraArgs = ["-o", "ServerAliveInterval=30"], UseSSHConfigAlias = false,
                },
                McpAccess = MCPAccessLevel.ReadOnly,
            },
            new TerminalProfile
            {
                Id = Guid.Parse("AAAAAAAA-0000-4000-8000-000000000004"),
                UniqueName = "jump-alias", GroupId = ServerGroupId, SortOrder = 1, Kind = TerminalKind.Ssh,
                Ssh = new SSHConfig { Host = "bastion", UseSSHConfigAlias = true },
                McpAccess = MCPAccessLevel.AlwaysAsk,
            },
        ],
        SecurityPolicy = new MCPSecurityPolicy
        {
            Mode = MCPSecurityMode.Strict, ApprovalTimeoutSeconds = 45, TemporaryApprovalMinutes = 5, NotifyOnApproval = false,
            CustomConfirmPatterns = [@"\bterraform\s+apply\b"], BlockedPatterns = [@"\brm\s+-rf\s+/"],
            RequireAuthToken = true, ServerPort = 24581, AutoStartServer = false,
        },
        Appearance = new TerminalAppearance
        {
            ThemeName = "Catppuccin Mocha", FontFamily = "SF Mono", FontSize = 13.5, BackgroundOpacity = 0.95,
            Language = AppLanguage.Korean,
        },
    };

    /// <summary>The export of <see cref="Snapshot"/> at a fixed time, as the Swift suite's <c>bundle</c>.</summary>
    internal static readonly WorkspaceInventoryBundle Bundle = new()
    {
        ExportedAt = "2026-12-07T12:00:00Z",
        Groups = Snapshot.Groups.Select(group => new ExportedGroupEntry
        {
            Name = group.Name, IconName = group.IconName, AccentColor = group.AccentColor,
            IsExpanded = group.IsExpanded, DefaultMCPAccess = group.DefaultMCPAccess,
            Terminals = Snapshot.Profiles.Where(profile => profile.GroupId == group.Id).Select(ExportedTerminalEntry.From).ToValueList(),
        }).ToValueList(),
    };

    private static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(TestFiles.WorkspaceFixtures, name));

    /// <summary>Writes the fixture when asked to, otherwise checks the encoding still matches it as a JSON value.</summary>
    private static void Pin(byte[] data, string name)
    {
        var path = Path.Combine(TestFiles.WorkspaceFixtures, name);
        if (Environment.GetEnvironmentVariable("ZD_WRITE_FIXTURES") == "1")
        {
            File.WriteAllBytes(path, data);
            return;
        }
        AssertSameJson(File.ReadAllBytes(path), data);
    }

    private static void AssertSameJson(byte[] expected, byte[] actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)),
            $"JSON differs:\n{System.Text.Encoding.UTF8.GetString(actual)}");

    /// <summary>Every object key in document order.</summary>
    private static List<string> KeyOrder(byte[] json)
    {
        var keys = new List<string>();
        void Walk(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    keys.Add(property.Name);
                    Walk(property.Value);
                }
            }
            else if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray()) Walk(item);
            }
        }
        using var document = JsonDocument.Parse(json);
        Walk(document.RootElement);
        return keys;
    }

    [Fact]
    public void WorkspaceEncodingMatchesTheFixture() => Pin(SwiftJson.Serialize(Snapshot), "workspace-windows.json");

    [Fact]
    public void InventoryEncodingMatchesTheFixture() => Pin(Bundle.EncodedJson(), "inventory-windows.json");

    [Fact]
    public void DecodesTheMacOSWorkspace() =>
        Assert.Equal(Snapshot, SwiftJson.Deserialize<WorkspaceSnapshot>(Read("workspace-macos.json")));

    [Fact]
    public void DecodesTheMacOSInventory() =>
        Assert.Equal(Bundle, WorkspaceInventoryBundle.DecodeFlexible(Read("inventory-macos.json")));

    [Fact]
    public void WritesTheSameValuesAndKeyOrderAsMacOS()
    {
        var workspace = SwiftJson.Serialize(Snapshot);
        AssertSameJson(Read("workspace-macos.json"), workspace);
        Assert.Equal(KeyOrder(Read("workspace-macos.json")), KeyOrder(workspace));

        var inventory = Bundle.EncodedJson();
        AssertSameJson(Read("inventory-macos.json"), inventory);
        Assert.Equal(KeyOrder(Read("inventory-macos.json")), KeyOrder(inventory));
    }

    [Fact]
    public void WritesUpperCaseUuidsUnescapedKoreanAndLfLineEnds()
    {
        var text = System.Text.Encoding.UTF8.GetString(SwiftJson.Serialize(Snapshot));
        Assert.Contains("\"AAAAAAAA-0000-4000-8000-000000000001\"", text);
        Assert.Contains("\"운영 서버\"", text);
        Assert.DoesNotContain("\r", text);
        Assert.DoesNotContain("\"username\": null", text);
    }

    [Fact]
    public void RejectsAWorkspaceMissingARequiredKey() =>
        Assert.ThrowsAny<JsonException>(() => SwiftJson.Deserialize<WorkspaceSnapshot>(Read("workspace-missing-required.json")));

    [Fact]
    public void IgnoresUnknownKeys() =>
        Assert.Equal(Snapshot, SwiftJson.Deserialize<WorkspaceSnapshot>(Read("workspace-unknown-keys.json")));

    [Fact]
    public void FillsDefaultsForOptionalSettings()
    {
        var decoded = SwiftJson.Deserialize<WorkspaceSnapshot>(Read("workspace-defaults.json"));
        Assert.Equal(new MCPSecurityPolicy(), decoded.SecurityPolicy);
        Assert.Equal(new TerminalAppearance(), decoded.Appearance);
        Assert.Single(decoded.Groups);
        Assert.Empty(decoded.Profiles);
    }

    [Fact]
    public void DecodesALooseInventory()
    {
        var decoded = WorkspaceInventoryBundle.DecodeFlexible(Read("inventory-loose.json"));
        Assert.Equal(WorkspaceInventoryBundle.CurrentFormat, decoded.Format);
        Assert.Equal(WorkspaceInventoryBundle.CurrentVersion, decoded.Version);
        ExportedGroupEntry[] expected =
        [
            new() { Name = "Imported", Terminals = [new ExportedTerminalEntry { UniqueName = "web-1", Kind = TerminalKind.Local }] },
        ];
        Assert.Equal(expected, decoded.Groups);
    }

    [Theory]
    [InlineData("""{"id":"11111111-1111-4111-8111-111111111111","name":null,"iconName":"x","accentColor":"#000000","sortOrder":0,"isExpanded":true,"defaultMCPAccess":"inheritPolicy"}""")]
    [InlineData("""{"id":"11111111-1111-4111-8111-111111111111","name":"a","iconName":"x","accentColor":"#000000","sortOrder":0,"isExpanded":true,"defaultMCPAccess":"sometimes"}""")]
    [InlineData("""{"id":"11111111-1111-4111-8111-111111111111","name":"a","iconName":"x","accentColor":"#000000","sortOrder":0,"isExpanded":1,"defaultMCPAccess":"inheritPolicy"}""")]
    [InlineData("""{"id":"11111111-1111-4111-8111-111111111111","name":"a","iconName":"x","accentColor":"#000000","sortOrder":"0","isExpanded":true,"defaultMCPAccess":"inheritPolicy"}""")]
    [InlineData("""{"id":"11111111-1111-4111-8111-111111111111","name":"a","iconName":"x","accentColor":"#000000","sortOrder":0,"isExpanded":true,"defaultMCPAccess":"ReadOnly"}""")]
    [InlineData("""{"id":"11111111-1111-4111-8111-111111111111","name":"a","iconName":"x","accentColor":"#000000","sortOrder":0,"isExpanded":true,"defaultMCPAccess":" readOnly"}""")]
    [InlineData("""{"id":"11111111-1111-4111-8111-111111111111","name":"a","iconName":"x","accentColor":"#000000","sortOrder":0,"isExpanded":true,"defaultMCPAccess":"readOnly, alwaysAsk"}""")]
    [InlineData("""{"id":"11111111-1111-4111-8111-111111111111","name":"a","iconName":"x","accentColor":"#000000","sortOrder":0,"isExpanded":true,"defaultMCPAccess":"0"}""")]
    [InlineData("""{"id":"11111111-1111-4111-8111-111111111111","name":"a","iconName":"x","accentColor":"#000000","sortOrder":0,"isExpanded":true,"defaultMCPAccess":0}""")]
    [InlineData("""{"id":"not-a-uuid","name":"a","iconName":"x","accentColor":"#000000","sortOrder":0,"isExpanded":true,"defaultMCPAccess":"inheritPolicy"}""")]
    public void RejectsWhatSwiftRejects(string json) =>
        Assert.ThrowsAny<JsonException>(() => SwiftJson.Deserialize<TerminalGroup>(System.Text.Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void ReadsTheEncodingsFoundationReads()
    {
        // UTF-8 with a byte order mark (Notepad) and UTF-16 (Windows PowerShell 5.1's ">" and Out-File).
        var text = System.Text.Encoding.UTF8.GetString(Read("workspace-macos.json"));
        byte[][] encodings =
        [
            [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes(text)],
            [0xFF, 0xFE, .. System.Text.Encoding.Unicode.GetBytes(text)],
            [0xFE, 0xFF, .. System.Text.Encoding.BigEndianUnicode.GetBytes(text)],
            System.Text.Encoding.Unicode.GetBytes(text),
            System.Text.Encoding.BigEndianUnicode.GetBytes(text),
        ];
        foreach (var data in encodings)
        {
            Assert.Equal(Snapshot, SwiftJson.Deserialize<WorkspaceSnapshot>(data));
            Assert.Equal(Snapshot.Groups.Count, WorkspaceInventoryBundle.DecodeFlexible(data).Groups.Count);
        }
        byte[] inventory = [0xEF, 0xBB, 0xBF, .. Read("inventory-macos.json")];
        Assert.Equal(Bundle, WorkspaceInventoryBundle.DecodeFlexible(inventory));
    }

    [Fact]
    public void ReadsLowerCaseUuidsAndEscapedSlashes()
    {
        var group = SwiftJson.Deserialize<TerminalGroup>(System.Text.Encoding.UTF8.GetBytes(
            """{"id":"aaaaaaaa-0000-4000-8000-000000000001","name":"a\/b","iconName":"x","accentColor":"#000000","sortOrder":0,"isExpanded":true,"defaultMCPAccess":"inheritPolicy"}"""));
        Assert.Equal(Guid.Parse("AAAAAAAA-0000-4000-8000-000000000001"), group.Id);
        Assert.Equal("a/b", group.Name);
    }

    // Command risk decisions: the macOS classifier wrote Tests/Fixtures/security/command-risk-macos.json.

    /// <summary>Commands that reach every step of the decision and match no Windows-only pattern.</summary>
    private static readonly (string? Command, string[] Extra)[] RiskCases =
    [
        (null, []), ("", []), ("uptime", []), ("uptime", ["extra"]),
        ("git push --force && kubectl delete pod web-1", []), ("terraform apply", []), ("shutdown -h now", []),
    ];

    [Fact]
    public void CommandRiskDecisionsMatchMacOS()
    {
        using var fixture = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(TestFiles.SecurityFixtures, "command-risk-macos.json")));
        var expected = fixture.RootElement.GetProperty("rows").EnumerateArray().Select(row => row.GetString()!).ToList();
        Assert.Equal(672, expected.Count);
        Assert.Equal(expected, CommandRiskRows());
    }

    /// <summary>The same rows as <c>commandRiskRows()</c> in the Swift suite, in the same order.</summary>
    private static List<string> CommandRiskRows()
    {
        var rows = new List<string>();
        foreach (var mode in new[] { MCPSecurityMode.Strict, MCPSecurityMode.Smart, MCPSecurityMode.AutoApprove })
        {
            var policy = new MCPSecurityPolicy
            {
                Mode = mode, CustomConfirmPatterns = [@"\bterraform\s+apply\b"], BlockedPatterns = [@"\bshutdown\b"],
            };
            foreach (var access in new[] { MCPAccessLevel.InheritPolicy, MCPAccessLevel.AlwaysAsk, MCPAccessLevel.AutoApprove, MCPAccessLevel.ReadOnly })
            foreach (var kind in new[] { TerminalKind.Local, TerminalKind.Ssh })
            foreach (var broadcast in new[] { false, true })
            foreach (var temporary in new[] { false, true })
            {
                for (var index = 0; index < RiskCases.Length; index++)
                {
                    var (command, extra) = RiskCases[index];
                    var outcome = CommandRiskClassifier.Evaluate("run_command", command, kind, broadcast, access, policy, temporary, extra) switch
                    {
                        CommandRiskEvaluation.Safe => "safe",
                        CommandRiskEvaluation.RequiresConfirmation confirm =>
                            $"confirm[{string.Join(", ", confirm.Reasons.Select(reason => RiskToken(reason, policy)))}]",
                        CommandRiskEvaluation.Blocked blocked => $"blocked[{RiskToken(blocked.Reason, policy)}]",
                        _ => throw new UnreachableException(),
                    };
                    rows.Add($"{Raw(mode)} {Raw(access)} {Raw(kind)} broadcast={Bool(broadcast)} temporary={Bool(temporary)} case={index} => {outcome}");
                }
            }
        }
        return rows;

        static string Raw<T>(T value) where T : struct, Enum => StrictEnumConverter<T>.RawValue(value);
        static string Bool(bool value) => value ? "true" : "false";
    }

    /// <summary>A language-independent name for a reason (English or Korean), as the Swift suite names it.</summary>
    private static string RiskToken(string reason, MCPSecurityPolicy policy)
    {
        bool Renders(string key, params object[] args) => L10n.SupportedCodes.Any(code =>
        {
            var template = L10n.Table(code)[key];
            return reason == (args.Length == 0 ? template : PrintfFormat.Format(template, CultureInfo.GetCultureInfo(code), args));
        });

        if (reason == "extra") return "extra";
        if (Renders("risk.read_only")) return "read_only";
        if (Renders("risk.always_ask")) return "always_ask";
        if (Renders("risk.broadcast")) return "broadcast";
        if (Renders("risk.ssh_remote")) return "ssh";
        if (Renders("risk.strict_mode", "run_command")) return "strict";
        foreach (var (name, _) in MCPSecurityPolicy.DefaultDangerousPatterns.Concat(MCPSecurityPolicy.WindowsDangerousPatterns))
        {
            if (Renders("risk.dangerous_pattern", name)) return $"dangerous:{name}";
        }
        foreach (var pattern in policy.CustomConfirmPatterns)
        {
            if (Renders("risk.custom_pattern", pattern)) return $"custom:{pattern}";
        }
        foreach (var pattern in policy.BlockedPatterns)
        {
            if (Renders("risk.blocked_pattern", pattern)) return $"blocked:{pattern}";
        }
        return "?" + reason;
    }
}
