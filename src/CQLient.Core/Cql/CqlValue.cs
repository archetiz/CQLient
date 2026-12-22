using System.Collections;
using System.Globalization;
using System.Net;
using System.Numerics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CQLient.Core.Cql;

// Uniform shapes for structured values, whatever classes the driver used.
/// <summary>A decimal too large or precise for System.Decimal, kept as its exact digits.</summary>
public sealed record CqlNumber(string Text);
public sealed record CqlSequence(IReadOnlyList<object?> Items);
public sealed record CqlTuple(IReadOnlyList<object?> Items);
public sealed record CqlMap(IReadOnlyList<KeyValuePair<object, object?>> Entries);
public sealed record CqlUdt(IReadOnlyList<KeyValuePair<string, object?>> Fields);

/// <summary>Conversions between values, CQL literals, display text and JSON.</summary>
public static partial class CqlValue
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>What a grid cell shows and edits: raw text for text columns, unquoted scalars, CQL literals for structures.</summary>
    public static string ToDisplay(object? value) => value is null ? "" : Scalar(value) ?? ToLiteral(value, null);

    /// <summary>Display text that <see cref="ParseInput"/> accepts back, e.g. sets in braces rather than brackets.</summary>
    public static string ToDisplay(object? value, CqlType type) =>
        value is not null && type.IsStructured ? ToLiteral(value, type) : ToDisplay(value);

    public static string ToLiteral(object? value, CqlType? type)
    {
        switch (value)
        {
            case null: return "null";
            case CqlSequence s:
                var set = type?.Name == "set";
                return (set ? "{" : "[") + string.Join(", ", s.Items.Select(v => ToLiteral(v, Arg(type, 0)))) + (set ? "}" : "]");
            case CqlTuple t:
                return "(" + string.Join(", ", t.Items.Select((v, i) => ToLiteral(v, Arg(type, i)))) + ")";
            case CqlMap m:
                return "{" + string.Join(", ", m.Entries.Select(e => $"{ToLiteral(e.Key, Arg(type, 0))}: {ToLiteral(e.Value, Arg(type, 1))}")) + "}";
            case CqlUdt u:
                return "{" + string.Join(", ", u.Fields.Select((f, i) =>
                    $"{CqlName.Quote(f.Key)}: {ToLiteral(f.Value, type?.Fields.ElementAtOrDefault(i).Type)}")) + "}";
        }
        var text = Scalar(value) ?? throw new NotSupportedException($"No CQL literal for {value.GetType().Name}.");
        return value is string or DateTimeOffset or Cassandra.LocalDate or Cassandra.LocalTime or IPAddress
            ? CqlName.QuoteText(text) : text;
    }

    private static CqlType? Arg(CqlType? type, int index) => type?.Args.ElementAtOrDefault(index);

    private static string? Scalar(object value) => value switch
    {
        string s => s,
        CqlNumber n => n.Text,
        bool b => b ? "true" : "false",
        double d => Floating(d, d.ToString("R", Inv)),
        float f => Floating(f, f.ToString("R", Inv)),
        byte[] bytes => "0x" + Convert.ToHexStringLower(bytes),
        DateTimeOffset ts => ts.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff'Z'", Inv),
        CqlSequence or CqlTuple or CqlMap or CqlUdt => null,
        Guid or IPAddress or Cassandra.TimeUuid or Cassandra.LocalDate or Cassandra.LocalTime or Cassandra.Duration => value.ToString(),
        IFormattable number => number.ToString(null, Inv),
        _ => value.ToString()
    };

    private static string Floating(double value, string text) =>
        double.IsNaN(value) ? "NaN" : double.IsPositiveInfinity(value) ? "Infinity" : double.IsNegativeInfinity(value) ? "-Infinity" : text;

    /// <summary>Turns what a user typed into a CQL literal for the column's type.</summary>
    /// <exception cref="FormatException">The text is not valid for the type.</exception>
    public static string ParseInput(string input, CqlType type)
    {
        if (type.IsText)
        {
            if (type.Name == "ascii" && !Ascii.IsValid(input)) throw Bad("only ASCII characters");
            return CqlName.QuoteText(input);
        }

        var text = input.Trim();
        if (type.IsStructured)
        {
            var open = type.IsUdt ? "{" : type.Name switch { "list" or "vector" => "[", "tuple" => "(", _ => "{" };
            if (!text.StartsWith(open, StringComparison.Ordinal) || !CqlScript.IsSingleBracketed(text))
                throw Bad($"a CQL literal in {open} … {(open == "{" ? "}" : open == "[" ? "]" : ")")}");
            return text;
        }

        switch (type.Name)
        {
            case "tinyint": return Integer(text, sbyte.MinValue, sbyte.MaxValue);
            case "smallint": return Integer(text, short.MinValue, short.MaxValue);
            case "int": return Integer(text, int.MinValue, int.MaxValue);
            case "bigint" or "counter": return Integer(text, long.MinValue, long.MaxValue);
            case "varint": return Integer(text, null, null);
            case "decimal": return NumberPattern().IsMatch(text) ? text : throw Bad("a decimal number");
            case "float" or "double":
                if (text is "NaN" or "Infinity" or "-Infinity" || NumberPattern().IsMatch(text)) return text;
                throw Bad("a number, NaN or Infinity");
            case "boolean": return bool.TryParse(text, out var b) ? (b ? "true" : "false") : throw Bad("true or false");
            case "uuid" or "timeuuid":
                var function = type.Name == "uuid" ? "uuid()" : "now()";
                if (text.Equals(function, StringComparison.OrdinalIgnoreCase)) return function;
                return Guid.TryParseExact(text, "D", out var id) ? id.ToString() : throw Bad($"a UUID or {function}");
            case "blob": return BlobPattern().IsMatch(text) ? text : throw Bad("hex bytes such as 0x0aff");
            case "timestamp":
                if (long.TryParse(text, NumberStyles.AllowLeadingSign, Inv, out _)) return text;
                return DateTimeOffset.TryParse(text, Inv, DateTimeStyles.AssumeUniversal, out var ts)
                    ? ToLiteral(ts, type) : throw Bad("a timestamp such as 2025-01-31 12:00:00Z");
            case "date": return DatePattern().IsMatch(text) ? $"'{text}'" : throw Bad("a date such as 2025-01-31");
            case "time": return TimePattern().IsMatch(text) ? $"'{text}'" : throw Bad("a time such as 12:30:00.000");
            case "duration": return text.Length > 0 && DurationPattern().IsMatch(text) ? text : throw Bad("a duration such as 1h30m");
            case "inet":
                return text.IndexOfAny(['.', ':']) >= 0 && IPAddress.TryParse(text, out var ip) ? $"'{ip}'" : throw Bad("an IP address");
            default: throw new FormatException($"Editing {type} values is not supported.");
        }

        static string Integer(string text, BigInteger? min, BigInteger? max) =>
            BigInteger.TryParse(text, NumberStyles.AllowLeadingSign, Inv, out var n) && !(n < min) && !(n > max)
                ? n.ToString(Inv) : throw Bad(min is null ? "a whole number" : $"a whole number from {min} to {max}");

        static FormatException Bad(string expected) => new($"Expected {expected}.");
    }

    [GeneratedRegex(@"^-?\d+(\.\d+)?([eE][+-]?\d+)?$")] private static partial Regex NumberPattern();
    [GeneratedRegex(@"^0[xX]([0-9a-fA-F]{2})*$")] private static partial Regex BlobPattern();
    [GeneratedRegex(@"^-?\d{4,}-\d{2}-\d{2}$")] private static partial Regex DatePattern();
    [GeneratedRegex(@"^\d{1,2}:\d{2}:\d{2}(\.\d{1,9})?$")] private static partial Regex TimePattern();
    [GeneratedRegex(@"^-?(\d+(y|mo|w|d|h|ms|us|µs|ns|m|s))+$", RegexOptions.IgnoreCase)] private static partial Regex DurationPattern();

    public static readonly JsonWriterOptions JsonOptions = new() { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static void WriteJson(Utf8JsonWriter json, object? value)
    {
        switch (value)
        {
            case null: json.WriteNullValue(); break;
            case bool b: json.WriteBooleanValue(b); break;
            case sbyte or short or int or long: json.WriteNumberValue(Convert.ToInt64(value, Inv)); break;
            case decimal m: json.WriteNumberValue(m); break;
            case BigInteger n: json.WriteRawValue(n.ToString(Inv)); break;
            case CqlNumber n: json.WriteRawValue(n.Text); break;
            case double d when double.IsFinite(d): json.WriteNumberValue(d); break;
            case float f when float.IsFinite(f): json.WriteNumberValue(f); break;
            case CqlSequence s: WriteArray(json, s.Items); break;
            case CqlTuple t: WriteArray(json, t.Items); break;
            case CqlMap m:
                json.WriteStartObject();
                foreach (var (k, v) in m.Entries) { json.WritePropertyName(ToDisplay(k)); WriteJson(json, v); }
                json.WriteEndObject();
                break;
            case CqlUdt u:
                json.WriteStartObject();
                foreach (var (k, v) in u.Fields) { json.WritePropertyName(k); WriteJson(json, v); }
                json.WriteEndObject();
                break;
            default: json.WriteStringValue(ToDisplay(value)); break;
        }

        static void WriteArray(Utf8JsonWriter json, IEnumerable items)
        {
            json.WriteStartArray();
            foreach (var item in items) WriteJson(json, item);
            json.WriteEndArray();
        }
    }

    /// <summary>Multi-line text for the value viewer: indented JSON for structures and JSON text, a hex dump for blobs.</summary>
    public static string ToDetail(object? value)
    {
        switch (value)
        {
            case null: return "null";
            case byte[] bytes: return HexDump(bytes);
            case CqlSequence or CqlTuple or CqlMap or CqlUdt:
                using (var stream = new MemoryStream())
                {
                    using (var json = new Utf8JsonWriter(stream, JsonOptions)) WriteJson(json, value);
                    return Encoding.UTF8.GetString(stream.ToArray());
                }
            case string s when s.TrimStart() is ['{' or '[', ..]:
                try
                {
                    using var document = JsonDocument.Parse(s);
                    using var stream = new MemoryStream();
                    using (var json = new Utf8JsonWriter(stream, JsonOptions)) document.WriteTo(json);
                    return Encoding.UTF8.GetString(stream.ToArray());
                }
                catch (JsonException) { return s; }
            default: return ToDisplay(value);
        }
    }

    private static string HexDump(byte[] bytes)
    {
        const int limit = 64 * 1024;
        var text = new StringBuilder($"{bytes.Length:N0} bytes\n\n");
        for (var offset = 0; offset < Math.Min(bytes.Length, limit); offset += 16)
        {
            var line = bytes.AsSpan(offset, Math.Min(16, bytes.Length - offset)).ToArray();
            text.Append(offset.ToString("x8")).Append("  ")
                .Append(string.Join(' ', line.Select(b => b.ToString("x2"))).PadRight(49))
                .Append(string.Concat(line.Select(b => b is >= 32 and < 127 ? (char)b : '.'))).Append('\n');
        }
        if (bytes.Length > limit) text.Append($"… first {limit:N0} bytes shown");
        return text.ToString();
    }
}
