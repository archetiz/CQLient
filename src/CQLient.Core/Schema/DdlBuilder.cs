using System.Globalization;
using System.Text;
using CQLient.Core.Cql;

namespace CQLient.Core.Schema;

public enum TabletMode { ServerDefault, Enabled, Disabled }

public static class DdlBuilder
{
    /// <param name="replication">Data centre to replication factor. Empty means SimpleStrategy with <paramref name="simpleFactor"/>.</param>
    public static string Keyspace(string name, IReadOnlyDictionary<string, int> replication, int simpleFactor,
        bool durableWrites, TabletMode tablets = TabletMode.ServerDefault, bool alter = false, bool ifNotExists = false)
    {
        RequireObjectName(name, "keyspace");
        var options = replication.Count == 0
            ? $"'class': 'SimpleStrategy', 'replication_factor': '{Positive(simpleFactor)}'"
            : "'class': 'NetworkTopologyStrategy', " + string.Join(", ", replication.Select(r => $"{CqlName.QuoteText(r.Key)}: '{Positive(r.Value)}'"));
        var text = new StringBuilder(alter ? "ALTER KEYSPACE " : ifNotExists ? "CREATE KEYSPACE IF NOT EXISTS " : "CREATE KEYSPACE ")
            .Append(CqlName.Quote(name))
            .Append("\nWITH replication = {").Append(options).Append('}')
            .Append("\nAND durable_writes = ").Append(durableWrites ? "true" : "false");
        if (!alter && tablets != TabletMode.ServerDefault)
            text.Append("\nAND tablets = {'enabled': ").Append(tablets == TabletMode.Enabled ? "true" : "false").Append('}');
        return text.Append(';').ToString();

        static int Positive(int factor) => factor >= 0 ? factor : throw new FormatException("Replication factor cannot be negative.");
    }

    public static string CreateTable(TableInfo table, bool ifNotExists = false)
    {
        RequireObjectName(table.Name, "table");
        foreach (var c in table.Columns) RequireName(c.Name, "column");
        if (table.Columns.GroupBy(c => c.Name).FirstOrDefault(g => g.Count() > 1) is { } dup)
            throw new FormatException($"Column '{dup.Key}' is defined twice.");
        if (!table.PartitionKey.Any()) throw new FormatException("Choose at least one partition key column.");
        if (table.Columns.Any(c => c.Kind == ColumnKind.Static) && !table.ClusteringKey.Any())
            throw new FormatException("Static columns need at least one clustering column.");
        if (table.IsCounter && table.Columns.Any(c => !c.IsKey && c.Type.Name != "counter"))
            throw new FormatException("A counter table can only have counter columns besides its key.");
        foreach (var c in table.KeyColumns)
            if (!CanBeKey(c.Type))
                throw new FormatException($"Key column '{c.Name}' cannot be {c.Type}. Collections and user types in a key must be frozen<…>.");

        var text = new StringBuilder("CREATE TABLE ").Append(ifNotExists ? "IF NOT EXISTS " : "").Append(table.QualifiedName).Append(" (\n");
        foreach (var c in table.Columns)
            text.Append("    ").Append(CqlName.Quote(c.Name)).Append(' ').Append(c.Type).Append(c.Kind == ColumnKind.Static ? " static" : "").Append(",\n");
        text.Append("    PRIMARY KEY (").Append(KeyClause(table)).Append(")\n)");

        var with = new List<string>();
        if (OrderClause(table) is { } order) with.Add(order);
        if (table.Comment.Length > 0) with.Add("comment = " + CqlName.QuoteText(table.Comment));
        if (table.DefaultTtl > 0) with.Add("default_time_to_live = " + table.DefaultTtl);
        with.AddRange(Changes(TableOptions.Empty, table.Options));
        if (with.Count > 0) text.Append(" WITH ").Append(string.Join("\n    AND ", with));
        return text.Append(';').ToString();
    }

    public static bool CanBeKey(CqlType type) =>
        type.Name is not ("counter" or "duration") && (!type.IsStructured || type.IsFrozen || type.Name is "tuple" or "vector");

    /// <param name="columns">The view's columns with their role in the view; key columns apply in the order listed.</param>
    public static string CreateView(TableInfo table, string name, IReadOnlyList<ColumnInfo> columns)
    {
        RequireObjectName(name, "view");
        if (table.IsCounter) throw new FormatException("Counter tables cannot have materialized views.");
        var view = new TableInfo(table.Keyspace, name, columns) { BaseTable = table.Name };
        if (!view.PartitionKey.Any()) throw new FormatException("Choose at least one partition key column.");
        if (table.KeyColumns.FirstOrDefault(k => view.Column(k.Name) is not { IsKey: true }) is { } missing)
            throw new FormatException($"'{missing.Name}' is in the table's primary key, so it must be in the view's key too.");
        var added = view.KeyColumns.Where(c => table.Column(c.Name) is not { IsKey: true }).ToArray();
        if (added.Length > 1)
            throw new FormatException($"Only one column outside the table's primary key can be in the view's key, not {string.Join(" and ", added.Select(c => $"'{c.Name}'"))}.");
        if (columns.FirstOrDefault(c => table.Column(c.Name)?.Kind == ColumnKind.Static) is { } fixedColumn)
            throw new FormatException($"Static column '{fixedColumn.Name}' cannot be in a view.");
        if (view.KeyColumns.FirstOrDefault(c => !CanBeKey(c.Type)) is { } bad)
            throw new FormatException($"Key column '{bad.Name}' cannot be {bad.Type}.");
        return Describe(view with { WhereClause = string.Join(" AND ", view.KeyColumns.Select(c => $"{CqlName.Quote(c.Name)} IS NOT NULL")) });
    }

