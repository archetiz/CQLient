using System.Text;
using CQLient.Core.Cql;
using CQLient.Core.Data;
using CQLient.Core.Export;
using CQLient.Core.Schema;
using CQLient.Core.Session;

namespace CQLient.Integration.Tests;

// Separate classes, so xUnit runs Cassandra and ScyllaDB in parallel.
public sealed class CassandraTests(CassandraServer live) : LiveTests(live), IClassFixture<CassandraServer>
{
    [Fact]
    public async Task Storage_attached_indexes_are_created_and_their_filtering_predicted()
    {
        await Live.Run("""
            CREATE TABLE attached (p1 int, p2 int, c1 int, c2 int, a int, b int, t text, x int, bo boolean, u uuid, ts timestamp, d date, ti time, ip inet,
            tags set<int>, m map<text, int>, fz frozen<set<int>>, PRIMARY KEY ((p1, p2), c1, c2))
            """);
        var table = await Table("attached");
        foreach (var name in "a b bo u ts d ti ip".Split(' ')) await Live.Run(DdlBuilder.CreateIndex(table, "at_" + name, name, "", IndexType.Sai));
        foreach (var (name, target) in new[] { ("tags", "VALUES"), ("m", "KEYS"), ("m", "ENTRIES"), ("fz", "FULL") })
            await Live.Run(DdlBuilder.CreateIndex(table, $"at_{name}_{target.ToLowerInvariant()}", name, target, IndexType.Sai));
        await Live.Run(DdlBuilder.CreateIndex(table, "at_t", "t", "", IndexType.Sai, new Dictionary<string, string> { ["case_sensitive"] = "false", ["normalize"] = "true", ["ascii"] = "true" }));
        table = await Table("attached");
        Assert.All(table.Indexes, i => Assert.Equal(IndexType.Sai, i.Type));
        Assert.Equal("false", table.Indexes.Single(i => i.Name == "at_t").Options["case_sensitive"]);

        const string id = "6ab09bec-e68e-48d9-a5f8-97e6fb4c9b47";
        (string, string, string)[] whole = [("p1", "=", "1"), ("p2", "=", "1")];
        foreach (var spec in new (string Column, string Operator, string Value)[][]
        {
            [("a", "=", "1")], [("a", ">", "1")], [("a", ">", "1"), ("b", "<", "1")], [("a", "=", "1"), ("x", "=", "1")], [("a", "IN", "1, 2")], [("t", "=", "q")], [("t", ">", "q")],
            [("bo", "=", "true")], [("bo", ">", "true")], [("u", "=", id)], [("u", ">", id)], [("ts", ">", "2025-01-01")], [("d", ">", "2025-01-01")], [("ti", "<", "01:00:00")], [("ip", ">=", "1.1.1.1")],
            [("tags", "CONTAINS", "1")], [("m", "CONTAINS KEY", "k")], [("m", "CONTAINS", "1")], [("fz", "=", "{1}")], [("p1", "=", "1"), ("a", "=", "1")],
            [.. whole, ("a", ">", "1"), ("b", "=", "1")], [.. whole, ("x", "=", "1")], [.. whole, ("a", "=", "1"), ("x", "=", "1")], [.. whole, ("c1", ">", "1"), ("a", ">", "1")]
        })
        {
            var filters = spec.Select(f => new Filter(table.Column(f.Column)!, f.Operator, f.Value)).ToArray();
            var predicted = SelectBuilder.NeedsFiltering(table, filters);
            var actual = false;
            try { await Live.Run(SelectBuilder.Select(table, filters)); }
            catch (Exception e) when (e.Message.Contains("FILTERING")) { actual = true; }
            Assert.True(predicted == actual, $"{string.Join(", ", spec)}: predicted {predicted}, server {actual}");
        }
    }

