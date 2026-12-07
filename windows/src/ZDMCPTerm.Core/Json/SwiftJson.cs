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
/// <item>Enums are their exact raw strings; numbers and unknown names fail.</item>
/// <item>Non-ASCII text is written as is (Swift does not escape it); Swift's <c>\/</c> reads the same.</item>
/// <item>Lines end in <c>\n</c> on every platform, as Swift writes them.</item>
/// <item>Keys are written in ordinal order, as Swift's <c>.sortedKeys</c> writes them, so files diff cleanly across
/// platforms (only the <c>" : "</c> spacing differs).</item>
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

    public static T Deserialize<T>(ReadOnlySpan<byte> json) =>
        JsonSerializer.Deserialize<T>(json, Options) ?? throw new JsonException($"null where {typeof(T).Name} was expected");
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

/// <summary>An enum as its raw string only (the names come from <see cref="JsonStringEnumMemberNameAttribute"/>).</summary>
public sealed class StrictEnumConverter<TEnum>() : JsonStringEnumConverter<TEnum>(namingPolicy: null, allowIntegerValues: false)
    where TEnum : struct, Enum;
