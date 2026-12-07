using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.MCP;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// The MCP wire format as macOS reads and writes it (<c>Tests/Fixtures/mcp/wire-macos.json</c>, written by the Swift
/// <c>MCPWireFixtureTests</c>): request decoding, the router's and the server's encoders, and the tool list.
/// </summary>
public sealed class MCPWireFixtureTests
{
    private static readonly JsonElement Fixture =
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(TestFiles.McpFixtures, "wire-macos.json"))).RootElement;

    private static IReadOnlyList<JsonElement> Rows(string section)
    {
        var rows = Fixture.GetProperty(section).EnumerateArray().ToList();
        Assert.NotEmpty(rows);
        return rows;
    }

    /// <summary>A value the fixture writes as <c>{"int": "1"}</c>, <c>{"double": "1.5"}</c>, ….</summary>
    private static JSONValue FromTagged(JsonElement tagged)
    {
        var (kind, value) = tagged.EnumerateObject().Select(p => (p.Name, p.Value)).Single();
        return kind switch
        {
            "null" => JSONValue.Null.Instance,
            "bool" => value.GetBoolean(),
            "int" => long.Parse(value.GetString()!, CultureInfo.InvariantCulture),
            "double" => double.Parse(value.GetString()!, CultureInfo.InvariantCulture),
            "string" => value.GetString()!,
            "array" => ValueList<JSONValue>.From(value.EnumerateArray().Select(FromTagged)),
            "object" => new JSONObject(value.EnumerateObject().Select(p => KeyValuePair.Create(p.Name, FromTagged(p.Value)))),
            _ => throw new InvalidDataException(kind),
        };
    }

    private static JSONRPCId? IdFromTagged(JsonElement tagged) =>
        tagged.ValueKind == JsonValueKind.Null ? null : FromTagged(tagged) switch
        {
            JSONValue.Int i => new JSONRPCId.Int(i.Value),
            JSONValue.String s => new JSONRPCId.String(s.Value),
            var other => throw new InvalidDataException(other.ToString()),
        };

    private static string Show(string text) => JsonSerializer.Serialize(text);

    private static void AssertNoMismatches(List<string> mismatches) =>
        Assert.True(mismatches.Count == 0, string.Join('\n', mismatches));

    [Fact]
    public void DecodesValuesAsMacOSDoes()
    {
        List<string> mismatches = [];
        foreach (var row in Rows("values"))
        {
            var input = row.GetProperty("input").GetString()!;
            var parsed = JSONValue.TryParse(Encoding.UTF8.GetBytes(input), out var actual);
            if (row.TryGetProperty("error", out _))
            {
                if (parsed) mismatches.Add($"{Show(input)}: expected an error, got {actual}");
                continue;
            }
            var expected = FromTagged(row.GetProperty("value"));
            if (!parsed || !expected.Equals(actual)) mismatches.Add($"{Show(input)}: expected {expected}, got {(parsed ? actual.ToString() : "an error")}");
        }
        AssertNoMismatches(mismatches);
    }

    [Fact]
    public void DecodesRequestsAsMacOSDoes()
    {
        List<string> mismatches = [];
        foreach (var row in Rows("requests"))
        {
            var input = row.GetProperty("input").GetString()!;
            JSONRPCRequest? actual;
            try
            {
                actual = JSONRPCRequest.Parse(Encoding.UTF8.GetBytes(input));
            }
            catch (FormatException)
            {
                actual = null;
            }
            if (row.TryGetProperty("error", out _))
            {
                if (actual is not null) mismatches.Add($"{Show(input)}: expected an error, got {actual}");
                continue;
            }
            var paramsElement = row.GetProperty("params");
            var expected = new JSONRPCRequest(
                row.GetProperty("jsonrpc").GetString()!,
                IdFromTagged(row.GetProperty("id")),
                row.GetProperty("method").GetString()!,
                paramsElement.ValueKind == JsonValueKind.Null ? null : FromTagged(paramsElement));
            if (expected != actual) mismatches.Add($"{Show(input)}: expected {expected}, got {actual?.ToString() ?? "an error"}");
        }
        AssertNoMismatches(mismatches);
    }

    [Fact]
    public void WritesValuesAsMacOSDoes()
    {
        List<string> mismatches = [];
        foreach (var row in Rows("encoded"))
        {
            var value = FromTagged(row.GetProperty("value"));
            var pretty = value.ToJson(pretty: true);
            if (pretty != row.GetProperty("pretty").GetString()) mismatches.Add($"{value} pretty: expected {Show(row.GetProperty("pretty").GetString()!)}, got {Show(pretty)}");
            if (row.TryGetProperty("compact", out var compact) && value.ToJson() != compact.GetString())
            {
                mismatches.Add($"{value} compact: expected {Show(compact.GetString()!)}, got {Show(value.ToJson())}");
            }
        }
        AssertNoMismatches(mismatches);
    }

    [Fact]
    public void WritesResponsesAsMacOSDoes()
    {
        JSONRPCResponse[] responses =
        [
            new(new JSONRPCId.Int(1), new JSONObject()),
            new(new JSONRPCId.String("a/b"), (JSONValue)ValueList.Create<JSONValue>(["x"])),
            new(null, new JSONRPCErrorObject(-32700, "Parse error")),
            new(new JSONRPCId.Int(2), new JSONRPCErrorObject(-32601, "Method not found: x", "d")),
        ];
        var expected = Rows("responses");
        Assert.Equal(expected.Count, responses.Length);
        for (var i = 0; i < responses.Length; i++)
        {
            var actual = JsonDocument.Parse(responses[i].ToJson()).RootElement;
            Assert.True(JsonElement.DeepEquals(expected[i], actual), $"expected {expected[i]}, got {actual}");
        }
    }

    [Fact]
    public void ListsTheMacOSToolsWithWindowsDescriptions()
    {
        var constants = Fixture.GetProperty("constants");
        Assert.Equal(MCPConstants.ProtocolVersion, constants.GetProperty("protocolVersion").GetString());
        Assert.Equal(MCPConstants.ServerName, constants.GetProperty("serverName").GetString());
        Assert.Equal(MCPConstants.ServerVersion, constants.GetProperty("serverVersion").GetString());

        var expectedTools = JsonNode.Parse(Fixture.GetProperty("tools").GetRawText())!.AsArray();
        foreach (var ((tool, property), description) in MCPToolRegistry.WindowsDescriptions)
        {
            var schema = expectedTools.Single(node => (string?)node!["name"] == tool)!["inputSchema"]!["properties"]![property]!;
            Assert.NotEqual(description, (string?)schema["description"]);
            schema["description"] = description;
        }
        AssertSameJson(expectedTools, MCPToolRegistry.AllTools());
        AssertSameJson(JsonNode.Parse(Fixture.GetProperty("resources").GetRawText()), MCPToolRegistry.AllResources());
        AssertSameJson(JsonNode.Parse(Fixture.GetProperty("resourceTemplates").GetRawText()), MCPToolRegistry.AllResourceTemplates());
    }

    private static void AssertSameJson(JsonNode? expected, ValueList<JSONValue> actual)
    {
        var actualNode = JsonNode.Parse(((JSONValue)actual).ToJson());
        Assert.True(JsonNode.DeepEquals(expected, actualNode),
            $"expected\n{expected?.ToJsonString()}\ngot\n{actualNode?.ToJsonString()}");
    }
}