    [Fact]
    public async Task Nearest_rows_are_found()
    {
        await Live.Run("CREATE TABLE near (id int PRIMARY KEY, kind int, plain int, e vector<float, 2>)");
        var table = await Table("near");
        var similarity = new Dictionary<string, string> { ["similarity_function"] = "EUCLIDEAN" };
        await Live.Run(DdlBuilder.CreateIndex(table, "near_e", "e", "", IndexType.Sai, similarity));
        await Live.Run(DdlBuilder.CreateIndex(table, "near_kind", "kind", "", IndexType.Sai));
        // One at a time: Cassandra 5.0 fails some of many simultaneous writes to a vector index.
        for (var i = 0; i < 30; i++) await Live.Run($"INSERT INTO near (id, kind, plain, e) VALUES ({i}, {i % 2}, 1, [{i}, 0])");
        table = await Table("near");
        Filter near = new(table.Column("e")!, Filter.Nearest, "[7.1, 0]"), odd = new(table.Column("kind")!, "=", "1"), plain = new(table.Column("plain")!, "=", "1");
        async Task<ResultPage> Find(int limit, int pageSize, params Filter[] filters) =>
            await Live.Session.ExecuteAsync(new(SelectText.WithLimit(SelectBuilder.Select(table, filters), limit)) { PageSize = pageSize });

        Assert.Equal([7, 8, 6], (await Find(3, 100, near)).Rows.Select(r => r[0]));
        Assert.Equal([7, 9, 5], (await Find(3, 100, near, odd)).Rows.Select(r => r[0]));
        // There are no pages: the server returns the whole limit at once.
        var all = await Find(20, 5, near);
        Assert.Equal((20, null), (all.Rows.Count, all.NextPage));
        Assert.Equal(20, (await Live.Session.ExecuteAsync(new(SelectText.ForCounting(SelectText.WithLimit(SelectBuilder.Select(table, [near]), 20), table)))).Rows.Count);

        Assert.Null(SelectBuilder.NearestBlocker(table, [near, odd]));
        Assert.NotNull(SelectBuilder.NearestBlocker(table, [near, plain]));
        await Assert.ThrowsAnyAsync<Exception>(() => Live.Run(SelectText.WithLimit(SelectBuilder.Select(table, [near, plain], allowFiltering: true), 3)));
        await Assert.ThrowsAnyAsync<Exception>(() => Find(SelectBuilder.MaxNearest + 1, 5000, near));
    }
}

[Collection(ScyllaDbServer.OneAtATime)]
public sealed class ScyllaDbTests(ScyllaDbServer live) : LiveTests(live), IClassFixture<ScyllaDbServer>
{
    [Fact]
    public async Task Vectors_are_indexed_and_searched()
    {
        await Live.Run(DdlBuilder.Keyspace("vectors", Live.Session.Server.Datacenters.ToDictionary(d => d, _ => 1), 1, true, TabletMode.Enabled));
        await Live.Run("CREATE TABLE vectors.docs (id int PRIMARY KEY, kind int, e vector<float, 2>)");
        var table = (await Live.Session.ReadSchemaAsync()).Table("vectors", "docs")!;
        Assert.Equal([IndexType.Vector], Live.Session.Server.IndexTypesFor(table.Column("e")!.Type));
        await Live.Run(DdlBuilder.CreateIndex(table, "docs_e", "e", "", IndexType.Vector, new Dictionary<string, string> { ["similarity_function"] = "EUCLIDEAN" }));
        table = (await Live.Session.ReadSchemaAsync()).Table("vectors", "docs")!;
        var index = Assert.Single(table.Indexes);
        Assert.Equal((IndexType.Vector, "EUCLIDEAN"), (index.Type, index.Options["similarity_function"]));
        for (var i = 0; i < 10; i++) await Live.Run($"INSERT INTO vectors.docs (id, kind, e) VALUES ({i}, 1, [{i}, 0])");

        await live.StartVectorSearchAsync();
        Filter near = new(table.Column("e")!, Filter.Nearest, "[7.1, 0]"), some = new(table.Column("id")!, "IN", "2, 5, 9"), kind = new(table.Column("kind")!, "=", "1");
        async Task<ResultPage> Find(params Filter[] filters)
        {
            Assert.Null(SelectBuilder.NearestBlocker(table, filters));
            return await Live.Session.ExecuteAsync(new(SelectText.WithLimit(SelectBuilder.Select(table, filters, SelectBuilder.NearestAllowsFiltering(table, filters)), 3)) { PageSize = 2 });
        }
        // The service may still be starting or reading the rows.
        ResultPage? found = null;
        for (var attempt = 0; found?.Rows.Count != 3; attempt++)
        {
            Assert.True(attempt < 120, "The rows were not indexed in time.");
            if (attempt > 0) await Task.Delay(500);
            try { found = await Find(near); }
            catch (Exception) when (attempt < 119) { }
        }
        Assert.Equal([7, 8, 6], found!.Rows.Select(r => r[0]));
        Assert.Null(found.NextPage);
        Assert.Equal([9, 5, 2], (await Find(near, some)).Rows.Select(r => r[0]));

        Assert.NotNull(SelectBuilder.NearestBlocker(table, [near, kind]));
        await Assert.ThrowsAnyAsync<Exception>(() => Live.Run(SelectText.WithLimit(SelectBuilder.Select(table, [near, kind], allowFiltering: true), 3)));
    }
}

