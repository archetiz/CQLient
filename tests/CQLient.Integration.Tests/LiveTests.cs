using System.Text;
using CQLient.Core.Cql;
using CQLient.Core.Data;
using CQLient.Core.Export;
using CQLient.Core.Schema;
using CQLient.Core.Session;

namespace CQLient.Integration.Tests;

/// <summary>Creates a private keyspace on the server named by CQLIENT_TEST_ENDPOINT and drops it afterwards.</summary>
public sealed class LiveServer : IAsyncLifetime
{
    public static readonly string? Endpoint = Environment.GetEnvironmentVariable("CQLIENT_TEST_ENDPOINT");
    public string Keyspace { get; } = "cqlient_test_" + Guid.NewGuid().ToString("N")[..12];
    private CqlSession? _session;
    public CqlSession Session
    {
        get
        {
            Assert.SkipWhen(_session is null, "Set CQLIENT_TEST_ENDPOINT (host:port) to run live tests.");
            return _session!;
        }
    }

    public async ValueTask InitializeAsync()
    {
        if (string.IsNullOrEmpty(Endpoint)) return;
        _session = await CqlSession.ConnectAsync(new ConnectionProfile { Hosts = Endpoint }, null);
        var dcs = _session.Server.Datacenters.ToDictionary(d => d, _ => 1);
        // This ScyllaDB build has no counters, views or indexes on tablets, so test them on vnodes.
        await Run(DdlBuilder.Keyspace(Keyspace, dcs, 1, true, _session.Server.IsScylla ? TabletMode.Disabled : TabletMode.ServerDefault));
    }

    public Task<ResultPage> Run(string cql) => Session.ExecuteAsync(new(cql) { Keyspace = cql.Contains("KEYSPACE") ? null : Keyspace });

    public async ValueTask DisposeAsync()
    {
        if (_session is null) return;
        await _session.ExecuteAsync(new($"DROP KEYSPACE IF EXISTS {Keyspace}"));
        await _session.DisposeAsync();
    }
}

public class LiveTests(LiveServer live) : IClassFixture<LiveServer>
{
    private async Task<TableInfo> Table(string name) => (await live.Session.ReadSchemaAsync()).Table(live.Keyspace, name)!;

