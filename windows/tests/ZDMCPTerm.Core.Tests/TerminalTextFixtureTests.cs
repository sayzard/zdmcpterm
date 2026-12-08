using System.Text;
using System.Text.Json;
using ZDMCPTerm.Core.SSH;
using ZDMCPTerm.Core.Terminal;

namespace ZDMCPTerm.Core.Tests;

/// <summary>
/// The text functions give the outputs macOS computed for the inputs in <c>Tests/Fixtures/terminal/text-macos.json</c>
/// (written by the Swift <c>TerminalTextFixtureTests</c>): graphemes, broken escape sequences and UTF-8, Foundation's
/// line breaks and Swift's number parsing.
/// </summary>
public sealed class TerminalTextFixtureTests
{
    private static readonly JsonElement Fixture =
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(TestFiles.TerminalFixtures, "text-macos.json"))).RootElement;

    private static IReadOnlyList<JsonElement> Rows(string section)
    {
        var rows = Fixture.GetProperty(section).EnumerateArray().ToList();
        Assert.NotEmpty(rows);
        return rows;
    }

    private static string? Text(JsonElement row, string name) =>
        row.GetProperty(name) is { ValueKind: JsonValueKind.Null } ? null : row.GetProperty(name).GetString();

    /// <summary>Non-printable characters as <c>\u{…}</c>, so a failure shows what differs.</summary>
    private static string Show(string? text)
    {
        if (text is null) return "null";
        var builder = new StringBuilder("\"");
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is < 0x20 or (>= 0x7F and <= 0xA0) || rune.Value > 0x7E) builder.Append($"\\u{{{rune.Value:X}}}");
            else builder.Append(rune.ToString());
        }
        return builder.Append('"').ToString();
    }

    private static void AssertNoMismatches(List<string> mismatches) =>
        Assert.True(mismatches.Count == 0, string.Join('\n', mismatches));

    [Fact]
    public void StripsEscapeSequencesAsMacOSDoes()
    {
        List<string> mismatches = [];
        foreach (var row in Rows("strip"))
        {
            var input = Text(row, "input")!;
            var actual = ANSIStripper.Strip(input);
            if (actual != Text(row, "output")) mismatches.Add($"{Show(input)}: expected {Show(Text(row, "output"))}, got {Show(actual)}");
        }
        AssertNoMismatches(mismatches);
    }

    [Fact]
    public void DecodesOutputBytesAsMacOSDoes()
    {
        List<string> mismatches = [];
        foreach (var row in Rows("bytes"))
        {
            var chunks = row.GetProperty("chunks").EnumerateArray().Select(chunk => Convert.FromBase64String(chunk.GetString()!)).ToList();
            var buffer = new OutputRingBuffer();
            foreach (var chunk in chunks) buffer.Append(chunk);
            var label = string.Join(" ", chunks.Select(Convert.ToHexString));

            var text = buffer.Read(stripANSI: true).Text;
            var raw = buffer.Read(stripANSI: false).Text;
            var established = SSHConnectionStateDetector.HasEstablishedSession(chunks.SelectMany(chunk => chunk).ToArray());
            if (text != Text(row, "text")) mismatches.Add($"{label} text: expected {Show(Text(row, "text"))}, got {Show(text)}");
            if (raw != Text(row, "raw")) mismatches.Add($"{label} raw: expected {Show(Text(row, "raw"))}, got {Show(raw)}");
            if (established != row.GetProperty("established").GetBoolean()) mismatches.Add($"{label} established: got {established}");
        }
        AssertNoMismatches(mismatches);
    }

    [Fact]
    public void ParsesSshConfigAsMacOSDoes()
    {
        List<string> mismatches = [];
        foreach (var row in Rows("sshConfig"))
        {
            var content = Text(row, "content")!;
            var expected = row.GetProperty("entries").EnumerateArray().Select(entry =>
                $"{Show(Text(entry, "alias"))} host={Show(Text(entry, "hostName"))} user={Show(Text(entry, "user"))} "
                + $"port={(entry.GetProperty("port") is { ValueKind: JsonValueKind.Number } port ? port.GetInt32() : "null")} "
                + $"identity={Show(Text(entry, "identityFile"))} jump={Show(Text(entry, "proxyJump"))} summary={Show(Text(entry, "summary"))}");
            var actual = SSHConfigParser.Parse(content).Select(entry =>
                $"{Show(entry.Alias)} host={Show(entry.HostName)} user={Show(entry.User)} "
                + $"port={(entry.Port is { } port ? port : "null")} "
                + $"identity={Show(entry.IdentityFile)} jump={Show(entry.ProxyJump)} summary={Show(entry.Summary)}");
            var expectedText = string.Join("\n  ", expected);
            var actualText = string.Join("\n  ", actual);
            if (expectedText != actualText) mismatches.Add($"{Show(content)}:\n expected\n  {expectedText}\n got\n  {actualText}");
        }
        AssertNoMismatches(mismatches);
    }

    [Fact]
    public void DetectsSshStatesAsMacOSDoes()
    {
        List<string> mismatches = [];
        foreach (var row in Rows("detector"))
        {
            var text = Text(row, "text")!;
            var established = SSHConnectionStateDetector.HasEstablishedSession(text);
            var prompt = SSHConnectionStateDetector.DetectInteractivePrompt(text)?.RawValue;
            var fatal = SSHConnectionStateDetector.DetectFatalError(text)?.RawValue;
            if (established != row.GetProperty("established").GetBoolean()) mismatches.Add($"{Show(text)} established: got {established}");
            if (prompt != Text(row, "prompt")) mismatches.Add($"{Show(text)} prompt: expected {Text(row, "prompt")}, got {prompt}");
            if (fatal != Text(row, "fatal")) mismatches.Add($"{Show(text)} fatal: expected {Text(row, "fatal")}, got {fatal}");
        }
        AssertNoMismatches(mismatches);
    }

    [Fact]
    public void NormalizesTitlesAsMacOSDoes()
    {
        List<string> mismatches = [];
        foreach (var row in Rows("titles"))
        {
            var raw = Text(row, "raw");
            var actual = LiveSessionSummary.NormalizedCustomTitle(raw, Text(row, "defaultTitle")!);
            if (actual != Text(row, "normalized")) mismatches.Add($"{Show(raw)}: expected {Show(Text(row, "normalized"))}, got {Show(actual)}");
        }
        foreach (var row in Rows("defaultTitles"))
        {
            var actual = LiveSessionSummary.DefaultTitle(Text(row, "profileName")!, row.GetProperty("sessionIndex").GetInt32());
            if (actual != Text(row, "title")) mismatches.Add($"default title: expected {Show(Text(row, "title"))}, got {Show(actual)}");
        }
        AssertNoMismatches(mismatches);
    }
}
