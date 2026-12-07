using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace ZDMCPTerm.Core.Json;

/// <summary>
/// JSON settings for the files the macOS app also reads and writes (<c>workspace.json</c>, inventory exports),
/// matching what its <c>JSONEncoder</c>/<c>JSONDecoder</c> do. The shared fixtures in
/// <c>Tests/Fixtures/workspace/</c> pin the format on both sides.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Nil optionals are left out (Swift's synthesized <c>encodeIfPresent</c>).</item>
/// <item>UUIDs are written in upper case, as Foundation writes them; both cases are read.</item>
/// <item>A key the Swift type requires is <see cref="JsonRequiredAttribute"/>; a missing one fails the whole
/// file, as it does on macOS. Unknown keys are ignored.</item>
/// <item>Enums are their exact raw strings; other case, padding, flag lists, numbers and unknown names fail.</item>
/// <item>Files may be UTF-8 (with or without a byte order mark) or UTF-16, which Foundation also reads and Windows
/// tools write (Notepad, Windows PowerShell 5.1's <c>&gt;</c> and <c>Out-File</c>). Output is UTF-8 without one.</item>
/// <item>Non-ASCII text is written as is (Swift does not escape it); Swift's <c>\/</c> reads the same.</item>
/// <item>Lines end in <c>\n</c> on every platform, as Swift writes them.</item>
/// <item>Keys are written in ordinal order, as Swift's <c>.sortedKeys</c> writes them, so a file saved on either
/// platform differs only in spacing (<c>" : "</c> against <c>": "</c>, and empty arrays), and in Swift's <c>\/</c>
/// for <c>/</c>.</item>
/// <item>A <c>null</c> where Swift has a non-optional fails, as it does on macOS.</item>
/// </list>
/// </remarks>
public static class SwiftJson
{
    public static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            IndentSize = 2,
            NewLine = "\n",
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
            NumberHandling = JsonNumberHandling.Strict,
            RespectNullableAnnotations = true,
            TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { SortPropertiesByName } },
        };
        options.Converters.Add(new UpperCaseGuidConverter());
        options.MakeReadOnly();
        return options;
    }

    private static void SortPropertiesByName(JsonTypeInfo info)
    {
        if (info.Kind != JsonTypeInfoKind.Object) return;
        var sorted = info.Properties.OrderBy(property => property.Name, StringComparer.Ordinal).ToList();
        info.Properties.Clear();
        foreach (var property in sorted) info.Properties.Add(property);
    }

    public static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    public static T Deserialize<T>(byte[] json) =>
        JsonSerializer.Deserialize<T>(AsUtf8(json).Span, Options) ?? throw new JsonException($"null where {typeof(T).Name} was expected");

    private static ReadOnlySpan<byte> Utf16LittleEndianBom => [0xFF, 0xFE];
    private static ReadOnlySpan<byte> Utf16BigEndianBom => [0xFE, 0xFF];

    /// <summary>
    /// The JSON as UTF-8 without a byte order mark: <paramref name="json"/> itself when it already is, else a
    /// transcoded copy. UTF-16 without a mark is recognized by the zero byte next to the first (ASCII) character.
    /// </summary>
    public static ReadOnlyMemory<byte> AsUtf8(byte[] json)
    {
        var span = json.AsSpan();
        if (span.StartsWith("\uFEFF"u8)) return json.AsMemory(3);
        if (span.StartsWith(Utf16LittleEndianBom)) return Encoding.UTF8.GetBytes(Encoding.Unicode.GetString(span[2..]));
        if (span.StartsWith(Utf16BigEndianBom)) return Encoding.UTF8.GetBytes(Encoding.BigEndianUnicode.GetString(span[2..]));
        if (span.Length >= 2 && span[0] == 0 && span[1] != 0) return Encoding.UTF8.GetBytes(Encoding.BigEndianUnicode.GetString(span));
        if (span.Length >= 2 && span[0] != 0 && span[1] == 0) return Encoding.UTF8.GetBytes(Encoding.Unicode.GetString(span));
        return json;
    }
}

/// <summary>Writes UUIDs the way Foundation's <c>UUID.uuidString</c> does.</summary>
public sealed class UpperCaseGuidConverter : JsonConverter<Guid>
{
    public override Guid Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && Guid.TryParseExact(reader.GetString(), "D", out var value)
            ? value
            : throw new JsonException("expected a UUID string");

    public override void Write(Utf8JsonWriter writer, Guid value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString("D").ToUpperInvariant());
}

/// <summary>
/// An enum as exactly its raw string, like a Swift <c>String</c>-backed enum: the names come from
/// <see cref="JsonStringEnumMemberNameAttribute"/>. (<see cref="JsonStringEnumConverter"/> also accepts other case,
/// surrounding spaces and comma-separated lists, which Swift rejects.)
/// </summary>
public sealed class StrictEnumConverter<TEnum> : JsonConverter<TEnum> where TEnum : struct, Enum
{
    private static readonly Dictionary<string, TEnum> ByName = new(StringComparer.Ordinal);
    private static readonly Dictionary<TEnum, string> ByValue = [];

    static StrictEnumConverter()
    {
        foreach (var field in typeof(TEnum).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            var name = field.GetCustomAttribute<JsonStringEnumMemberNameAttribute>()?.Name ?? field.Name;
            var value = (TEnum)field.GetValue(null)!;
            ByName.Add(name, value);
            ByValue.Add(value, name);
        }
    }

    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String && ByName.TryGetValue(reader.GetString()!, out var value)
            ? value
            : throw new JsonException($"not a {typeof(TEnum).Name} value");

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
        writer.WriteStringValue(ByValue.TryGetValue(value, out var name) ? name : throw new JsonException($"{value} has no raw value"));

    /// <summary>The raw string of <paramref name="value"/>.</summary>
    public static string RawValue(TEnum value) => ByValue[value];

    /// <summary>The case whose raw string is exactly <paramref name="raw"/>, like Swift's <c>init?(rawValue:)</c>.</summary>
    public static bool TryFromRawValue(string raw, out TEnum value) => ByName.TryGetValue(raw, out value);
}
