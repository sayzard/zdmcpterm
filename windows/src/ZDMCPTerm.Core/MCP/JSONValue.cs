using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ZDMCPTerm.Core.Json;
using ZDMCPTerm.Core.Text;

namespace ZDMCPTerm.Core.MCP;

/// <summary>
/// Port of the macOS <c>JSONValue</c>: any JSON value of an MCP request or result, read and written as the macOS
/// app's <c>JSONDecoder</c> and <c>JSONEncoder</c> do (pinned by <c>Tests/Fixtures/mcp/wire-macos.json</c>).
/// </summary>
/// <remarks>
/// Reading (<see cref="Parse"/>):
/// <list type="bullet">
/// <item>A number is an <see cref="Int"/> when it is a plain integer within 64 bits, or has a fraction or exponent
/// but an integral value within 64 bits (<c>1.0</c>, <c>1e2</c>, even <c>1e-400</c>); otherwise a <see cref="Double"/>.
/// A number beyond <see cref="double.MaxValue"/> (<c>1e400</c>) is an error.</item>
/// <item>Trailing commas are allowed; of duplicate keys the first wins; keys that are canonically equal are one key.</item>
/// <item>A leading byte order mark is skipped. Unpaired surrogate escapes, raw control characters in strings,
/// <c>NaN</c>, leading zeros and anything after the value are errors.</item>
/// </list>
/// Writing (<see cref="ToJson"/>): <c>/</c> is escaped as <c>\/</c>, other control characters as <c>\u001b</c>;
/// a double prints as Swift prints it (decimal from 1e-4 to 2^53, else <c>1e+16</c>), without <c>.0</c>.
/// </remarks>
public abstract record JSONValue
{
    private const int MaxDepth = 512;

    private JSONValue()
    {
    }

    public sealed record Null : JSONValue
    {
        public static readonly Null Instance = new();
    }

    public sealed record Bool(bool Value) : JSONValue;

    public sealed record Int(long Value) : JSONValue;

    public sealed record Double(double Value) : JSONValue;

    public sealed record String(string Value) : JSONValue;

    public sealed record Array(ValueList<JSONValue> Items) : JSONValue;

    public sealed record Object(JSONObject Members) : JSONValue;

    public static implicit operator JSONValue(bool value) => new Bool(value);

    public static implicit operator JSONValue(long value) => new Int(value);

    public static implicit operator JSONValue(int value) => new Int(value);

    public static implicit operator JSONValue(double value) => new Double(value);

    /// <summary>A string, or <see cref="Null"/> for a null reference (Swift's <c>.map(.string) ?? .null</c>).</summary>
    public static implicit operator JSONValue(string? value) => value is null ? Null.Instance : new String(value);

    public static implicit operator JSONValue(JSONObject value) => new Object(value);

    public static implicit operator JSONValue(ValueList<JSONValue> value) => new Array(value);

    public string? StringValue => this is String s ? s.Value : null;

    /// <summary>
    /// An integer, or a double cut toward zero. A double outside 64 bits gives <c>null</c> (macOS would stop with a
    /// trap there).
    /// </summary>
    public long? IntValue => this switch
    {
        Int i => i.Value,
        Double d when d.Value >= -9.2233720368547758E18 && d.Value < 9.2233720368547758E18 => (long)d.Value,
        _ => null,
    };

    public double? DoubleValue => this switch
    {
        Double d => d.Value,
        Int i => i.Value,
        _ => null,
    };

    public bool? BoolValue => this is Bool b ? b.Value : null;

    public JSONObject? ObjectValue => this is Object o ? o.Members : null;

    public ValueList<JSONValue>? ArrayValue => this is Array a ? a.Items : null;

    /// <summary>The member <paramref name="key"/> of an object; null for a missing key or a value that is not an object.</summary>
    public JSONValue? this[string key] => ObjectValue?.GetValueOrDefault(key);

    // Reading

