using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZDMCPTerm.Core.Localization;
using ZDMCPTerm.Core.MCP;
using ZDMCPTerm.Core.Security;
using ZDMCPTerm.Core.Storage;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// The router's answers against macOS: <c>Tests/Fixtures/mcp/router-macos.json</c> holds requests the Swift router
/// answered (<c>MCPRouterFixtureTests.swift</c>) over <c>workspace-macos.json</c> with no live sessions, in English.
/// The same requests go to this router in the same order, and each response must be the same JSON, tool result text
/// included. Terminals created during the run get new ids, written as <c>&lt;NEW:name&gt;</c>/<c>&lt;new:name&gt;</c>.
/// </summary>
[Collection(nameof(LanguageCollection))]
public sealed class MCPRouterFixtureTests
{
    /// <summary>
    /// Requests whose answer differs on purpose, by id, with the text Windows gives. Each is listed in
    /// docs/WINDOWS_PORT.ko.md.
    /// </summary>
    private static readonly Dictionary<string, string> WindowsAnswers = new()
    {
        // Foundation's decoding error text (in the system language on macOS) against .NET's.
        ["54"] = "Invalid terminal inventory JSON format: ",
    };

    [Fact]
    public async Task AnswersAsTheMacOSRouterDoes()
    {
        var previous = L10n.Language;
        L10n.SetLanguage(AppLanguage.English);
        using var temp = new TempDirectory();
        try
        {
            var storePath = temp.NewStorePath();
            Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
            File.Copy(Path.Combine(TestFiles.WorkspaceFixtures, "workspace-macos.json"), storePath);
            var store = new WorkspaceStore(storePath, seedDefaultsIfEmpty: false);
            var known = store.Profiles.Select(profile => profile.Id).ToHashSet();

            var approvals = new MCPApprovalManager();
            approvals.ApprovalRequested += request => approvals.ApproveOnce(request.Id);
            var specialKeys = new SpecialKeyStore();
            specialKeys.Update(1, "root password", "FIXTURE_SECRET_1", appendEnter: true);
            var router = new MCPToolRouter(store, new EchoSessionManager(), approvals, specialKeys);

            using var fixture = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(TestFiles.McpFixtures, "router-macos.json")));
            var calls = fixture.RootElement.GetProperty("calls").EnumerateArray().ToList();
            Assert.Equal(57, calls.Count);
            var mismatches = new List<string>();
            foreach (var call in calls)
            {
                var body = call.GetProperty("request").GetString()!;
                var response = await router.HandleAsync(JSONRPCRequest.Parse(Encoding.UTF8.GetBytes(body)));
                var expected = JsonNode.Parse(call.GetProperty("response").GetRawText());
                var actual = response is null ? null : JsonNode.Parse(Masked(response.ToJson(), store, known));
                var id = JsonNode.Parse(body)!["id"]?.ToJsonString().Trim('"');

                if (id is not null && WindowsAnswers.TryGetValue(id, out var windowsPrefix))
                {
                    var text = (string?)actual?["result"]?["content"]?[0]?["text"];
                    if (text is null || !text.StartsWith(windowsPrefix, StringComparison.Ordinal)) mismatches.Add($"{body}\n  got {actual?.ToJsonString()}");
                    continue;
                }
                if (!JsonNode.DeepEquals(expected, actual))
                {
                    mismatches.Add($"{body}\n  expected {expected?.ToJsonString()}\n  got      {actual?.ToJsonString()}");
                }
            }
            Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
        }
        finally
        {
            L10n.SetLanguage(previous);
        }
    }

    private static string Masked(string text, WorkspaceStore store, HashSet<Guid> known)
    {
        foreach (var profile in store.Profiles.Where(profile => !known.Contains(profile.Id)))
        {
            text = text
                .Replace(SwiftText.UuidString(profile.Id), $"<NEW:{profile.UniqueName}>", StringComparison.Ordinal)
                .Replace(profile.ShortId, $"<new:{profile.UniqueName}>", StringComparison.Ordinal);
        }
        return text;
    }
}
