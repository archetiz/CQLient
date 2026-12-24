using System.Text;
using CQLient.Core.Charts;
using CQLient.Core.Cql;
using CQLient.Core.Data;
using CQLient.Core.Export;
using CQLient.Core.Schema;
using CQLient.Core.Session;
using CQLient.Core.Storage;

namespace CQLient.Core.Tests;

public class DataTests
{
    private static ColumnInfo Col(string name, string type, ColumnKind kind, bool desc = false) => new(name, CqlType.Parse(type), kind, 0, desc);

    private static readonly TableInfo Table = new("ks", "Events",
    [
        Col("pk", "int", ColumnKind.PartitionKey), Col("c1", "int", ColumnKind.Clustering, true), Col("c2", "int", ColumnKind.Clustering),
        Col("st", "text", ColumnKind.Static), Col("v", "text", ColumnKind.Regular), Col("tags", "set<text>", ColumnKind.Regular)
    ]) { Indexes = [new("ks", "Events", "v_idx", "v", "COMPOSITES")] };

    private static readonly Dictionary<string, string?> Key = new() { ["pk"] = "1", ["c1"] = "2", ["c2"] = "3" };

    [Fact]
    public void Update_splits_static_from_regular_changes()
    {
        var statements = MutationBuilder.Update(Table, Key, new Dictionary<string, string?> { ["v"] = null, ["st"] = "'x'" });
        Assert.Equal(["UPDATE ks.\"Events\" SET st = 'x' WHERE pk = 1;", "UPDATE ks.\"Events\" SET v = null WHERE pk = 1 AND c1 = 2 AND c2 = 3;"], statements);

        // With a condition they stay together, so that it checks the row.
        string Guarded(Dictionary<string, string?> changes) => Assert.Single(MutationBuilder.Update(Table, Key, changes, ifExists: true));
        Assert.Equal("UPDATE ks.\"Events\" SET st = 'x', v = null WHERE pk = 1 AND c1 = 2 AND c2 = 3 IF EXISTS;", Guarded(new() { ["v"] = null, ["st"] = "'x'" }));
        Assert.Equal("UPDATE ks.\"Events\" SET st = 'x' WHERE pk = 1 IF EXISTS;", Guarded(new() { ["st"] = "'x'" }));
    }

    [Fact]
    public void Writes_demand_a_complete_key_and_never_change_it()
    {
        var partial = new Dictionary<string, string?> { ["pk"] = "1" };
        Assert.Throws<FormatException>(() => MutationBuilder.Delete(Table, partial));
        Assert.Throws<FormatException>(() => MutationBuilder.Insert(Table, new Dictionary<string, string?>(partial) { ["v"] = "'x'" }));
        Assert.Throws<FormatException>(() => MutationBuilder.Update(Table, Key, new Dictionary<string, string?> { ["c1"] = "9" }));
        Assert.Equal("INSERT INTO ks.\"Events\" (pk, st) VALUES (1, 'x');", MutationBuilder.Insert(Table, new Dictionary<string, string?>(partial) { ["st"] = "'x'" }));
    }

    [Fact]
    public void Insert_omits_nulls() => Assert.Equal("INSERT INTO ks.\"Events\" (pk, c1, c2) VALUES (1, 2, 3) IF NOT EXISTS;",
        MutationBuilder.Insert(Table, new Dictionary<string, string?>(Key) { ["v"] = null }, ifNotExists: true));

    [Theory]
    [InlineData("a>1", false)]
    [InlineData("a>1,b<1", false)]
    [InlineData("a=1,x=1", true)]
    [InlineData("aIN1", true)]
    [InlineData("t=q", false)]
    [InlineData("t>q", true)]
    [InlineData("pk=1,a=1", true)] // pk is only half of the partition key
    [InlineData("pk=1,p2=1,a>1,b=1", false)]
    [InlineData("pk=1,p2=1,a>1,x=1", true)]
    [InlineData("pk=1,p2=1,c1>1,a>1", false)]
    [InlineData("pk=1,p2=1,c2=1,a>1", true)]
    [InlineData("e=[1]", true)]
    public void Storage_attached_indexes_work_together(string spec, bool filtering)
    {
        IndexInfo Sai(string column) => new("ks", "s", column + "_i", column, "CUSTOM") { Options = new Dictionary<string, string> { ["class_name"] = "sai" } };
        var table = new TableInfo("ks", "s", [Col("pk", "int", ColumnKind.PartitionKey), Col("p2", "int", ColumnKind.PartitionKey), Col("c1", "int", ColumnKind.Clustering), Col("c2", "int", ColumnKind.Clustering),
            Col("a", "int", ColumnKind.Regular), Col("b", "int", ColumnKind.Regular), Col("t", "text", ColumnKind.Regular), Col("x", "int", ColumnKind.Regular), Col("e", "vector<float, 1>", ColumnKind.Regular)])
            { Indexes = [Sai("a"), Sai("b"), Sai("t"), Sai("e")] };
        var filters = spec.Split(',').Select(f => System.Text.RegularExpressions.Regex.Match(f, @"^([a-z]+\d?)(=|>|<|IN)(.+)$").Groups)
            .Select(g => new Filter(table.Column(g[1].Value)!, g[2].Value, g[3].Value)).ToArray();
        Assert.Equal(filtering, SelectBuilder.NeedsFiltering(table, filters));

        // Nearest neighbours can be sought among whatever the indexes find, and nothing else.
        Filter near = new(table.Column("e")!, Filter.Nearest, "[1]");
        Assert.Equal(filtering, SelectBuilder.NearestBlocker(table, [.. filters, near]) is not null);
        Assert.Contains("Only one", SelectBuilder.NearestBlocker(table, [near, near]));
        Assert.Contains("needs a vector index", SelectBuilder.NearestBlocker(table with { Indexes = [Sai("a")] }, [near]));
        Assert.Equal("SELECT * FROM ks.s WHERE a = 1 ORDER BY e ANN OF [1]", SelectBuilder.Select(table, [near, new(table.Column("a")!, "=", "1")]));
        Assert.Equal("SELECT * FROM ks.s ORDER BY e ANN OF [1] LIMIT 5", SelectText.WithLimit(SelectBuilder.Select(table, [near]), 5));
    }

