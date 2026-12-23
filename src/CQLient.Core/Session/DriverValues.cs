using System.Buffers.Binary;
using System.Collections;
using System.Net;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using Cassandra;
using CQLient.Core.Cql;

namespace CQLient.Core.Session;

/// <summary>Maps driver types and values onto CQLient's own.</summary>
internal static class DriverValues
{
    public static CqlType ToType(ColumnTypeCode code, IColumnInfo? info) => (code, info) switch
    {
        (_, ListColumnInfo l) => new("list") { Args = [ToType(l.ValueTypeCode, l.ValueTypeInfo)] },
        (_, SetColumnInfo s) => new("set") { Args = [ToType(s.KeyTypeCode, s.KeyTypeInfo)] },
        (_, MapColumnInfo m) => new("map") { Args = [ToType(m.KeyTypeCode, m.KeyTypeInfo), ToType(m.ValueTypeCode, m.ValueTypeInfo)] },
        (_, VectorColumnInfo v) => new("vector") { Args = [ToType(v.ValueTypeCode, v.ValueTypeInfo)], Dimensions = v.Dimensions ?? 0 },
        (_, TupleColumnInfo t) => new("tuple") { Args = t.Elements.Select(e => ToType(e.TypeCode, e.TypeInfo)).ToArray() },
        (_, UdtColumnInfo u) => new(u.Name.Split('.')[^1])
            { IsUdt = true, Fields = u.Fields.Select(f => (f.Name, ToType(f.TypeCode, f.TypeInfo))).ToArray() },
        // How Cassandra describes a duration inside another type.
        (_, CustomColumnInfo { CustomTypeName: "org.apache.cassandra.db.marshal.DurationType" }) => new("duration"),
        (_, CustomColumnInfo c) => new(c.CustomTypeName ?? "custom"),
        (ColumnTypeCode.Varchar, _) => new("text"),
        _ => new(code.ToString().ToLowerInvariant())
    };

    public static object? Normalize(object? value, CqlType type)
    {
        if (value is null) return null;
        if (type.IsUdt) return Decode((byte[])value, type);
        switch (type.Name)
        {
            case "list" or "set" or "vector":
                return new CqlSequence(((IEnumerable)value).Cast<object?>().Select(v => Normalize(v, type.Args[0])).ToArray());
            case "map":
                var map = new List<KeyValuePair<object, object?>>();
                foreach (DictionaryEntry e in (IDictionary)value) // only this enumerator yields DictionaryEntry
                    map.Add(new(Normalize(e.Key, type.Args[0])!, Normalize(e.Value, type.Args[1])));
                return new CqlMap(map);
            case "tuple" when value is ITuple t:
                return new CqlTuple(Enumerable.Range(0, t.Length).Select(i => Normalize(t[i], type.Args[i])).ToArray());
            default: return value;
        }
    }

