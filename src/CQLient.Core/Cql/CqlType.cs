namespace CQLient.Core.Cql;

/// <summary>A parsed CQL type. For a user-defined type, Name is the type's own name and IsUdt is true.</summary>
public sealed record CqlType(string Name)
{
    private static readonly HashSet<string> Primitives =
    [
        "ascii", "bigint", "blob", "boolean", "counter", "date", "decimal", "double", "duration", "float", "inet", "int",
        "smallint", "text", "time", "timestamp", "timeuuid", "tinyint", "uuid", "varchar", "varint"
    ];

    public static IReadOnlyList<string> PrimitiveNames { get; } = Primitives.Where(p => p != "varchar").Order().ToArray();

    public IReadOnlyList<CqlType> Args { get; init; } = [];
    /// <summary>Known only for UDT columns that came back in a query result.</summary>
    public IReadOnlyList<(string Name, CqlType Type)> Fields { get; init; } = [];
    public bool IsUdt { get; init; }
    public bool IsFrozen { get; init; }
    public int Dimensions { get; init; }

    public bool IsText => Name is "text" or "varchar" or "ascii" && !IsUdt;
    public bool IsCollection => !IsUdt && Name is "list" or "set" or "map";
    public bool IsStructured => IsUdt || Name is "list" or "set" or "map" or "tuple" or "vector";
    public bool IsNumeric => !IsUdt && Name is "bigint" or "counter" or "decimal" or "double" or "float" or "int"
        or "smallint" or "tinyint" or "varint";

    /// <summary>Whether this is the given user-defined type or contains it.</summary>
    public bool Uses(string userType) => (IsUdt && Name == userType) || Args.Any(a => a.Uses(userType));

    // Records compare list members by reference; types are equal when they read the same.
    public bool Equals(CqlType? other) => other is not null && IsUdt == other.IsUdt && ToString() == other.ToString() && Fields.SequenceEqual(other.Fields);
    public override int GetHashCode() => ToString().GetHashCode();

    public static CqlType Of(string primitive) => new(primitive);

    public override string ToString()
    {
        var body = IsUdt ? CqlName.Quote(Name)
            : Name == "vector" ? $"vector<{Args[0]}, {Dimensions}>"
            : Args.Count > 0 ? $"{Name}<{string.Join(", ", Args)}>"
            : Name;
        return IsFrozen ? $"frozen<{body}>" : body;
    }

    public static CqlType Parse(string text)
    {
        var tokens = CqlTokenizer.Tokenize(text).ToArray();
        var position = 0;
        var type = ParseOne(text, tokens, ref position);
        if (position != tokens.Length) throw Bad(text);
        return type;
    }

    private static CqlType ParseOne(string text, CqlToken[] tokens, ref int i)
    {
        if (i >= tokens.Length || tokens[i].Kind is not (CqlTokenKind.Word or CqlTokenKind.QuotedIdentifier)) throw Bad(text);
        var quoted = tokens[i].Kind == CqlTokenKind.QuotedIdentifier;
        var name = CqlName.Unquote(tokens[i++].Text(text));

        // A keyspace-qualified UDT: keep only the type name, since UDTs cannot cross keyspaces.
        if (i + 1 < tokens.Length && tokens[i].IsSymbol(text, '.'))
        {
            name = CqlName.Unquote(tokens[i + 1].Text(text));
            quoted = true;
            i += 2;
        }

        if (quoted || i >= tokens.Length || !tokens[i].IsSymbol(text, '<'))
            return new CqlType(name) { IsUdt = quoted || !Primitives.Contains(name) };

        var args = new List<CqlType>();
        var dimensions = 0;
        do
        {
            i++;
            if (name == "vector" && args.Count == 1)
            {
                if (i >= tokens.Length || !int.TryParse(tokens[i++].Text(text), out dimensions)) throw Bad(text);
            }
            else args.Add(ParseOne(text, tokens, ref i));
        } while (i < tokens.Length && tokens[i].IsSymbol(text, ','));
        if (i >= tokens.Length || !tokens[i++].IsSymbol(text, '>')) throw Bad(text);

        var expected = name switch { "frozen" or "list" or "set" or "vector" => 1, "map" => 2, "tuple" => args.Count, _ => -1 };
        if (args.Count != expected || (name == "vector" && dimensions < 1)) throw Bad(text);
        return name == "frozen" ? args[0] with { IsFrozen = true } : new CqlType(name) { Args = args, Dimensions = dimensions };
    }

    private static FormatException Bad(string text) => new($"'{text}' is not a valid CQL type.");
}