    // What ScyllaDB 2026.4 answered: null when it refuses the search, else whether it wants ALLOW FILTERING.
    [Theory]
    [InlineData("e", "", false)]
    [InlineData("e", "p=1", true)]
    [InlineData("e", "c>0", true)]
    [InlineData("e", "cIN1", true)]
    [InlineData("e", "k=1", null)]
    [InlineData("e", "p=1,k=1", null)]
    [InlineData("""{"tc":"e","fc":["k"]}""", "", false)]
    [InlineData("""{"tc":"e","fc":["k"]}""", "k>0", true)]
    [InlineData("""{"tc":"e","fc":["k"]}""", "k=1,c=1", true)]
    [InlineData("""{"tc":"e","fc":["k"]}""", "x=1", null)]
    [InlineData("""{"tc":"e","pk":["p"]}""", "", null)]
    [InlineData("""{"tc":"e","pk":["p"]}""", "p=1", false)]
    [InlineData("""{"tc":"e","pk":["p"]}""", "p=1,c=1", true)]
    [InlineData("""{"tc":"e","pk":["p"]}""", "p=1,k=1", null)]
    [InlineData("""{"tc":"e","pk":["p"]}""", "c=1", null)]
    [InlineData("""{"tc":"other"}""", "", null)]
    [InlineData("{damaged", "", null)]
    public void ScyllaDb_vector_searches_are_filtered_by_the_index(string target, string spec, bool? allowFiltering)
    {
        var table = new TableInfo("ks", "v", [Col("p", "int", ColumnKind.PartitionKey), Col("c", "int", ColumnKind.Clustering), Col("k", "int", ColumnKind.Regular),
            Col("x", "int", ColumnKind.Regular), Col("e", "vector<float, 1>", ColumnKind.Regular)])
            { Indexes = [new("ks", "v", "i", target, "CUSTOM") { Options = new Dictionary<string, string> { ["class_name"] = "vector_index" } }] };
        Filter[] filters = [new(table.Column("e")!, Filter.Nearest, "[1]"), .. spec.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => System.Text.RegularExpressions.Regex.Match(f, "^([a-z])(=|>|IN)(.+)$").Groups).Select(g => new Filter(table.Column(g[1].Value)!, g[2].Value, g[3].Value))];
        Assert.Equal(allowFiltering is null, SelectBuilder.NearestBlocker(table, filters) is not null);
        if (allowFiltering is not null) Assert.Equal(allowFiltering, SelectBuilder.NearestAllowsFiltering(table, filters));
    }

    [Fact]
    public void Functions_and_aggregates_are_written_as_the_server_accepts_them()
    {
        CqlType state = CqlType.Parse("frozen<tuple<int, bigint>>"), user = CqlType.Parse("frozen<\"Addr\">"), list = CqlType.Parse("frozen<list<int>>");
        var function = new FunctionInfo("ks", "Sum", [("state", state), ("Val", user), ("l", list)], state, "lua", " return state ", false);
        // Tuples and user types are frozen without saying so; other types keep the word.
        Assert.Equal("Sum(tuple<int, bigint>, \"Addr\", frozen<list<int>>)", function.Signature);
        Assert.Equal("CREATE FUNCTION ks.\"Sum\"(state tuple<int, bigint>, \"Val\" \"Addr\", l frozen<list<int>>)\n    RETURNS NULL ON NULL INPUT\n    RETURNS tuple<int, bigint>\n    LANGUAGE lua\n    AS $$ return state $$;",
            DdlBuilder.CreateFunction(function));
        Assert.Equal("DROP FUNCTION ks.\"Sum\"(tuple<int, bigint>, \"Addr\", frozen<list<int>>);", DdlBuilder.DropFunction(function));
        foreach (var (body, written) in new[] { ("it's", "$$it's$$"), ("a $$ it's", "'a $$ it''s'"), ("cost$", "'cost$'") })
        {
            var cql = DdlBuilder.CreateFunction(function with { Body = body, Arguments = [] });
            Assert.EndsWith($"\"Sum\"()\n    RETURNS NULL ON NULL INPUT\n    RETURNS tuple<int, bigint>\n    LANGUAGE lua\n    AS {written};", cql);
            Assert.Single(CqlScript.Split(cql));
        }

        var aggregate = new AggregateInfo("ks", "avg2", [CqlType.Of("int")], "Sum", state, "fin", "(0, 0)", CqlType.Of("double"), "red");
        Assert.Equal("CREATE AGGREGATE ks.avg2(int)\n    SFUNC \"Sum\"\n    STYPE tuple<int, bigint>\n    REDUCEFUNC red\n    FINALFUNC fin\n    INITCOND (0, 0);", DdlBuilder.CreateAggregate(aggregate));
        Assert.EndsWith("STYPE tuple<int, bigint>;", DdlBuilder.CreateAggregate(aggregate with { ReduceFunction = null, FinalFunction = null, InitialState = null }));
        Assert.Equal("DROP AGGREGATE ks.avg2(int);", DdlBuilder.DropAggregate(aggregate));
        Assert.Equal(["Sum(tuple<int, bigint>, int)", "red(tuple<int, bigint>, tuple<int, bigint>)", "fin(tuple<int, bigint>)"], aggregate.Calls().Select(c => c.Signature));
    }

    [Theory]
    [InlineData("<all keyspaces>", "ALL KEYSPACES")]
    [InlineData("<keyspace Shop>", "KEYSPACE \"Shop\"")]
    [InlineData("<table shop.OddT>", "TABLE shop.\"OddT\"")]
    [InlineData("<all tables in shop>", "ALL TABLES IN KEYSPACE shop")]
    [InlineData("<all functions>", "ALL FUNCTIONS")]
    [InlineData("<all functions in shop>", "ALL FUNCTIONS IN KEYSPACE shop")]
    [InlineData("<function k.n()>", "FUNCTION k.n()")]
    [InlineData("<function k.G(frozen<tuple<int, text>>, ad)>", "FUNCTION k.\"G\"(tuple<int, text>, ad)")] // Cassandra
    [InlineData("<function k.\"G\"(frozen<tuple<int, text>>, frozen<ad>)>", "FUNCTION k.\"G\"(tuple<int, text>, ad)")] // ScyllaDB
    [InlineData("<all roles>", "ALL ROLES")]
    [InlineData("<role Odd Role>", "ROLE \"Odd Role\"")]
    [InlineData("<all mbeans>", null)]
    [InlineData("<function k.broken(>", null)]
    [InlineData("nonsense", null)]
    public void Listed_resources_become_cql(string listed, string? cql)
    {
        var resource = Resource.Parse(listed);
        Assert.Equal(cql, resource.ToCql());
        if (cql is null) Assert.Equal(listed, resource.Label);
    }

    [Fact]
    public void Losing_a_role_is_followed_through_the_roles_that_have_it()
    {
        // c has b, b has a; d has b too, but also a directly; e is on its own.
        var granted = new Dictionary<string, IReadOnlyList<string>> { ["a"] = [], ["b"] = ["a"], ["c"] = ["b"], ["d"] = ["b", "a"], ["e"] = [] };
        RoleGraph graph = new(granted.Keys.Select(n => new RoleInfo(n, n == "a", false)).ToArray(), granted, []);
        string Text(IEnumerable<RoleLoss> losses) => string.Join("; ", losses.Select(l => $"{l.Role}-{string.Join("", l.Roles)}{(l.LosesSuperuser ? "!" : "")}"));
        Assert.Equal(["c", "d"], graph.Members("b"));
        Assert.Equal(["b", "d"], graph.Members("a"));
        Assert.Equal(["b", "c", "d"], graph.AllMembers("a"));
        Assert.Equal("c-ba!; d-b", Text(graph.LossesOfDropping("b")));
        Assert.Equal("b-a!; c-a!; d-a!", Text(graph.LossesOfDropping("a")));
        Assert.Equal("b-a!; c-a!", Text(graph.LossesOfRevoking("a", "b")));
        Assert.Equal("", Text(graph.LossesOfRevoking("a", "d"))); // still has it through b
        Assert.Equal("", Text(graph.LossesOfDropping("e")));
        Assert.Equal(["a"], graph.SuperusersOf("c"));
        Assert.Empty(graph.SuperusersOf("a")); // is one itself
        Assert.Equal(["b", "c", "d"], graph.SuperusersOnlyThrough("a"));
        Assert.Empty(graph.SuperusersOnlyThrough("b"));
    }

    [Fact]
    public void Role_statements_are_quoted_and_say_only_what_changes()
    {
        RoleInfo role = new("Odd", false, true);
        Assert.Equal("CREATE ROLE \"Odd\" WITH PASSWORD = 'it''s' AND LOGIN = true AND SUPERUSER = false;", RoleBuilder.Create(role, "it's"));
        Assert.Equal("CREATE ROLE \"Odd\" WITH LOGIN = true AND SUPERUSER = false;", RoleBuilder.Create(role, ""));
        Assert.Throws<FormatException>(() => RoleBuilder.Create(role with { Name = "" }, null));
        Assert.Equal("ALTER ROLE \"Odd\" WITH LOGIN = false;", RoleBuilder.Alter(role, role with { CanLogin = false }, null));
        Assert.Equal("ALTER ROLE \"Odd\" WITH PASSWORD = 'x' AND SUPERUSER = true;", RoleBuilder.Alter(role, role with { IsSuperuser = true }, "x"));
        Assert.Throws<FormatException>(() => RoleBuilder.Alter(role, role, ""));
        Assert.Equal("GRANT reader TO \"Odd\";", RoleBuilder.GrantRole("reader", "Odd"));
        Assert.Equal("REVOKE SELECT PERMISSION ON TABLE ks.t FROM \"Odd\";", RoleBuilder.Revoke("SELECT", new(ResourceKind.Table, "ks", "t"), "Odd"));
        Assert.Equal("GRANT ALL PERMISSIONS ON ALL ROLES TO \"Odd\";", RoleBuilder.Grant(RoleBuilder.AllPermissions, new(ResourceKind.AllRoles), "Odd"));
        Assert.Throws<FormatException>(() => RoleBuilder.Revoke("EXECUTE", Resource.Parse("<all mbeans>"), "Odd"));
    }

    [Fact]
    public void Indexes_are_offered_and_written_by_kind()
    {
        ServerInfo cassandra = new("Cassandra", "5.0.9", "", []), scylla = new("ScyllaDB", "2026.4.2-0.2026", "", []);
        IndexType[] On(ServerInfo server, string type) => [.. server.IndexTypesFor(CqlType.Parse(type))];
        Assert.Equal([IndexType.Standard, IndexType.Sai], On(cassandra, "int"));
        Assert.Equal([IndexType.Standard], On(cassandra, "blob"));
        Assert.Equal([IndexType.Standard], On(cassandra, "list<blob>"));
        Assert.Equal([IndexType.Sai], On(cassandra, "vector<float, 3>"));
        Assert.Equal([IndexType.Standard], On(cassandra with { Version = "4.1.0" }, "int"));
        Assert.Equal([IndexType.Standard], On(scylla, "int"));
        Assert.Equal([IndexType.Vector], On(scylla, "vector<float, 3>"));
        Assert.Empty(On(scylla with { Version = "6.2.0" }, "vector<float, 3>"));
        Assert.Empty(On(scylla, "duration"));

        var table = new TableInfo("ks", "t", []);
        Assert.Equal("CREATE INDEX ON ks.t (a);", DdlBuilder.CreateIndex(table, "", "a", ""));
        Assert.Equal("CREATE INDEX i ON ks.t (KEYS(m))\n    USING 'sai';", DdlBuilder.CreateIndex(table, "i", "m", "KEYS", IndexType.Sai, new Dictionary<string, string>()));
        Assert.Equal("CREATE CUSTOM INDEX ON ks.t (e)\n    USING 'vector_index'\n    WITH OPTIONS = {'similarity_function': 'COSINE'};",
            DdlBuilder.CreateIndex(table, "", "e", "", IndexType.Vector, new Dictionary<string, string> { ["similarity_function"] = "COSINE" }));
    }

    [Fact]
    public void Ttl_is_written_where_the_server_expects_it()
    {
        Assert.EndsWith("VALUES (1, 2, 3) IF NOT EXISTS USING TTL 60;", MutationBuilder.Insert(Table, Key, ifNotExists: true, ttl: 60));
        Assert.EndsWith("VALUES (1, 2, 3) USING TTL 0;", MutationBuilder.Insert(Table, Key, ttl: 0));
        var updates = MutationBuilder.Update(Table, Key, new Dictionary<string, string?> { ["v"] = "'y'", ["st"] = "'x'" }, ttl: 60);
        Assert.Equal(["UPDATE ks.\"Events\" USING TTL 60 SET st = 'x' WHERE pk = 1;", "UPDATE ks.\"Events\" USING TTL 60 SET v = 'y' WHERE pk = 1 AND c1 = 2 AND c2 = 3;"], updates);
    }

    [Fact]
    public void Batches_are_refused_when_their_result_would_depend_on_order()
    {
        Assert.Equal("BEGIN BATCH\nA;\nB;\nAPPLY BATCH;", MutationBuilder.Batch(["A;", "B;"]));
        Assert.Single(CqlScript.Split(MutationBuilder.Batch(["DELETE FROM a WHERE b = 1;", "DELETE FROM a WHERE b = 2;"])));

        static BatchRow Row(string pk, string? c1, string? st = null) => new(new Dictionary<string, string?> { ["pk"] = pk, ["c1"] = c1, ["c2"] = c1 },
            st is null ? new Dictionary<string, string?>() : new Dictionary<string, string?> { ["st"] = st });
        void Allows(bool conditional, params BatchRow[] rows) => Assert.Null(MutationBuilder.BatchBlocker(Table, rows, conditional));
        void Refuses(string reason, bool conditional, params BatchRow[] rows) => Assert.Contains(reason, MutationBuilder.BatchBlocker(Table, rows, conditional));
        Allows(false, Row("1", "1"), Row("1", "2"), Row("2", "1"));
        Allows(true, Row("1", "1", "'x'"), Row("1", "2", "'x'"), Row("1", null));
        Refuses("same partition key", true, Row("1", "1"), Row("2", "1"));
        Refuses("same row (pk = 1, c1 = 2, c2 = 2)", false, Row("1", "2"), Row("1", "2"));
        Refuses("static column st", false, Row("1", "1", "'x'"), Row("1", "2", "'y'"));
        Allows(false, Row("1", "1", "'x'"), Row("2", "2", "'y'"));
        Assert.Contains("Counter", MutationBuilder.BatchBlocker(new TableInfo("ks", "hits", [Col("n", "counter", ColumnKind.Regular)]), [], false));
    }

    [Theory]
    [InlineData("decimal", "1.0", "1", true)]
    [InlineData("double", "1e1", "10.0", true)]
    [InlineData("blob", "0xAB", "0xab", true)]
    [InlineData("time", "'1:02:03'", "'01:02:03.000'", true)]
    [InlineData("time", "'01:02:30'", "'01:02:03'", false)]
    [InlineData("timestamp", "1735689600000", "'2025-01-01 00:00:00.000Z'", true)]
    [InlineData("tuple<int, text>", "(1,'a b')", "( 1, 'a b' )", true)]
    [InlineData("tuple<int, text>", "(1,'a b')", "(1,'a  b')", false)]
    [InlineData("text", "'A'", "'a'", false)]
    [InlineData("uuid", "uuid()", "uuid()", false)]
    public void Batches_recognise_the_same_key_however_it_is_written(string type, string first, string second, bool same)
    {
        var table = new TableInfo("ks", "t", [Col("id", type, ColumnKind.PartitionKey)]);
        BatchRow Row(string id) => new(new Dictionary<string, string?> { ["id"] = id }, new Dictionary<string, string?>());
        Assert.Equal(same, MutationBuilder.BatchBlocker(table, [Row(first), Row(second)], false) is not null);
    }

    [Fact]
    public void Counters_are_written_as_increments()
    {
        var table = new TableInfo("ks", "hits", [Col("id", "int", ColumnKind.PartitionKey), Col("n", "counter", ColumnKind.Regular)]);
        Assert.Equal("UPDATE ks.hits SET n = n - 5 WHERE id = 1;", MutationBuilder.Insert(table, new Dictionary<string, string?> { ["id"] = "1", ["n"] = "-5" }, ttl: 60));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("pk=1", false)]
    [InlineData("pk=1,c1>1", false)]
    [InlineData("pk=1,c1=1,c2<5", false)]
    [InlineData("pk=1,c2=1", true)]
    [InlineData("pk=1,c1>1,c2=1", true)]
    [InlineData("v=a", false)]
    [InlineData("v>a", true)]
    [InlineData("pk=1,v=a", false)]
    [InlineData("c1=1", true)]
    [InlineData("pk>1", true)]
    public void Filtering_need_is_predicted(string spec, bool expected)
    {
        var filters = spec.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(f =>
        {
            var at = f.IndexOfAny(['=', '<', '>']);
            return new Filter(Table.Column(f[..at])!, f[at].ToString(), f[(at + 1)..]);
        }).ToArray();
        Assert.Equal(expected, SelectBuilder.NeedsFiltering(Table, filters));
    }

    [Fact]
    public void Filters_render_by_type()
    {
        var filters = new[] { new Filter(Table.Column("pk")!, "IN", "1, 2"), new Filter(Table.Column("tags")!, "CONTAINS", "it's") };
        Assert.EndsWith(" WHERE pk IN (1, 2) AND tags CONTAINS 'it''s' ALLOW FILTERING", SelectBuilder.Select(Table, filters, true));
        Assert.Throws<FormatException>(() => new Filter(Table.Column("pk")!, "IN", "1) OR (2").ToCql());
    }

    [Fact]
    public void Create_table_renders_keys_order_and_options()
    {
        var ddl = DdlBuilder.CreateTable(Table with { Comment = "it's" });
        Assert.Contains("PRIMARY KEY (pk, c1, c2)", ddl);
        Assert.Contains("CLUSTERING ORDER BY (c1 DESC, c2 ASC)", ddl);
        Assert.Contains("st text static", ddl);
        Assert.Contains("comment = 'it''s'", ddl);
        Assert.Throws<FormatException>(() => DdlBuilder.CreateTable(Table with { Columns = [Col("a", "int", ColumnKind.Regular)] }));
        Assert.Throws<FormatException>(() => DdlBuilder.CreateTable(Table with { Columns = [Col("a", "list<int>", ColumnKind.PartitionKey)] }));
    }

    [Fact]
    public void Types_and_views_are_altered()
    {
        var type = new TypeInfo("ks", "Addr", [("street", CqlType.Of("text")), ("zip", CqlType.Of("int"))]);
        Assert.Equal("ALTER TYPE ks.\"Addr\" ADD \"Floor\" int;", DdlBuilder.AddField(type, "Floor", CqlType.Of("int")));
        Assert.Equal("ALTER TYPE ks.\"Addr\" RENAME zip TO \"order\";", DdlBuilder.RenameField(type, "zip", "order"));
        foreach (var name in new[] { "", "street" })
        {
            Assert.Throws<FormatException>(() => DdlBuilder.AddField(type, name, CqlType.Of("int")));
            Assert.Throws<FormatException>(() => DdlBuilder.RenameField(type, "zip", name));
        }

        var table = new TableInfo("ks", "t", []);
        Assert.Equal("ALTER TABLE ks.t WITH comment = 'it''s' AND default_time_to_live = 60;", DdlBuilder.AlterOptions(table, table with { Comment = "it's", DefaultTtl = 60 }).Replace("\n   ", ""));
        Assert.Equal("ALTER MATERIALIZED VIEW ks.t WITH comment = 'it''s';", DdlBuilder.AlterOptions(table with { BaseTable = "b" }, table with { Comment = "it's", DefaultTtl = 60 }));
    }

    [Fact]
    public void Only_changed_options_are_written()
    {
        Dictionary<string, string> Map(params string[] pairs) => pairs.Select(p => p.Split('=')).ToDictionary(p => p[0], p => p[1]);
        var table = new TableInfo("ks", "t", [Col("id", "int", ColumnKind.PartitionKey)])
        {
            Comment = "c", DefaultTtl = 5, Options = new(Map("class=a.b.LeveledCompactionStrategy", "x=1"), Map("sstable_compression=a.ZstdCompressor"), Map("keys=ALL"), 10, 0.01)
        };
        Assert.Equal(("LeveledCompactionStrategy", "ZstdCompressor"), (table.Options.CompactionClass, table.Options.CompressionClass));
        Assert.Null((table.Options with { Compression = Map("enabled=false") }).CompressionClass);
        Assert.Null((table.Options with { Compression = Map() }).CompressionClass);

        string Alter(TableOptions options) => DdlBuilder.AlterOptions(table, table with { Options = options });
        Assert.Throws<FormatException>(() => Alter(table.Options with { Caching = Map("keys=ALL") })); // equal content
        Assert.Equal("ALTER TABLE ks.t WITH caching = {'keys': 'it''s'};", Alter(table.Options with { Caching = Map("keys=it's") }));
        Assert.Equal("ALTER TABLE ks.t WITH gc_grace_seconds = 0\n    AND bloom_filter_fp_chance = 0.1;", Alter(table.Options with { GcGraceSeconds = 0, BloomFilterChance = 0.1 }));
        Assert.Contains("compaction = {'class': 'a.b.LeveledCompactionStrategy', 'x': '1'}", DdlBuilder.CreateTable(table));
        Assert.DoesNotContain("compaction", DdlBuilder.Describe(table));
    }

    [Fact]
    public void Create_view_renders_and_checks_its_key()
    {
        ColumnInfo id = Col("id", "int", ColumnKind.PartitionKey), at = Col("At", "int", ColumnKind.Clustering), name = Col("name", "text", ColumnKind.Regular),
            city = Col("city", "text", ColumnKind.Regular), tags = Col("tags", "set<text>", ColumnKind.Regular), st = Col("st", "int", ColumnKind.Static);
        var table = new TableInfo("ks", "t", [id, at, st, city, name, tags]);
        ColumnInfo Key(ColumnInfo c, bool descending = false) => c with { Kind = ColumnKind.Clustering, Descending = descending };
        var byName = name with { Kind = ColumnKind.PartitionKey };
        Assert.Equal("CREATE MATERIALIZED VIEW ks.v AS\n    SELECT name, \"At\", id, tags\n    FROM ks.t\n    WHERE name IS NOT NULL AND \"At\" IS NOT NULL AND id IS NOT NULL\n"
            + "    PRIMARY KEY (name, \"At\", id)\n    WITH CLUSTERING ORDER BY (\"At\" DESC, id ASC);", DdlBuilder.CreateView(table, "v", [byName, Key(at, true), Key(id), tags]));

        void Rejects(string reason, params ColumnInfo[] columns) =>
            Assert.Contains(reason, Assert.Throws<FormatException>(() => DdlBuilder.CreateView(table, "v", columns)).Message);
        Rejects("partition key", Key(id), Key(at));
        Rejects("'At'", byName, Key(id));
        Rejects("Only one", byName, Key(city), Key(id), Key(at));
        Rejects("Static", id, at, st);
        Rejects("cannot be set<text>", id, at, Key(tags));
        Assert.Throws<FormatException>(() => DdlBuilder.CreateView(table, "", [id, at]));
    }

    private static readonly ResultColumn[] Columns =
        [new("id", CqlType.Of("int"), "ks", "t"), new("s", CqlType.Of("text"), "ks", "t"), new("tags", CqlType.Parse("set<text>"), "ks", "t")];

    private static async IAsyncEnumerable<ResultPage> Pages(int failAfter = int.MaxValue)
    {
        object?[][][] pages = [[[1, "a,\"b\"\nc", new CqlSequence(["x"])], [2, null, null]], [[3, "", null]]];
        for (var i = 0; i < pages.Length; i++)
        {
            if (i >= failAfter) throw new IOException("lost");
            await Task.Yield();
            yield return new ResultPage(Columns, pages[i]);
        }
    }

    private static async Task<string> Export(ExportOptions options)
    {
        using var stream = new MemoryStream();
        Assert.Equal(3, await Exporter.WriteAsync(stream, Pages(), options));
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    [Fact]
    public async Task Csv_quotes_and_distinguishes_null_from_empty() =>
        Assert.Equal("id,s,tags\r\n1,\"a,\"\"b\"\"\nc\",{'x'}\r\n2,,\r\n3,\"\",\r\n", await Export(new(ExportFormat.Csv)));

    [Fact]
    public async Task Json_is_valid_and_typed()
    {
        using var json = System.Text.Json.JsonDocument.Parse(await Export(new(ExportFormat.Json)));
        Assert.Equal(1, json.RootElement[0].GetProperty("id").GetInt32());
        Assert.Equal("x", json.RootElement[0].GetProperty("tags")[0].GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, json.RootElement[1].GetProperty("s").ValueKind);
    }

    [Fact]
    public async Task Failed_file_export_keeps_the_old_file_and_leaves_nothing_behind()
    {
        var folder = Directory.CreateTempSubdirectory("cqlient-test");
        try
        {
            var path = Path.Combine(folder.FullName, "out.csv");
            await File.WriteAllTextAsync(path, "old");
            await Assert.ThrowsAsync<IOException>(() => Exporter.ToFileAsync(path, Pages(failAfter: 1), new(ExportFormat.Csv)));
            Assert.Equal("old", await File.ReadAllTextAsync(path));
            Assert.Single(folder.GetFiles());
            await Exporter.ToFileAsync(path, Pages(), new(ExportFormat.Csv));
            Assert.StartsWith("id,s", await File.ReadAllTextAsync(path));
        }
        finally { folder.Delete(true); }
    }

    private static readonly ResultColumn[] ChartColumns = [new("cat", CqlType.Of("text")), new("n", CqlType.Of("int"))];
    private static readonly object?[][] ChartRows = [["a", 1], ["b", 5], ["a", 3], ["b", null]];

    [Fact]
    public void Bars_aggregate_by_category()
    {
        var chart = ChartBuilder.Build(ChartColumns, ChartRows, new(ChartKind.Bar, 0, [1], Aggregation.Average));
        Assert.Equal(["a", "b"], chart.Categories!);
        Assert.Equal([2, 5], chart.Series[0].Ys);
        Assert.Equal([2, 2], ChartBuilder.Build(ChartColumns, ChartRows, new(ChartKind.Bar, 0, [], Aggregation.Count)).Series[0].Ys);
    }

    [Fact]
    public void Histogram_counts_every_value_and_reports_skips()
    {
        var chart = ChartBuilder.Build(ChartColumns, ChartRows, new(ChartKind.Histogram, 1, [], Bins: 2));
        Assert.Equal([1, 2], chart.Series[0].Ys);
        Assert.Single(chart.Notes);
    }

    [Fact]
    public void Impossible_charts_are_explained() =>
        Assert.Throws<FormatException>(() => ChartBuilder.Build(ChartColumns, ChartRows, new(ChartKind.Scatter, 0, [1])));

    [Theory]
    [InlineData("localhost:32778", "localhost", 32778)]
    [InlineData("db1", "db1", 9042)]
    [InlineData("::1", "::1", 9042)]
    [InlineData("[::1]:99", "::1", 99)]
    public void Hosts_are_parsed(string text, string host, int port) => Assert.Equal((host, port), new ConnectionProfile { Hosts = text }.ParseHosts().Single());

    [Theory]
    [InlineData("")]
    [InlineData("db:x")]
    [InlineData("db:70000")]
    public void Bad_hosts_are_rejected(string text) => Assert.Throws<FormatException>(() => new ConnectionProfile { Hosts = text }.ParseHosts());

    [Fact]
    public void Storage_round_trips_and_survives_corruption()
    {
        var folder = Directory.CreateTempSubdirectory("cqlient-test");
        try
        {
            var storage = new AppStorage(folder.FullName);
            var profile = new ConnectionProfile { Name = "x", Username = "u" };
            storage.SaveProfiles([profile]);
            Assert.Equal(profile, storage.LoadProfiles().Single());
            File.WriteAllText(Path.Combine(folder.FullName, "connections.json"), "{oops");
            Assert.Empty(storage.LoadProfiles());
            Assert.True(File.Exists(Path.Combine(folder.FullName, "connections.json.corrupt")));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void Saved_passwords_are_encrypted_where_supported()
    {
        var protector = SecretProtector.ForCurrentPlatform();
        if (!protector.IsAvailable) return;
        var stored = protector.Protect("s3cret");
        Assert.DoesNotContain("s3cret", stored);
        Assert.Equal("s3cret", protector.Unprotect(stored));
        Assert.Null(protector.Unprotect("AAAA"));
    }
}

public class SelectTextTests
{
    private static readonly TableInfo Source = new("ks", "t", [new("Id", CqlType.Of("int"), ColumnKind.PartitionKey)]);

    [Theory]
    [InlineData("SELECT a, 'FROM' FROM t WHERE x = 1 LIMIT 5 ALLOW FILTERING", "SELECT \"Id\" FROM t WHERE x = 1 LIMIT 5 ALLOW FILTERING")]
    [InlineData("SELECT DISTINCT a FROM t", null)]
    [InlineData("SELECT a FROM t GROUP BY a", null)]
    [InlineData("SELECT max(a) FROM t", null)]
    public void Counting_reads_only_a_key_unless_that_changes_the_result(string select, string? expected) =>
        Assert.Equal(expected ?? select, SelectText.ForCounting(select, Source));

    [Theory]
    [InlineData("SELECT * FROM t", 5, "SELECT * FROM t LIMIT 5")]
    [InlineData("SELECT * FROM t -- note", 5, "SELECT * FROM t LIMIT 5 -- note")]
    [InlineData("SELECT * FROM t WHERE bypass = 1 ALLOW FILTERING", 5, "SELECT * FROM t WHERE bypass = 1 LIMIT 5 ALLOW FILTERING")]
    [InlineData("SELECT * FROM t BYPASS CACHE USING TIMEOUT 5s", 5, "SELECT * FROM t LIMIT 5 BYPASS CACHE USING TIMEOUT 5s")]
    [InlineData("SELECT * FROM t limit 10 ALLOW FILTERING", 5, "SELECT * FROM t limit 5 ALLOW FILTERING")]
    [InlineData("SELECT * FROM t LIMIT 10 ALLOW FILTERING", null, "SELECT * FROM t ALLOW FILTERING")]
    [InlineData("SELECT * FROM t PER PARTITION LIMIT 2", 5, "SELECT * FROM t PER PARTITION LIMIT 2 LIMIT 5")]
    [InlineData("SELECT * FROM t WHERE a = 'LIMIT 3'", null, "SELECT * FROM t WHERE a = 'LIMIT 3'")]
    public void Limit_is_set_replaced_and_removed(string select, int? limit, string expected)
    {
        Assert.Equal(expected, SelectText.WithLimit(select, limit));
        Assert.Equal(limit, SelectText.Limit(expected));
    }

    [Theory]
    [InlineData("uuid")] [InlineData("timeuuid")] [InlineData("text")] [InlineData("int")] [InlineData("bigint")] [InlineData("varint")] [InlineData("timestamp")] [InlineData("date")]
    public void Generated_values_are_valid_input(string type)
    {
        var t = CqlType.Of(type);
        Assert.NotNull(ValueGenerator.Describe(t));
        CqlValue.ParseInput(ValueGenerator.Generate(t), t);
    }

    [Fact]
    public void Types_compare_by_meaning()
    {
        Assert.Equal(CqlType.Parse("map<text, frozen<list<int>>>"), CqlType.Parse("map<text,frozen<list<int>>>"));
        Assert.NotEqual(CqlType.Parse("list<int>"), CqlType.Parse("list<text>"));
        Assert.Null(ValueGenerator.Describe(CqlType.Of("tinyint")));
    }
}