    [Fact]
    public async Task Every_type_survives_read_edit_and_write()
    {
        await live.Run("CREATE TYPE inner_t (n int, note text)");
        await live.Run("CREATE TYPE outer_t (i frozen<inner_t>, tags frozen<list<text>>, amount decimal, at timestamp, len duration, d date, t time, ip inet, big varint, id uuid, ok boolean)");
        await live.Run("""
            CREATE TABLE every (id int PRIMARY KEY, a ascii, bi bigint, bl blob, bo boolean, da date, de decimal, dou double, dur duration, fl float,
            ine inet, sm smallint, tx text, ti time, ts timestamp, tu timeuuid, tin tinyint, uu uuid, va varint,
            li list<int>, se set<text>, ma map<text, int>, tup tuple<int, text>, ud frozen<outer_t>, uds list<frozen<inner_t>>, mu map<int, frozen<inner_t>>, vec vector<float, 3>)
            """);
        await live.Run("""
            INSERT INTO every (id, a, bi, bl, bo, da, de, dou, dur, fl, ine, sm, tx, ti, ts, tu, tin, uu, va, li, se, ma, tup, ud, uds, mu, vec) VALUES
            (1, 'ascii', 9223372036854775807, 0x00ff, true, '2025-01-31', -123.4500, 0.1, 1mo2d3h, 1.5, '10.0.0.1', -5, 'it''s ünïcode', '12:30:00.123456789',
            '2025-01-31 12:00:00.123Z', now(), -128, 6ab09bec-e68e-48d9-a5f8-97e6fb4c9b47, 123456789012345678901234567890,
            [3, 1, 2], {'b', 'a'}, {'k': 1}, (7, 'x'),
            {i: {n: 1, note: 'q''q'}, tags: ['t1', 't2'], amount: 12.50, at: '2024-02-29 00:00:00.000Z', len: 2h, d: '1969-12-31', t: '01:02:03', ip: '::1', big: -300, id: 6ab09bec-e68e-48d9-a5f8-97e6fb4c9b47, ok: true},
            [{n: 5, note: null}], {9: {n: 6, note: 'm'}}, [1, 2.5, -3])
            """);
        await live.Run("INSERT INTO every (id) VALUES (2)");

        var table = await Table("every");
        var before = await live.Run(SelectBuilder.Select(table, [new Filter(table.Column("id")!, "=", "1")]));
        var row = before.Rows.Single();
        Assert.DoesNotContain(null, row);
        string Shown(ResultPage page, string column) => CqlValue.ToDisplay(page.Rows[0][page.Columns.ToList().FindIndex(c => c.Name == column)]);
        Assert.Equal("-123.4500", Shown(before, "de"));
        Assert.Equal("1mo2d3h", Shown(before, "dur"));
        Assert.Equal("12:30:00.123456789", Shown(before, "ti"));
        var udt = Shown(before, "ud");
        foreach (var part in new[] { "note: 'q''q'", "['t1', 't2']", "12.50", "2024-02-29", "len: 2h", "1969-12-31", "01:02:03", "::1", "big: -300", "ok: true" })
            Assert.Contains(part, udt);

        // Feed every displayed value back through the editor's own path, into a new row.
        var values = before.Columns.Select((c, i) => (c.Name, Literal: CqlValue.ParseInput(CqlValue.ToDisplay(row[i], c.Type), table.Column(c.Name)!.Type))).ToDictionary(x => x.Name, string? (x) => x.Literal);
        values["id"] = "3";
        await live.Run(MutationBuilder.Insert(table, values));
        var after = await live.Run(SelectBuilder.Select(table, [new Filter(table.Column("id")!, "=", "3")]));
        for (var i = 1; i < row.Length; i++)
            Assert.Equal(CqlValue.ToLiteral(row[i], before.Columns[i].Type), CqlValue.ToLiteral(after.Rows[0][i], after.Columns[i].Type));

        var empty = await live.Run(SelectBuilder.Select(table, [new Filter(table.Column("id")!, "=", "2")]));
        Assert.All(empty.Rows[0][1..], Assert.Null);
    }

    [Fact]
    public async Task Values_beyond_dotnet_ranges_are_shown_exactly()
    {
        await live.Run("CREATE TABLE extreme (id int PRIMARY KEY, d decimal, ds list<decimal>, ts timestamp)");
        await live.Run("INSERT INTO extreme (id, d, ds, ts) VALUES (1, 1.5E-40, [2.5, 3], 1735689600000000)");
        var row = (await live.Run("SELECT d, ds, ts FROM extreme")).Rows[0];
        Assert.Equal("15E-41", CqlValue.ToDisplay(row[0]));
        Assert.Equal("[2.5, 3]", CqlValue.ToDisplay(row[1]));
        Assert.Equal("1735689600000000", CqlValue.ToDisplay(row[2]));
    }

    [Fact]
    public async Task Row_edits_static_columns_and_conditions_work()
    {
        await live.Run("CREATE TABLE edits (pk int, ck int, s text static, v text, PRIMARY KEY (pk, ck)) WITH CLUSTERING ORDER BY (ck DESC)");
        var table = await Table("edits");
        Assert.True(table.Column("ck")!.Descending);
        Dictionary<string, string?> Row(int ck) => new() { ["pk"] = "1", ["ck"] = ck.ToString(), ["v"] = "'v'" };
        Assert.True((await live.Run(MutationBuilder.Insert(table, Row(1), ifNotExists: true))).Applied);
        Assert.False((await live.Run(MutationBuilder.Insert(table, Row(1), ifNotExists: true))).Applied);
        await live.Run(MutationBuilder.Insert(table, Row(2)));

        var key = new Dictionary<string, string?> { ["pk"] = "1", ["ck"] = "1" };
        foreach (var cql in MutationBuilder.Update(table, key, new Dictionary<string, string?> { ["s"] = "'shared'", ["v"] = "'new'" })) await live.Run(cql);
        var rows = (await live.Run("SELECT ck, s, v FROM edits")).Rows;
        Assert.Equal(["2|shared|v", "1|shared|new"], rows.Select(r => $"{r[0]}|{r[1]}|{r[2]}"));

        key["ck"] = "99";
        Assert.False((await live.Run(MutationBuilder.Delete(table, key, ifExists: true))).Applied);
        key["ck"] = "1";
        await live.Run(MutationBuilder.Delete(table, key));
        Assert.Single((await live.Run("SELECT * FROM edits")).Rows);
    }

