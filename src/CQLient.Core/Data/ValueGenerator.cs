using System.Globalization;
using CQLient.Core.Cql;

namespace CQLient.Core.Data;

/// <summary>New key values, for types with enough room to make a clash with an existing row unlikely.</summary>
public static class ValueGenerator
{
    /// <summary>What the generator offers for a type, or null when it cannot help (e.g. tinyint, where clashes are certain).</summary>
    public static string? Describe(CqlType type) => type.IsUdt ? null : type.Name switch
    {
        "uuid" => "Generate a random UUID",
        "timeuuid" => "Generate a time-based UUID for now",
        "text" or "varchar" or "ascii" => "Generate a random UUID as text",
        "int" or "bigint" or "varint" => "Generate a random number",
        "timestamp" => "Use the current time",
        "date" => "Use today's date (UTC)",
        _ => null
    };

    /// <summary>Text as a user would type it into a cell.</summary>
    public static string Generate(CqlType type) => type.Name switch
    {
        "uuid" or "text" or "varchar" or "ascii" => Guid.NewGuid().ToString(),
        "timeuuid" => Cassandra.TimeUuid.NewId().ToString(),
        "int" => Random.Shared.Next(1, int.MaxValue).ToString(CultureInfo.InvariantCulture),
        "bigint" or "varint" => Random.Shared.NextInt64(1, long.MaxValue).ToString(CultureInfo.InvariantCulture),
        "timestamp" => CqlValue.ToDisplay(DateTimeOffset.UtcNow),
        "date" => DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        _ => throw new NotSupportedException($"Cannot generate a {type}.")
    };
}