    /// <exception cref="FormatException">The bytes are not one JSON value as the macOS app reads it.</exception>
    public static JSONValue Parse(ReadOnlySpan<byte> utf8)
    {
        if (utf8.StartsWith("\uFEFF"u8)) utf8 = utf8[3..];
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = MaxDepth,
        });
        try
        {
            if (!reader.Read()) throw new FormatException("no JSON value");
            var value = Read(ref reader);
            if (reader.Read()) throw new FormatException("more than one JSON value");
            return value;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            throw new FormatException(e.Message, e);
        }
    }

    public static JSONValue Parse(string json) => Parse(Encoding.UTF8.GetBytes(json));

    public static bool TryParse(ReadOnlySpan<byte> utf8, out JSONValue value)
    {
        try
        {
            value = Parse(utf8);
            return true;
        }
        catch (FormatException)
        {
            value = Null.Instance;
            return false;
        }
    }

    private static JSONValue Read(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
            {
                var members = new JSONObject();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    var key = reader.GetString()!;
                    reader.Read();
                    members.TryAdd(key, Read(ref reader));
                }
                return new Object(members);
            }
            case JsonTokenType.StartArray:
            {
                List<JSONValue> items = [];
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) items.Add(Read(ref reader));
                return new Array(ValueList<JSONValue>.From(items));
            }
            case JsonTokenType.String:
                return new String(reader.GetString()!);
            case JsonTokenType.Number:
                return Number(reader.ValueSpan);
            case JsonTokenType.True:
                return new Bool(true);
            case JsonTokenType.False:
                return new Bool(false);
            case JsonTokenType.Null:
                return Null.Instance;
            default:
                throw new FormatException($"unexpected {reader.TokenType}");
        }
    }

    /// <summary>A JSON number literal as Swift's <c>JSONDecoder</c> decodes it into <c>JSONValue</c>.</summary>
    private static JSONValue Number(ReadOnlySpan<byte> literal)
    {
        var plainInteger = literal.IndexOfAny(".eE"u8) < 0;
        if (plainInteger && long.TryParse(literal, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
        {
            return new Int(integer);
        }
        var value = double.Parse(literal, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (!double.IsFinite(value)) throw new FormatException("number out of range");
        // Swift decodes Int64 from any literal whose value is integral (only a plain integer that overflows is not).
        if (!plainInteger && value == Math.Truncate(value) && value >= -9.2233720368547758E18 && value < 9.2233720368547758E18)
        {
            return new Int((long)value);
        }
        return new Double(value);
    }

    // Writing

    /// <summary>The compact JSON (<see cref="ToJson"/>).</summary>
    public sealed override string ToString() => ToJson();

    /// <summary>
    /// The JSON as Swift's <c>JSONEncoder</c> writes it: compact, or with <paramref name="pretty"/> as the router
    /// writes tool results (<c>.prettyPrinted</c>, <c>.sortedKeys</c>). Compact objects are sorted too (Swift's
    /// order differs on every run).
    /// </summary>
    public string ToJson(bool pretty = false)
    {
        var builder = new StringBuilder();
        Write(builder, this, pretty, 0);
        return builder.ToString();
    }

    private static void Write(StringBuilder builder, JSONValue value, bool pretty, int depth)
    {
        switch (value)
        {
            case Null:
                builder.Append("null");
                break;
            case Bool b:
                builder.Append(b.Value ? "true" : "false");
                break;
            case Int i:
                builder.Append(i.Value.ToString(CultureInfo.InvariantCulture));
                break;
            case Double d:
                builder.Append(FormatDouble(d.Value));
                break;
            case String s:
                WriteString(builder, s.Value);
                break;
            case Array a:
                WriteContainer(builder, '[', ']', a.Items.Count, a.Items.Select(item => (Key: (string?)null, Value: item)), pretty, depth);
                break;
            case Object o:
                WriteContainer(builder, '{', '}', o.Members.Count,
                    o.Members.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => (Key: (string?)pair.Key, pair.Value)), pretty, depth);
                break;
        }
    }

    private static void WriteContainer(
        StringBuilder builder, char open, char close, int count, IEnumerable<(string? Key, JSONValue Value)> entries, bool pretty, int depth)
    {
        builder.Append(open);
        if (!pretty)
        {
            var first = true;
            foreach (var (key, value) in entries)
            {
                if (!first) builder.Append(',');
                first = false;
                if (key is not null) WriteString(builder, key).Append(':');
                Write(builder, value, pretty: false, depth + 1);
            }
            builder.Append(close);
            return;
        }

        // Swift writes an empty container as an empty line between its brackets.
        builder.Append('\n');
        if (count == 0)
        {
            builder.Append('\n').Append(' ', depth * 2).Append(close);
            return;
        }
        var separator = false;
        foreach (var (key, value) in entries)
        {
            if (separator) builder.Append(",\n");
            separator = true;
            builder.Append(' ', (depth + 1) * 2);
            if (key is not null) WriteString(builder, key).Append(" : ");
            Write(builder, value, pretty: true, depth + 1);
        }
        builder.Append('\n').Append(' ', depth * 2).Append(close);
    }

    private static StringBuilder WriteString(StringBuilder builder, string text)
    {
        builder.Append('"');
        foreach (var c in text)
        {
            switch (c)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '/': builder.Append("\\/"); break;
                case '\b': builder.Append("\\b"); break;
                case '\f': builder.Append("\\f"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                case < ' ': builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); break;
                default: builder.Append(c); break;
            }
        }
        return builder.Append('"');
    }

    /// <summary>
    /// A double as Swift's <c>description</c> prints it, without a trailing <c>.0</c> (as <c>JSONEncoder</c> writes
    /// it): the shortest digits that read back the same, in decimal when 1e-4 ≤ |x| ≤ 2^53, else as
    /// <c>d.ddde±XX</c>.
    /// </summary>
    internal static string FormatDouble(double value)
    {
        if (value == 0) return double.IsNegative(value) ? "-0" : "0";
        var shortest = value.ToString("R", CultureInfo.InvariantCulture);
        var negative = shortest[0] == '-';
        if (negative) shortest = shortest[1..];
        var exponentAt = shortest.IndexOf('E');
        var mantissa = exponentAt < 0 ? shortest : shortest[..exponentAt];
        var exponent = exponentAt < 0 ? 0 : int.Parse(shortest.AsSpan(exponentAt + 1), CultureInfo.InvariantCulture);
        var dot = mantissa.IndexOf('.');
        var digits = dot < 0 ? mantissa : mantissa.Remove(dot, 1);
        // The value is 0.<digits> × 10^point.
        var point = (dot < 0 ? mantissa.Length : dot) + exponent;
        var leadingZeros = digits.Length - digits.TrimStart('0').Length;
        digits = digits[leadingZeros..].TrimEnd('0');
        point -= leadingZeros;

        string body;
        var magnitude = Math.Abs(value);
        if (magnitude >= 1e-4 && magnitude <= 9007199254740992.0)
        {
            if (point <= 0) body = "0." + new string('0', -point) + digits;
            else if (point >= digits.Length) body = digits + new string('0', point - digits.Length);
            else body = digits[..point] + "." + digits[point..];
        }
        else
        {
            var e = point - 1;
            body = digits[..1] + (digits.Length > 1 ? "." + digits[1..] : "") + "e" + (e < 0 ? "-" : "+")
                + Math.Abs(e).ToString("00", CultureInfo.InvariantCulture);
        }
        return negative ? "-" + body : body;
    }
}