/// <summary>Every test here runs against each server above.</summary>
public abstract class LiveTests(LiveServer live)
{
    protected LiveServer Live => live;
    protected async Task<TableInfo> Table(string name) => (await live.Session.ReadSchemaAsync()).Table(live.Keyspace, name)!;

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

        await live.Run(MutationBuilder.Update(table, key, new Dictionary<string, string?> { ["v"] = null }).Single());
        Assert.Null((await live.Run("SELECT v FROM edits WHERE pk = 1 AND ck = 1")).Rows.Single()[0]);

        // The first static value can be set along with a regular one if the row exists, but not on its own.
        var both = new Dictionary<string, string?> { ["s"] = "'first'", ["v"] = "'v'" };
        await live.Run(MutationBuilder.Insert(table, new Dictionary<string, string?> { ["pk"] = "5", ["ck"] = "1", ["v"] = "'v'" }));
        async Task<bool?> Guarded(int ck, Dictionary<string, string?> changes) => (await live.Run(MutationBuilder.Update(table,
            new Dictionary<string, string?> { ["pk"] = "5", ["ck"] = ck.ToString() }, changes, ifExists: true).Single())).Applied;
        Assert.False(await Guarded(1, new() { ["s"] = "'first'" }));
        Assert.False(await Guarded(2, both));
        Assert.True(await Guarded(1, both));
        Assert.True(await Guarded(1, new() { ["s"] = "'second'" }));
        Assert.Equal("second", (await live.Run("SELECT s FROM edits WHERE pk = 5")).Rows.Single()[0]);
        await live.Run("DELETE FROM edits WHERE pk = 5");