    [Fact]
    public async Task Paging_and_whole_table_export_cover_every_row()
    {
        await live.Run("CREATE TABLE many (id int PRIMARY KEY, \"Text\" text)");
        await Task.WhenAll(Enumerable.Range(0, 1050).Select(i => live.Run($"INSERT INTO many (id, \"Text\") VALUES ({i}, 'row {i}')")));
        var table = await Table("many");
        var query = new QueryRequest(SelectBuilder.Select(table, [])) { PageSize = 100 };

        var first = await live.Session.ExecuteAsync(query);
        Assert.Equal(100, first.Rows.Count);
        var second = await live.Session.ExecuteAsync(query with { Page = first.NextPage });
        Assert.Empty(first.Rows.Select(r => r[0]).Intersect(second.Rows.Select(r => r[0])));
        Assert.Equal(first.Rows.Select(r => r[0]), (await live.Session.ExecuteAsync(query)).Rows.Select(r => r[0]));

        using var stream = new MemoryStream();
        Assert.Equal(1050, await Exporter.WriteAsync(stream, live.Session.ExecutePagesAsync(query), new(ExportFormat.Cql) { Table = table }));
        var statements = CqlScript.Split(Encoding.UTF8.GetString(stream.ToArray()));
        Assert.Equal(1050, statements.Count);
        await live.Run("TRUNCATE many");
        await Task.WhenAll(statements.Take(20).Select(s => live.Run(s.Text)));
        Assert.Equal(20L, (await live.Run("SELECT COUNT(*) FROM many")).Rows[0][0]);
    }

    [Fact]
    public async Task Filtering_prediction_matches_the_server()
    {
        await live.Run("CREATE TABLE flt (pk int, c1 int, c2 int, v int, w int, tags set<int>, PRIMARY KEY (pk, c1, c2))");
        await live.Run("CREATE INDEX flt_v ON flt (v)");
        var table = await Table("flt");
        Assert.Equal("flt_v", table.Indexes.Single().Name);
        foreach (var spec in new[] { "pk=", "pk=,c1>", "pk=,c1=,c2<", "pk=,c2=", "pk=,c1>,c2=", "v=", "w=", "pk=,v=", "c1=", "pk=,w=" })
        {
            var filters = spec.Split(',').Select(f => new Filter(table.Column(f[..^1])!, f[^1..], "1")).ToArray();
            var predicted = SelectBuilder.NeedsFiltering(table, filters);
            var actual = false;
            // In its default "warn" mode ScyllaDB runs some of these but says they should use ALLOW FILTERING.
            try { actual = (await live.Run(SelectBuilder.Select(table, filters))).Warnings.Any(w => w.Contains("FILTERING")); }
            catch (Exception e) when (e.Message.Contains("FILTERING") || e.Message.Contains("cannot be restricted")) { actual = true; }
            Assert.True(predicted == actual, $"{spec}: predicted {predicted}, server {actual}");
            await live.Run(SelectBuilder.Select(table, filters, allowFiltering: true));
        }
    }

