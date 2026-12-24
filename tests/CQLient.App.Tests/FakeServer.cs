using CQLient.Core.Cql;
using CQLient.Core.Data;
using CQLient.Core.Schema;
using CQLient.Core.Session;

namespace CQLient.App.Tests;

/// <summary>
/// Stands in for a server. It hands out the given schema and rows, records what it is asked to run, and does not interpret
/// CQL: anything beyond plain columns of a whole table needs a <see cref="Reply(string, object?[][], ResultColumn[])"/>.
/// What real servers do is covered by CQLient.Integration.Tests.
/// </summary>
public sealed class FakeServer(SchemaSnapshot schema) : ICqlSession
{
    public static readonly ResultPage Done = new([], []);
    private readonly List<(string Part, bool SelectOnly, Func<QueryRequest, ResultPage> Answer)> _replies = [];

    public ServerInfo Server { get; set; } = new("ScyllaDB", "1", "test", ["dc1"]);
    public SchemaSnapshot Schema { get; set; } = schema;
    /// <summary>Whole rows by table name, in the order of the table's columns.</summary>
    public Dictionary<string, object?[][]> Rows { get; } = [];
    public List<QueryRequest> Requests { get; } = [];
    public IEnumerable<string> Executed => Requests.Select(r => r.Cql);

    /// <summary>Answers statements containing <paramref name="part"/>; the latest matching reply wins.</summary>
    public void Reply(string part, Action effect) => _replies.Add((part, false, _ => { effect(); return Done; }));
    /// <param name="columns">Leave out when the statement selects plain columns; the rows are then whole rows of its table.</param>
    public void Reply(string part, object?[][] rows, params ResultColumn[] columns) => _replies.Add((part, columns.Length == 0, r => Page(r, rows, columns)));
    public void ReplyApplied(string part, bool applied) => Reply(part, [[applied]], new ResultColumn("[applied]", CqlType.Of("boolean")));

    /// <summary>Changes the first keyspace, as DDL would.</summary>
    public void Change(Func<KeyspaceInfo, KeyspaceInfo> change) => Schema = new([change(Schema.Keyspaces[0]), .. Schema.Keyspaces.Skip(1)]);
    public void Add(TableInfo table) => Change(k => k with { Tables = [.. k.Tables, table] });
    public void Replace(TableInfo table) => Change(k => k with { Tables = k.Tables.Select(t => t.Name == table.Name ? table : t).ToArray() });

    /// <summary>When set, every query returns pages with this many rows; <see cref="Gate"/> holds back all but the first.</summary>
    public int[]? Pages { get; set; }
    public TaskCompletionSource Gate { get; } = new();

    public async Task<ResultPage> ExecuteAsync(QueryRequest request, CancellationToken ct = default)
    {
        Requests.Add(request);
        if (Pages is { } pages)
        {
            var index = request.Page is { } p ? BitConverter.ToInt32(p) : 0;
            if (index > 0) await Gate.Task.WaitAsync(ct);
            return new(Columns(request, Table(request)), Enumerable.Range(0, pages[index]).Select(i => new object?[] { index * 1000 + i, "x" }).ToArray())
                { NextPage = index + 1 < pages.Length ? BitConverter.GetBytes(index + 1) : null };
        }
        var isSelect = CqlScript.Split(request.Cql)[0].IsSelect;
        if (_replies.FindLast(r => request.Cql.Contains(r.Part) && (isSelect || !r.SelectOnly)) is { Answer: { } answer }) return answer(request);
        if (!isSelect) return Done;
        if (request.Cql.Contains(" WHERE ") || request.Cql.Contains(" GROUP BY ")) throw NoReply(request);
        return Page(request, Rows.GetValueOrDefault(Table(request).Name, []), []);
    }

    private static NotSupportedException NoReply(QueryRequest request) => new($"The test has no reply for: {request.Cql}");
    private TableInfo Table(QueryRequest request) => CqlCompletion.FindTable(request.Cql, Schema, request.Keyspace) ?? throw NoReply(request);

    private static ResultColumn[] Columns(QueryRequest request, TableInfo table)
    {
        var list = request.Cql["SELECT ".Length..request.Cql.IndexOf(" FROM ", StringComparison.Ordinal)];
        var columns = list == "*" ? table.Columns : list.Split(',').Select(n => table.Column(n.Trim()) ?? throw NoReply(request));
        return columns.Select(c => new ResultColumn(c.Name, c.Type, table.Keyspace, table.Name)).ToArray();
    }

    private ResultPage Page(QueryRequest request, object?[][] rows, ResultColumn[] columns)
    {
        if (columns.Length == 0)
        {
            var table = Table(request);
            columns = Columns(request, table);
            var places = columns.Select(c => table.Columns.ToList().FindIndex(t => t.Name == c.Name)).ToArray();
            rows = rows.Select(r => places.Select(i => r[i]).ToArray()).ToArray();
        }
        if (SelectText.Limit(request.Cql) is { } limit) rows = rows.Take(limit).ToArray();
        var start = request.Page is { } p ? BitConverter.ToInt32(p) : 0;
        var end = start + request.PageSize;
        return new(columns, rows.Skip(start).Take(request.PageSize).ToArray())
            { NextPage = end < rows.Length ? BitConverter.GetBytes(end) : null, TraceId = request.Tracing ? Guid.NewGuid() : null };
    }

    public Task<SchemaSnapshot> ReadSchemaAsync(CancellationToken ct = default) => Task.FromResult(Schema);
    public Task<string> DescribeAsync(string kind, string keyspace, string? name = null, CancellationToken ct = default) =>
        Task.FromResult(name is not null && Schema.Table(keyspace, name) is { } table ? DdlBuilder.Describe(table) : $"CREATE {kind} {keyspace}.{name} …;");
    public Task<TraceInfo> ReadTraceAsync(Guid id, CancellationToken ct = default) => Task.FromResult(new TraceInfo(id, "10.0.0.1", TimeSpan.FromMilliseconds(2),
        [new(TimeSpan.Zero, "Parsing a statement", "10.0.0.1", "shard 0"), new(TimeSpan.FromMilliseconds(2), "Done processing", "10.0.0.1", "shard 0")]));
    public ValueTask DisposeAsync() => default;
}