        // Conditional edits of a row that is gone report that and do not bring it back.
        key["ck"] = "99";
        Assert.False((await live.Run(MutationBuilder.Update(table, key, new Dictionary<string, string?> { ["v"] = "'ghost'" }, ifExists: true).Single())).Applied);
        Assert.False((await live.Run(MutationBuilder.Delete(table, key, ifExists: true))).Applied);
        Assert.Equal(2, (await live.Run("SELECT * FROM edits")).Rows.Count);
        key["ck"] = "1";
        await live.Run(MutationBuilder.Delete(table, key));
        Assert.Single((await live.Run("SELECT * FROM edits")).Rows);
    }

    [Fact]
    public async Task Written_values_expire_after_their_ttl()
    {
        await live.Run("CREATE TABLE expiring (pk int, ck int, s text static, v text, w text, PRIMARY KEY (pk, ck)) WITH default_time_to_live = 5000");
        var table = await Table("expiring");
        Dictionary<string, string?> Row(int ck) => new() { ["pk"] = "1", ["ck"] = ck.ToString(), ["v"] = "'v'", ["w"] = "'w'" };
        async Task<object?[]> Ttls(int ck) => (await live.Run($"SELECT ttl(s), ttl(v), ttl(w) FROM expiring WHERE pk = 1 AND ck = {ck}")).Rows.Single();
        await live.Run(MutationBuilder.Insert(table, Row(1), ttl: 1000));
        Assert.True((await live.Run(MutationBuilder.Insert(table, Row(2), ifNotExists: true, ttl: 3000))).Applied);
        await live.Run(MutationBuilder.Insert(table, Row(3), ttl: 0));
        await live.Run(MutationBuilder.Insert(table, Row(4)));
        Assert.InRange((int)(await Ttls(1))[1]!, 900, 1000);
        Assert.InRange((int)(await Ttls(2))[1]!, 2900, 3000);
        Assert.Null((await Ttls(3))[1]);
        Assert.InRange((int)(await Ttls(4))[1]!, 4900, 5000);

        // Only what an update changes gets its TTL.
        var key = new Dictionary<string, string?> { ["pk"] = "1", ["ck"] = "3" };
        foreach (var conditional in new[] { false, true })
        {
            foreach (var cql in MutationBuilder.Update(table, key, new Dictionary<string, string?> { ["s"] = "'s'", ["v"] = "'x'" }, conditional, 2000)) await live.Run(cql);
            var ttls = await Ttls(3);
            Assert.InRange((int)ttls[0]!, 1900, 2000);
            Assert.InRange((int)ttls[1]!, 1900, 2000);
            Assert.Null(ttls[2]);
        }
        await Assert.ThrowsAnyAsync<Exception>(() => live.Run(MutationBuilder.Insert(table, Row(5), ttl: MutationBuilder.MaxTtl + 1)));
    }

    [Fact]
    public async Task Batches_apply_everything_or_nothing()
    {
        await live.Run("CREATE TABLE batched (pk int, ck int, s text static, v text, PRIMARY KEY (pk, ck))");
        var table = await Table("batched");
        Dictionary<string, string?> Row(int pk, int ck) => new() { ["pk"] = pk.ToString(), ["ck"] = ck.ToString(), ["v"] = "'v'" };
        Dictionary<string, string?> Key(int pk, int ck) => new() { ["pk"] = pk.ToString(), ["ck"] = ck.ToString() };
        async Task<string[]> Rows() => (await live.Run("SELECT pk, ck, s, v FROM batched")).Rows.Select(r => string.Join("|", r)).Order().ToArray();

        await live.Run(MutationBuilder.Batch([MutationBuilder.Insert(table, Row(1, 1), ttl: 1000), MutationBuilder.Insert(table, Row(1, 2)), MutationBuilder.Insert(table, Row(2, 1))]));
        Assert.Equal(["1|1||v", "1|2||v", "2|1||v"], await Rows());

        // With conditions: every kind of statement at once, first with one that cannot be met.
        string[] changes =
        [
            .. MutationBuilder.Update(table, Key(1, 1), new Dictionary<string, string?> { ["s"] = "'shared'", ["v"] = "'new'" }, ifExists: true, ttl: 1000),
            MutationBuilder.Delete(table, Key(1, 2), ifExists: true), MutationBuilder.Insert(table, Row(1, 3), ifNotExists: true)
        ];
        Assert.False((await live.Run(MutationBuilder.Batch([.. changes, MutationBuilder.Delete(table, Key(1, 99), ifExists: true)]))).Applied);
        Assert.Equal(["1|1||v", "1|2||v", "2|1||v"], await Rows());
        Assert.True((await live.Run(MutationBuilder.Batch(changes))).Applied);
        Assert.Equal(["1|1|shared|new", "1|3|shared|v", "2|1||v"], await Rows());

        // Why these are refused: the server rejects the first, and in the second the delete wins although it comes first.
        string Added(int pk) => MutationBuilder.Insert(table, Row(pk, 7), ifNotExists: true);
        await Assert.ThrowsAnyAsync<Exception>(() => live.Run(MutationBuilder.Batch([Added(1), Added(2)])));
        await live.Run(MutationBuilder.Batch([MutationBuilder.Delete(table, Key(2, 1)), MutationBuilder.Insert(table, Row(2, 1))]));
        Assert.Equal(2, (await Rows()).Length);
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
    public async Task Filtered_rows_are_limited_counted_grouped_and_exported()
    {
        await live.Run("CREATE TABLE readings (station text, at timestamp, humidity int, PRIMARY KEY (station, at)) WITH CLUSTERING ORDER BY (at DESC)");
        await Task.WhenAll(from station in new[] { "Harbour", "Hilltop", "Riverside" } from h in Enumerable.Range(0, 40)
                           select live.Run($"INSERT INTO readings (station, at, humidity) VALUES ('{station}', '2025-06-{1 + h / 24:00} {h % 24:00}:00:00Z', {60 + h})"));
        var table = await Table("readings");
        async Task<int> Count(string cql) => (await live.Session.ExecutePagesAsync(new(cql) { Keyspace = live.Keyspace, PageSize = 7 }).ToListAsync()).Sum(p => p.Rows.Count);

        var byKey = SelectBuilder.Select(table, [new(table.Column("station")!, "=", "Harbour")]);
        var scan = SelectBuilder.Select(table, [new(table.Column("humidity")!, ">", "80")], allowFiltering: true);
        foreach (var (cql, rows) in new[] { (byKey, 40), (scan, 57), (SelectText.WithLimit(byKey, 9), 9), (SelectText.WithLimit(scan, 9), 9) })
        {
            Assert.Equal(rows, await Count(cql));
            Assert.Equal(rows, await Count(SelectText.ForCounting(cql, table)));
        }

        using var stream = new MemoryStream();
        Assert.Equal(57, await Exporter.WriteAsync(stream, live.Session.ExecutePagesAsync(new(scan) { PageSize = 7 }), new(ExportFormat.Csv)));
        var lines = Encoding.UTF8.GetString(stream.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal((58, "station,at,humidity"), (lines.Length, lines[0].Trim()));

        var grouped = await live.Run("SELECT station, max(humidity) AS peak FROM readings GROUP BY station");
        Assert.Equal(["station", "peak"], grouped.Columns.Select(c => c.Name));
        Assert.Equal([99, 99, 99], grouped.Rows.Select(r => r[1]));
    }

    [Fact]
    public async Task Editable_results_are_recognised_from_what_the_server_reports()
    {
        await live.Run("CREATE TABLE edited (pk int, ck int, a text, b text, PRIMARY KEY (pk, ck))");
        await live.Run("CREATE TABLE other (pk int, ck int, a text, b text, PRIMARY KEY (pk, ck))");
        await live.Run("INSERT INTO edited (pk, ck, a) VALUES (1, 1, 'x')");
        var schema = await live.Session.ReadSchemaAsync();
        var table = schema.Table(live.Keyspace, "edited")!;
        foreach (var (cql, reason) in new[]
        {
            ("SELECT * FROM edited", null), ("SELECT ck, a, pk FROM edited WHERE pk = 1 LIMIT 5", null), ("SELECT pk, a FROM edited", "select ck too"),
            ("SELECT pk, ck, a AS b FROM edited", "renamed"), ("SELECT pk, ck, count(*) FROM edited", "calculated"), ("SELECT pk, ck, writetime(a) FROM edited", "calculated"),
            ("SELECT * FROM other", "does not read edited")
        })
        {
            var blocker = SelectText.EditBlocker(cql, (await live.Run(cql)).Columns, table, CqlCompletion.FindTable(cql, schema, live.Keyspace));
            if (reason is null) Assert.Null(blocker); else Assert.Contains(reason, blocker);
        }

        var local = schema.Table("system", "local")!;
        Assert.True(local.IsReadOnly);
        Assert.Single((await live.Run(SelectBuilder.Select(local, []))).Rows);
    }

    [Fact]
    public async Task Each_request_uses_its_own_keyspace()
    {
        await live.Run("CREATE TABLE mine (id int PRIMARY KEY)");
        Task<ResultPage> In(string? keyspace, string cql) => live.Session.ExecuteAsync(new(cql) { Keyspace = keyspace });
        for (var i = 0; i < 2; i++) // switching back and forth
        {
            Assert.Empty((await In(live.Keyspace, "SELECT * FROM mine")).Rows);
            Assert.NotEmpty((await In("system_schema", "SELECT * FROM keyspaces")).Rows);
        }
        await Assert.ThrowsAnyAsync<Exception>(() => In("system_schema", "SELECT * FROM mine"));
        await Assert.ThrowsAnyAsync<Exception>(() => In(null, "SELECT * FROM mine"));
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
        await live.Run(DdlBuilder.AlterOptions(table, table with { Comment = "changed", DefaultTtl = 60 }));
        await live.Run(DdlBuilder.CreateIndex(table, "tags_idx", "tags", "VALUES"));
        await live.Run($"CREATE MATERIALIZED VIEW odd_view AS SELECT \"Odd col\", b, position FROM \"OddName\" WHERE \"Odd col\" IS NOT NULL AND b IS NOT NULL AND position IS NOT NULL PRIMARY KEY (b, \"Odd col\", position)");

        var schema = await live.Session.ReadSchemaAsync();
        var read = schema.Table(ks, "OddName")!;
        Assert.Equal(["Odd col", "b", "position", "st", "addr", "tags"], read.Columns.Select(c => c.Name));
        Assert.Equal(("changed", 60), (read.Comment, read.DefaultTtl));
        Assert.Contains(schema.Keyspace(ks)!.Views, v => v.Name == "odd_view");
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
    public async Task Generated_views_indexes_and_type_uses_are_read_back()
    {
        await live.Run("CREATE TYPE address (street text, zip int)");
        await live.Run("CREATE TYPE contact (home frozen<address>)");
        await live.Run("CREATE TABLE shops (city text, opened timestamp, size int, note text, labels map<text, int>, places list<frozen<address>>, PRIMARY KEY (city, opened)) WITH CLUSTERING ORDER BY (opened DESC)");
        var shops = await Table("shops");
        await live.Run(DdlBuilder.CreateIndex(shops, "by_label", "labels", "KEYS"));
        ColumnInfo Column(string name, ColumnKind kind) => shops.Column(name)! with { Kind = kind };
        await live.Run(DdlBuilder.CreateView(shops, "by_size", [Column("size", ColumnKind.PartitionKey), Column("opened", ColumnKind.Clustering), Column("city", ColumnKind.Clustering), shops.Column("labels")!]));

        var keyspace = (await live.Session.ReadSchemaAsync()).Keyspace(live.Keyspace)!;
        var view = keyspace.Views.Single(v => v.Name == "by_size");
        Assert.Equal("shops", view.BaseTable);
        Assert.Equal([("size", false), ("opened", true), ("city", false)], view.KeyColumns.Select(c => (c.Name, c.Descending)));
        Assert.Equal(["labels"], view.Columns.Where(c => !c.IsKey).Select(c => c.Name));
        Assert.Equal("by_label", keyspace.Tables.Single(t => t.Name == "shops").Indexes.Single().Name);
        Assert.Equal(["places"], keyspace.Tables.Single(t => t.Name == "shops").Columns.Where(c => c.Type.Uses("address")).Select(c => c.Name));
        Assert.True(keyspace.Types.Single(t => t.Name == "contact").Fields.Single().Type.Uses("address"));

        await live.Run("INSERT INTO shops (city, opened, places) VALUES ('Oslo', '2025-01-01', [{street: 'Main', zip: 5}])");
        var address = keyspace.Types.Single(t => t.Name == "address");
        await live.Run(DdlBuilder.AddField(address, "Floor", CqlType.Of("int")));
        await live.Run(DdlBuilder.RenameField(address, "zip", "code"));
        await live.Run(DdlBuilder.AlterOptions(view, view with { Comment = "it's sorted", Options = view.Options with { GcGraceSeconds = 5000 } }));
        var altered = await live.Session.ReadSchemaAsync();
        Assert.Equal(["street", "code", "Floor"], altered.Type(live.Keyspace, "address")!.Fields.Select(f => f.Name));
        Assert.Equal(("it's sorted", 5000), (altered.Table(live.Keyspace, "by_size")!.Comment, altered.Table(live.Keyspace, "by_size")!.Options.GcGraceSeconds));
        var places = await live.Run("SELECT places FROM shops");
        Assert.Contains("code: 5", CqlValue.ToDisplay(places.Rows[0][0], places.Columns[0].Type));

        var error = await Assert.ThrowsAnyAsync<Exception>(() => live.Run(DdlBuilder.CreateTable(shops)));
        Assert.Contains("exist", CqlErrors.Describe(error));
    }

    [Fact]
    public async Task Functions_and_aggregates_run_and_are_read_back()
    {
        var (server, ks) = (live.Session.Server, live.Keyspace);
        async Task<KeyspaceInfo> Read() => (await live.Session.ReadSchemaAsync()).Keyspace(ks)!;
        // The examples work as they are.
        foreach (var template in new[] { FunctionTemplates.Function(server, ks), FunctionTemplates.Aggregate(server, ks) })
            foreach (var statement in CqlScript.Split(template)) await live.Run(statement.Text);
        await live.Run("CREATE TABLE measured (id int PRIMARY KEY, a int, b int)");
        await live.Run("INSERT INTO measured (id, a, b) VALUES (1, 2, 5)");
        await live.Run("INSERT INTO measured (id, a) VALUES (2, 3)");
        Assert.Equal([null, 10], (await live.Run("SELECT area(a, b) FROM measured")).Rows.Select(r => r[0]).Order());
        Assert.Equal(2.5, (await live.Run("SELECT average(a) FROM measured")).Rows.Single()[0]);

        // Another of the same name, with types the server reports as frozen but does not accept so.
        await live.Run("CREATE TYPE box (w int, h int)");
        var language = server.IsScylla ? "lua" : "java";
        var body = server.IsScylla ? "return \"it's $$\"" : "return \"it's $$\";";
        FunctionInfo written = new(ks, "area", [("Box", CqlType.Parse("frozen<box>")), ("t", CqlType.Parse("frozen<tuple<int, text>>")), ("l", CqlType.Parse("list<int>"))], CqlType.Of("text"), language, body, true);
        await live.Run(DdlBuilder.CreateFunction(written));
        var functions = (await Read()).Functions;
        Assert.Equal(["area(box, tuple<int, text>, list<int>)", "area(int, int)", "average_final(tuple<int, bigint>)", "average_state(tuple<int, bigint>, int)"], functions.Select(f => f.Signature).Order(StringComparer.Ordinal));
        var read = functions.Single(f => f.Signature == written.Signature);
        Assert.Equal((body, language, true, "Box"), (read.Body, read.Language, read.CalledOnNull, read.Arguments[0].Name));
        Assert.Equal(["box", "tuple<int, text>", "list<int>"], read.Arguments.Select(a => a.Type.ToString())); // as they are written
        Assert.Equal("it's $$", (await live.Run("SELECT area({w: 1, h: 2}, (1, 'x'), [1]) FROM measured WHERE id = 1")).Rows.Single()[0]);

        // Each can be dropped without the other, and made again from what was read.
        await live.Run(DdlBuilder.DropFunction(read));
        Assert.Equal(3, (await Read()).Functions.Count);
        await live.Run(DdlBuilder.CreateFunction(read));
        await live.Run(DdlBuilder.DropFunction(read));

        var aggregate = (await Read()).Aggregates.Single();
        Assert.Equal(("average(int)", "(0, 0)", null), (aggregate.Signature, aggregate.InitialState, aggregate.ReduceFunction));
        Assert.All(aggregate.Calls(), c => Assert.Contains(functions, f => f.Signature == c.Signature));
        await live.Run(DdlBuilder.DropAggregate(aggregate));
        if (server.IsScylla)
        {
            await live.Run("CREATE FUNCTION average_merge(a tuple<int, bigint>, b tuple<int, bigint>) CALLED ON NULL INPUT RETURNS tuple<int, bigint> LANGUAGE lua AS $$ return {a[1] + b[1], a[2] + b[2]} $$");
            aggregate = aggregate with { ReduceFunction = "average_merge" };
        }
        await live.Run(DdlBuilder.CreateAggregate(aggregate));
        var again = (await Read()).Aggregates.Single();
        Assert.Equal(DdlBuilder.CreateAggregate(aggregate), DdlBuilder.CreateAggregate(again));
        Assert.Equal(2.5, (await live.Run("SELECT average(a) FROM measured")).Rows.Single()[0]);
        await live.Run(DdlBuilder.DropAggregate(again));
        foreach (var function in (await Read()).Functions) await live.Run(DdlBuilder.DropFunction(function));
        Assert.Empty((await Read()).Functions);
    }

    [Fact]
    public async Task Roles_of_a_server_without_authentication_are_explained_by_the_server()
    {
        try { Assert.NotEmpty(await RoleReader.RolesAsync(live.Session)); }
        catch (Exception e) when (e is not Xunit.Sdk.XunitException) { Assert.StartsWith("This server does not check logins", RoleReader.Explain(e)); }
    }

    [Fact]
    public async Task Every_storage_option_offered_is_accepted_and_read_back()
    {
        var server = live.Session.Server;
        await live.Run("CREATE TABLE stored (id int PRIMARY KEY, v int)");
        async Task<TableInfo> Alter(Func<TableOptions, TableOptions> change)
        {
            var before = await Table("stored");
            await live.Run(DdlBuilder.AlterOptions(before, before with { Options = change(before.Options) }));
            return await Table("stored");
        }
        var original = (await Table("stored")).Options;
        Assert.Contains(original.CompactionClass, server.CompactionStrategies);
        Assert.Contains(original.CompressionClass, server.Compressors);
        Assert.NotNull(original.GcGraceSeconds);
        Assert.NotNull(original.BloomFilterChance);

        // Each pair of settings is one the form offers for that strategy.
        var settings = new Dictionary<string, (string, string)[]>
        {
            ["SizeTieredCompactionStrategy"] = [("min_threshold", "5"), ("max_threshold", "20")],
            ["LeveledCompactionStrategy"] = [("sstable_size_in_mb", "200")],
            ["TimeWindowCompactionStrategy"] = [("compaction_window_size", "2"), ("compaction_window_unit", "HOURS")],
            ["UnifiedCompactionStrategy"] = [("scaling_parameters", "T4"), ("target_sstable_size", "1GiB")],
            ["IncrementalCompactionStrategy"] = [("sstable_size_in_mb", "500"), ("space_amplification_goal", "1.5")]
        };
        foreach (var strategy in server.CompactionStrategies)
        {
            var map = settings[strategy].Append(("class", strategy)).ToDictionary(s => s.Item1, s => s.Item2);
            var read = (await Alter(o => o with { Compaction = map })).Options;
            Assert.Equal(strategy, read.CompactionClass);
            foreach (var (key, value) in settings[strategy]) Assert.Equal(value, read.Compaction[key]);
        }
        var name = server.IsScylla ? "sstable_compression" : "class";
        foreach (var compressor in server.Compressors)
        {
            var read = (await Alter(o => o with { Compression = new Dictionary<string, string> { [name] = compressor, ["chunk_length_in_kb"] = "32" } })).Options;
            Assert.Equal((compressor, "32"), (read.CompressionClass, read.Compression["chunk_length_in_kb"]));
        }
        var off = server.IsScylla ? new Dictionary<string, string> { [name] = "" } : new Dictionary<string, string> { ["enabled"] = "false" };
        Assert.Null((await Alter(o => o with { Compression = off })).Options.CompressionClass);

        var last = await Alter(o => o with { Caching = new Dictionary<string, string>(o.Caching) { ["keys"] = "NONE", ["rows_per_partition"] = "10" }, GcGraceSeconds = 60, BloomFilterChance = 0.05 });
        Assert.Equal(("NONE", "10", 60, 0.05), (last.Options.Caching["keys"], last.Options.Caching["rows_per_partition"], last.Options.GcGraceSeconds, last.Options.BloomFilterChance));

        // What was read can be used to create another table.
        await live.Run(DdlBuilder.CreateTable(last with { Name = "stored_again", Options = last.Options with { Compression = off } }));
        Assert.Equal(last.Options.Compaction, (await Table("stored_again")).Options.Compaction);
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