/// <summary>
/// The members of a JSON object: a Swift <c>[String: JSONValue]</c>, so keys that are canonically equal are one key,
/// and two objects are equal when their members are. Written in ordinal key order.
/// </summary>
public sealed class JSONObject : IReadOnlyDictionary<string, JSONValue>, IEquatable<JSONObject>
{
    private readonly Dictionary<string, JSONValue> _members = new(SwiftText.Canonical);

    public JSONObject()
    {
    }

    public JSONObject(IEnumerable<KeyValuePair<string, JSONValue>> members)
    {
        foreach (var (key, value) in members) _members[key] = value;
    }

    public int Count => _members.Count;

    public IEnumerable<string> Keys => _members.Keys;

    public IEnumerable<JSONValue> Values => _members.Values;

    /// <summary>Sets a member while the object is being built.</summary>
    public JSONValue this[string key]
    {
        get => _members[key];
        set => _members[key] = value;
    }

    /// <summary>Adds a member unless one with this key is there (the first of duplicate keys wins, as in Swift).</summary>
    public bool TryAdd(string key, JSONValue value) => _members.TryAdd(key, value);

    public void Add(string key, JSONValue value) => _members.Add(key, value);

    public bool Remove(string key) => _members.Remove(key);

    public bool ContainsKey(string key) => _members.ContainsKey(key);

    public bool TryGetValue(string key, out JSONValue value) => _members.TryGetValue(key, out value!);

    public IEnumerator<KeyValuePair<string, JSONValue>> GetEnumerator() => _members.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool Equals(JSONObject? other) =>
        other is not null && other.Count == Count
        && _members.All(pair => other._members.TryGetValue(pair.Key, out var value) && value.Equals(pair.Value));

    public override bool Equals(object? obj) => Equals(obj as JSONObject);

    public override int GetHashCode() => Count;

    public override string ToString() => new JSONValue.Object(this).ToJson();
}