    /// <returns>Null when every clustering column has the default order.</returns>
    private static string? OrderClause(TableInfo table) => !table.ClusteringKey.Any(c => c.Descending) ? null
        : "CLUSTERING ORDER BY (" + string.Join(", ", table.ClusteringKey.Select(c => $"{CqlName.Quote(c.Name)} {(c.Descending ? "DESC" : "ASC")}")) + ")";

    private static string KeyClause(TableInfo table)
    {
        var partition = table.PartitionKey.Select(c => CqlName.Quote(c.Name)).ToArray();
        var head = partition.Length == 1 ? partition[0] : $"({string.Join(", ", partition)})";
        return string.Join(", ", new[] { head }.Concat(table.ClusteringKey.Select(c => CqlName.Quote(c.Name))));
    }

    public static string AddColumn(TableInfo table, string column, CqlType type, bool isStatic)
    {
        RequireName(column, "column");
        if (table.Column(column) is not null) throw new FormatException($"Column '{column}' already exists.");
        return $"ALTER TABLE {table.QualifiedName} ADD {CqlName.Quote(column)} {type}{(isStatic ? " static" : "")};";
    }

    public static string DropColumn(TableInfo table, string column) => $"ALTER TABLE {table.QualifiedName} DROP {CqlName.Quote(column)};";

    public static string RenameColumn(TableInfo table, string from, string to)
    {
        RequireName(to, "column");
        return $"ALTER TABLE {table.QualifiedName} RENAME {CqlName.Quote(from)} TO {CqlName.Quote(to)};";
    }

    /// <summary>Sets only what differs. A view's TTL is ignored: its rows expire with those of their table.</summary>
    public static string AlterOptions(TableInfo table, TableInfo changed)
    {
        var with = new List<string>();
        if (changed.Comment != table.Comment) with.Add("comment = " + CqlName.QuoteText(changed.Comment));
        if (changed.DefaultTtl != table.DefaultTtl && !table.IsView) with.Add("default_time_to_live = " + changed.DefaultTtl);
        with.AddRange(Changes(table.Options, changed.Options));
        if (with.Count == 0) throw new FormatException("Nothing has been changed yet.");
        return $"ALTER {(table.IsView ? "MATERIALIZED VIEW" : "TABLE")} {table.QualifiedName} WITH {string.Join("\n    AND ", with)};";
    }

    /// <summary>The server replaces each map as a whole, so a changed one is written in full. An empty one cannot be written and means no change.</summary>
    private static IEnumerable<string> Changes(TableOptions from, TableOptions to)
    {
        foreach (var (name, old, map) in new[] { ("compaction", from.Compaction, to.Compaction), ("compression", from.Compression, to.Compression), ("caching", from.Caching, to.Caching) })
            if (map.Count > 0 && (map.Count != old.Count || map.Any(o => old.GetValueOrDefault(o.Key) != o.Value)))
                yield return $"{name} = {{{string.Join(", ", map.Select(o => $"{CqlName.QuoteText(o.Key)}: {CqlName.QuoteText(o.Value)}"))}}}";
        if (to.GcGraceSeconds is { } grace && grace != from.GcGraceSeconds) yield return "gc_grace_seconds = " + grace;
        if (to.BloomFilterChance is { } chance && chance != from.BloomFilterChance) yield return "bloom_filter_fp_chance = " + chance.ToString(CultureInfo.InvariantCulture);
    }

    /// <param name="target">Empty for a plain index, or KEYS, VALUES, ENTRIES or FULL for collections.</param>
    public static string CreateIndex(TableInfo table, string name, string column, string target,
        IndexType type = IndexType.Standard, IReadOnlyDictionary<string, string>? options = null)
    {
        var on = target.Length > 0 ? $"{target}({CqlName.Quote(column)})" : CqlName.Quote(column);
        var kind = type switch { IndexType.Sai => "\n    USING 'sai'", IndexType.Vector => "\n    USING 'vector_index'", _ => "" };
        var with = options is not { Count: > 0 } ? "" : $"\n    WITH OPTIONS = {{{string.Join(", ", options.Select(o => $"{CqlName.QuoteText(o.Key)}: {CqlName.QuoteText(o.Value)}"))}}}";
        return $"CREATE {(type == IndexType.Vector ? "CUSTOM " : "")}INDEX {(name.Length > 0 ? CqlName.Quote(name) + " " : "")}ON {table.QualifiedName} ({on}){kind}{with};";
    }