    /// <summary>Decodes one value in the CQL native protocol's binary format.</summary>
    internal static object? Decode(ReadOnlySpan<byte> b, CqlType type)
    {
        if (type.IsUdt)
        {
            var fields = new List<KeyValuePair<string, object?>>();
            foreach (var (name, fieldType) in type.Fields)
                fields.Add(new(name, b.IsEmpty ? null : ReadElement(ref b, fieldType))); // fields added after the write are absent
            return new CqlUdt(fields);
        }
        switch (type.Name)
        {
            case "text" or "varchar" or "ascii": return Encoding.UTF8.GetString(b);
            case "blob": return b.ToArray();
        }
        if (b.IsEmpty) return null;
        switch (type.Name)
        {
            case "boolean": return b[0] != 0;
            case "tinyint": return (sbyte)b[0];
            case "smallint": return BinaryPrimitives.ReadInt16BigEndian(b);
            case "int": return BinaryPrimitives.ReadInt32BigEndian(b);
            case "bigint" or "counter": return BinaryPrimitives.ReadInt64BigEndian(b);
            case "float": return BinaryPrimitives.ReadSingleBigEndian(b);
            case "double": return BinaryPrimitives.ReadDoubleBigEndian(b);
            case "varint": return new BigInteger(b, isBigEndian: true);
            case "decimal": return DecodeDecimal(b);
            case "uuid" or "timeuuid": return new Guid(b, bigEndian: true);
            case "inet": return new IPAddress(b);
            case "timestamp":
                // Out-of-range values are common when microseconds were stored by mistake; the plain number is a valid literal.
                var ms = BinaryPrimitives.ReadInt64BigEndian(b);
                return ms is >= -62135596800000 and <= 253402300799999 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : ms;
            case "time": return new LocalTime(BinaryPrimitives.ReadInt64BigEndian(b));
            case "date":
                var raw = BinaryPrimitives.ReadUInt32BigEndian(b);
                var days = raw - (long)(1u << 31);
                if (days is < -719162 or > 2932896) return (long)raw; // outside years 1-9999; the number is a valid literal
                var day = DateTime.UnixEpoch.AddDays(days);
                return new LocalDate(day.Year, day.Month, day.Day);
            case "duration":
                return new Duration((int)ZigZag(ReadVInt(ref b)), (int)ZigZag(ReadVInt(ref b)), ZigZag(ReadVInt(ref b)));
            case "list" or "set":
                var items = new object?[ReadInt(ref b)];
                for (var i = 0; i < items.Length; i++) items[i] = ReadElement(ref b, type.Args[0]);
                return new CqlSequence(items);
            case "map":
                var entries = new KeyValuePair<object, object?>[ReadInt(ref b)];
                for (var i = 0; i < entries.Length; i++)
                    entries[i] = new(ReadElement(ref b, type.Args[0])!, ReadElement(ref b, type.Args[1]));
                return new CqlMap(entries);
            case "tuple":
                var parts = new object?[type.Args.Count];
                for (var i = 0; i < parts.Length && !b.IsEmpty; i++) parts[i] = ReadElement(ref b, type.Args[i]);
                return new CqlTuple(parts);
            case "vector":
                var vector = new object?[type.Dimensions];
                var size = FixedSize(type.Args[0]);
                for (var i = 0; i < vector.Length; i++)
                {
                    var length = size ?? (int)ReadVInt(ref b);
                    vector[i] = Decode(b[..length], type.Args[0]);
                    b = b[length..];
                }
                return new CqlSequence(vector);
            default: return b.ToArray();
        }
    }

    private static int? FixedSize(CqlType type) => type.Name switch
    {
        "boolean" => 1, "int" or "float" => 4, "bigint" or "double" or "timestamp" => 8, "uuid" or "timeuuid" => 16, _ => null
    };

    private static object DecodeDecimal(ReadOnlySpan<byte> b)
    {
        var scale = BinaryPrimitives.ReadInt32BigEndian(b);
        var unscaled = new BigInteger(b[4..], isBigEndian: true);
        // Outside System.Decimal's range, keep the exact digits rather than lose digits.
        if (scale is >= 0 and <= 28 && BigInteger.Abs(unscaled) < BigInteger.One << 96)
        {
            var bits = decimal.GetBits((decimal)BigInteger.Abs(unscaled));
            return new decimal(bits[0], bits[1], bits[2], unscaled.Sign < 0, (byte)scale);
        }
        return new CqlNumber($"{unscaled}E{-(long)scale}");
    }

    private static object? ReadElement(ref ReadOnlySpan<byte> b, CqlType type)
    {
        var length = ReadInt(ref b);
        if (length < 0) return null;
        var value = Decode(b[..length], type);
        b = b[length..];
        return value;
    }

    private static int ReadInt(ref ReadOnlySpan<byte> b)
    {
        var value = BinaryPrimitives.ReadInt32BigEndian(b);
        b = b[4..];
        return value;
    }

    private static ulong ReadVInt(ref ReadOnlySpan<byte> b)
    {
        var first = b[0];
        var extra = BitOperations.LeadingZeroCount((uint)(byte)~first) - 24; // number of leading one bits
        var value = extra >= 8 ? 0UL : (ulong)(first & (0xFF >> extra));
        for (var i = 1; i <= extra; i++) value = (value << 8) | b[i];
        b = b[(extra + 1)..];
        return value;
    }

    private static long ZigZag(ulong n) => (long)(n >> 1) ^ -(long)(n & 1);
}
