using System.Text;
using System.Text.Json;
using ZDMCPTerm.Core.MCP;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// The Focus Context provider against macOS: <c>Tests/Fixtures/mcp/focus-context-macos.json</c> holds inputs and what
/// the Swift provider made of them (written by <c>FocusContextFixtureTests.swift</c>). Responses must match byte for
/// byte. Windows paths are tested in <see cref="FocusContextTests"/>, since only Windows splits at <c>\</c>.
/// </summary>
public sealed class FocusContextFixtureTests
{
    private static readonly JsonElement Fixture =
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(TestFiles.McpFixtures, "focus-context-macos.json"))).RootElement;

    private static JSONValue Value(JsonElement element) => JSONValue.Parse(Encoding.UTF8.GetBytes(element.GetRawText()));

    [Fact]
    public void ReadsTheCharacterLimitAsMacOSDoes()
    {
        List<string> mismatches = [];
        foreach (var item in Fixture.GetProperty("maxCharacters").EnumerateArray())
        {
            var input = item.GetProperty("input");
            var bytes = input.ValueKind == JsonValueKind.Null ? null : Encoding.UTF8.GetBytes(input.GetString()!);
            var expected = item.GetProperty("maxCharacters").GetInt32();
            var actual = FocusContextProvider.RequestedMaxCharacters(bytes);
            if (actual != expected) mismatches.Add($"{input.GetRawText()}: {actual}, macOS {expected}");
        }
        var utf16 = Fixture.GetProperty("maxCharactersUTF16");
        var utf16Actual = FocusContextProvider.RequestedMaxCharacters(Convert.FromBase64String(utf16.GetProperty("base64").GetString()!));
        if (utf16Actual != utf16.GetProperty("maxCharacters").GetInt32()) mismatches.Add($"UTF-16: {utf16Actual}");
        Assert.Empty(mismatches);
    }

    [Fact]
    public void ReadsTheFocusedTerminalFromAToolResponseAsMacOSDoes()
    {
        List<string> mismatches = [];
        foreach (var item in Fixture.GetProperty("focusedTerminal").EnumerateArray())
        {
            var response = item.GetProperty("response").GetString()!;
            var expected = item.GetProperty("terminal");
            var actual = FocusContextProvider.FocusedTerminal(Encoding.UTF8.GetBytes(response));
            var matches = expected.ValueKind == JsonValueKind.Null
                ? actual is null
                : actual is not null && Value(expected).Equals(new JSONValue.Object(actual));
            if (!matches) mismatches.Add($"{response}: {actual?.ToString() ?? "null"}, macOS {expected.GetRawText()}");
        }
        Assert.Empty(mismatches);
    }

    [Fact]
    public void BuildsTheSameResponsesAsMacOS()
    {
        List<string> mismatches = [];
        foreach (var item in Fixture.GetProperty("responses").EnumerateArray())
        {
            var terminal = JSONValue.Parse(item.GetProperty("terminal").GetString()!).ObjectValue!;
            var output = FocusContextProvider.Response(terminal, item.GetProperty("maxCharacters").GetInt32(),
                directory => directory.EndsWith("api", StringComparison.Ordinal) ? "fix/login" : null);
            var text = Encoding.UTF8.GetString(output);
            if (text != item.GetProperty("text").GetString()) mismatches.Add($"{text}\n  macOS {item.GetProperty("text").GetString()}");
            if (!JSONValue.Parse(output).Equals(Value(item.GetProperty("json")))) mismatches.Add($"parsed: {text}");
        }
        Assert.Empty(mismatches);
    }

    [Fact]
    public void KeepsTheSameNewestLinesAsMacOS()
    {
        List<string> mismatches = [];
        foreach (var item in Fixture.GetProperty("newestLines").EnumerateArray())
        {
            var text = item.GetProperty("text").GetString()!;
            var limit = item.GetProperty("limit").GetInt32();
            var expected = item.GetProperty("newest").GetString()!;
            var actual = FocusContextProvider.NewestLines(text, limit);
            if (actual != expected) mismatches.Add($"{JsonSerializer.Serialize(text)} / {limit}: {JsonSerializer.Serialize(actual)}, macOS {JsonSerializer.Serialize(expected)}");
        }
        Assert.Empty(mismatches);
    }

    [Fact]
    public void WritesTheSameFailure() =>
        Assert.Equal(Fixture.GetProperty("failure").GetString(),
            Encoding.UTF8.GetString(FocusContextProvider.Failure("not_running", "zdmcpterm is not running.")));
}