    public static string CreateType(TypeInfo type)
    {
        RequireName(type.Name, "type");
        if (type.Fields.Count == 0) throw new FormatException("Add at least one field.");
        foreach (var f in type.Fields) RequireName(f.Name, "field");
        return $"CREATE TYPE {CqlName.Quote(type.Keyspace, type.Name)} (\n"
            + string.Join(",\n", type.Fields.Select(f => $"    {CqlName.Quote(f.Name)} {f.Type}")) + "\n);";
    }

    public static string AddField(TypeInfo type, string field, CqlType fieldType)
    {
        RequireNewField(type, field);
        return $"ALTER TYPE {CqlName.Quote(type.Keyspace, type.Name)} ADD {CqlName.Quote(field)} {fieldType};";
    }

    public static string RenameField(TypeInfo type, string from, string to)
    {
        RequireNewField(type, to);
        return $"ALTER TYPE {CqlName.Quote(type.Keyspace, type.Name)} RENAME {CqlName.Quote(from)} TO {CqlName.Quote(to)};";
    }

    private static void RequireNewField(TypeInfo type, string name)
    {
        RequireName(name, "field");
        if (type.Fields.Any(f => f.Name == name)) throw new FormatException($"Field '{name}' already exists.");
    }

    public static string Drop(string kind, string keyspace, string? name = null) =>
        $"DROP {kind} {(name is null ? CqlName.Quote(keyspace) : CqlName.Quote(keyspace, name))};";

    public static string CreateFunction(FunctionInfo f)
    {
        // Between dollars nothing needs escaping, as long as the body cannot end the quote itself.
        var body = f.Body.Contains("$$") || f.Body.StartsWith('$') || f.Body.EndsWith('$') ? CqlName.QuoteText(f.Body) : $"$${f.Body}$$";
        return $"CREATE FUNCTION {CqlName.Quote(f.Keyspace, f.Name)}({string.Join(", ", f.Arguments.Select(a => $"{CqlName.Quote(a.Name)} {FunctionInfo.Plain(a.Type)}"))})\n"
            + $"    {(f.CalledOnNull ? "CALLED" : "RETURNS NULL")} ON NULL INPUT\n    RETURNS {FunctionInfo.Plain(f.ReturnType)}\n    LANGUAGE {f.Language}\n    AS {body};";
    }

    public static string CreateAggregate(AggregateInfo a) =>
        $"CREATE AGGREGATE {CqlName.Quote(a.Keyspace, a.Name)}({string.Join(", ", a.Arguments.Select(FunctionInfo.Plain))})\n"
        + $"    SFUNC {CqlName.Quote(a.StateFunction)}\n    STYPE {FunctionInfo.Plain(a.StateType)}"
        + (a.ReduceFunction is null ? "" : $"\n    REDUCEFUNC {CqlName.Quote(a.ReduceFunction)}")
        + (a.FinalFunction is null ? "" : $"\n    FINALFUNC {CqlName.Quote(a.FinalFunction)}")
        + (a.InitialState is null ? "" : $"\n    INITCOND {a.InitialState}") + ";";

    // The types are always given, because the server refuses a bare name that several share.
    public static string DropFunction(FunctionInfo f) => $"DROP FUNCTION {CqlName.Quote(f.Keyspace)}.{FunctionInfo.SignatureOf(CqlName.Quote(f.Name), f.Arguments.Select(a => a.Type))};";
    public static string DropAggregate(AggregateInfo a) => $"DROP AGGREGATE {CqlName.Quote(a.Keyspace)}.{FunctionInfo.SignatureOf(CqlName.Quote(a.Name), a.Arguments)};";

    public static string Truncate(TableInfo table) => $"TRUNCATE {table.QualifiedName};";

    /// <summary>Best-effort DDL for servers without DESCRIBE support.</summary>
    public static string Describe(TableInfo t) => !t.IsView ? CreateTable(t with { Options = TableOptions.Empty })
        : $"CREATE MATERIALIZED VIEW {t.QualifiedName} AS\n    SELECT {string.Join(", ", t.Columns.Select(c => CqlName.Quote(c.Name)))}\n"
          + $"    FROM {CqlName.Quote(t.Keyspace, t.BaseTable!)}\n    WHERE {t.WhereClause}\n    PRIMARY KEY ({KeyClause(t)}){(OrderClause(t) is { } order ? "\n    WITH " + order : "")};";

    // Unlike columns, keyspaces and tables become directory names, so the server restricts them even when quoted.
    private static void RequireObjectName(string name, string what)
    {
        RequireName(name, what);
        if (name.Length > 48 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            throw new FormatException($"A {what} name can only use letters, digits and _, up to 48 characters.");
    }

    private static void RequireName(string name, string what)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new FormatException($"Enter a {what} name.");
    }
}
