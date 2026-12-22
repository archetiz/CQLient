using Cassandra;
using Cassandra.Serialization;
using CQLient.Core.Cql;

namespace CQLient.Core.Session;

/// <summary>Replaces driver decoders that fail, or return the wrong bytes, for data a general-purpose client must show.</summary>
internal static class DriverSerializers
{
    public static TypeSerializerDefinitions Create() => new TypeSerializerDefinitions()
        .Define(new Udt()).Define(new Lenient(ColumnTypeCode.Decimal)).Define(new Lenient(ColumnTypeCode.Timestamp));

    /// <summary>
    /// For UDTs without a registered .NET class the driver returns its whole shared network buffer. Return just the value's
    /// bytes, the type the driver expects inside collections, for <see cref="DriverValues.Normalize"/> to decode.
    /// </summary>
    private sealed class Udt : UdtSerializer
    {
        public override object Deserialize(ushort protocolVersion, byte[] buffer, int offset, int length, IColumnInfo typeInfo) =>
            buffer.AsSpan(offset, length).ToArray();
    }

    /// <summary>
    /// Values beyond .NET's decimal and date ranges come back in a raw form rather than failing the whole page. Inside
    /// collections the driver fixes element types in advance, so such extremes still fail there.
    /// </summary>
    private sealed class Lenient(ColumnTypeCode code) : TypeSerializer<object>
    {
        public override ColumnTypeCode CqlType => code;
        public override object Deserialize(ushort protocolVersion, byte[] buffer, int offset, int length, IColumnInfo typeInfo) =>
            DriverValues.Decode(buffer.AsSpan(offset, length), DriverValues.ToType(code, typeInfo))!;
        public override byte[] Serialize(ushort protocolVersion, object value) =>
            throw new NotSupportedException("CQLient sends values as CQL literals.");
    }
}