    [Fact]
    public async Task Generated_ddl_is_accepted_and_described()
    {
        var ks = live.Keyspace;
        await live.Run(DdlBuilder.CreateType(new TypeInfo(ks, "Addr", [("street", CqlType.Of("text"))])));
        var table = new TableInfo(ks, "OddName",
        [
            new("Odd col", CqlType.Of("int"), ColumnKind.PartitionKey), new("b", CqlType.Of("text"), ColumnKind.PartitionKey),
            new("order", CqlType.Of("int"), ColumnKind.Clustering, 0, true), new("st", CqlType.Of("int"), ColumnKind.Static),
            new("addr", CqlType.Parse("frozen<\"Addr\">"), ColumnKind.Regular), new("tags", CqlType.Parse("set<text>"), ColumnKind.Regular)
        ]) { Comment = "it's", DefaultTtl = 3600 };
        await live.Run(DdlBuilder.CreateTable(table));
        await live.Run(DdlBuilder.AddColumn(table, "extra", CqlType.Of("int"), false));
        await live.Run(DdlBuilder.DropColumn(table, "extra"));
        await live.Run(DdlBuilder.RenameColumn(table, "order", "position"));
        await live.Run(DdlBuilder.AlterOptions(table, "changed", 60));
        await live.Run(DdlBuilder.CreateIndex(table, "tags_idx", "tags", "VALUES"));
        await live.Run($"CREATE MATERIALIZED VIEW odd_view AS SELECT \"Odd col\", b, position FROM \"OddName\" WHERE \"Odd col\" IS NOT NULL AND b IS NOT NULL AND position IS NOT NULL PRIMARY KEY (b, \"Odd col\", position)");

        var schema = await live.Session.ReadSchemaAsync();
        var read = schema.Table(ks, "OddName")!;
        Assert.Equal(["Odd col", "b", "position", "st", "addr", "tags"], read.Columns.Select(c => c.Name));
        Assert.Equal(("changed", 60), (read.Comment, read.DefaultTtl));
        Assert.Equal("odd_view", schema.Keyspace(ks)!.Views.Single().Name);
        Assert.Equal("OddName", schema.Table(ks, "odd_view")!.BaseTable);

        Assert.Contains("CREATE TABLE", await live.Session.DescribeAsync("TABLE", ks, "OddName"));
        Assert.Contains("MATERIALIZED VIEW", await live.Session.DescribeAsync("MATERIALIZED VIEW", ks, "odd_view"));
        Assert.Contains("CREATE TYPE", await live.Session.DescribeAsync("TYPE", ks, "Addr"));
        Assert.Contains("INDEX", await live.Session.DescribeAsync("INDEX", ks, "tags_idx"));
        Assert.Contains("CREATE KEYSPACE", await live.Session.DescribeAsync("KEYSPACE", ks));

        await live.Run(DdlBuilder.Truncate(read));
        await live.Run(DdlBuilder.Drop("MATERIALIZED VIEW", ks, "odd_view"));
        await live.Run(DdlBuilder.Drop("INDEX", ks, "tags_idx"));
        await live.Run(DdlBuilder.Drop("TABLE", ks, "OddName"));
        await live.Run(DdlBuilder.Drop("TYPE", ks, "Addr"));
        await live.Run(DdlBuilder.Keyspace(ks, live.Session.Server.Datacenters.ToDictionary(d => d, _ => 1), 1, false, alter: true));
    }

    [Fact]
    public async Task Counters_can_be_incremented()
    {
        await live.Run("CREATE TABLE hits (id int PRIMARY KEY, n counter)");
        var table = await Table("hits");
        var key = new Dictionary<string, string?> { ["id"] = "1" };
        foreach (var delta in new[] { "5", "-2" })
            foreach (var cql in MutationBuilder.Update(table, key, new Dictionary<string, string?> { ["n"] = delta })) await live.Run(cql);
        Assert.Equal(3L, (await live.Run("SELECT n FROM hits")).Rows[0][0]);
    }

    [Fact]
    public async Task Tracing_errors_and_cancellation_behave()
    {
        var page = await live.Session.ExecuteAsync(new("SELECT * FROM system.local") { Tracing = true, Consistency = "ONE" });
        Assert.NotEmpty((await live.Session.ReadTraceAsync(page.TraceId!.Value)).Events);
        Assert.NotEmpty(CqlErrors.Describe(await Assert.ThrowsAnyAsync<Exception>(() => live.Run("SELEC 1"))));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => live.Session.ExecuteAsync(new("SELECT * FROM system.local"), cancelled.Token));
        var error = await Assert.ThrowsAnyAsync<Exception>(() => CqlSession.ConnectAsync(new ConnectionProfile { Hosts = "127.0.0.1:1" }, null));
        Assert.StartsWith("Could not reach any host", CqlErrors.Describe(error));
    }
}
