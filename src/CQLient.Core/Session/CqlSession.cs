using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using Cassandra;
using CQLient.Core.Cql;
using CQLient.Core.Schema;

namespace CQLient.Core.Session;

public interface ICqlSession : IAsyncDisposable
{
    ServerInfo Server { get; }
    Task<ResultPage> ExecuteAsync(QueryRequest request, CancellationToken ct = default);
    Task<SchemaSnapshot> ReadSchemaAsync(CancellationToken ct = default);
    /// <param name="kind">KEYSPACE, TABLE, MATERIALIZED VIEW, INDEX or TYPE.</param>
    Task<string> DescribeAsync(string kind, string keyspace, string? name = null, CancellationToken ct = default);
    Task<TraceInfo> ReadTraceAsync(Guid id, CancellationToken ct = default);
}

public static class CqlSessionExtensions
{
    /// <summary>Streams every page of a query without holding more than one in memory.</summary>
    public static async IAsyncEnumerable<ResultPage> ExecutePagesAsync(this ICqlSession session, QueryRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        do
        {
            var page = await session.ExecuteAsync(request, ct).ConfigureAwait(false);
            yield return page;
            request = request with { Page = page.NextPage };
        } while (request.Page is not null);
    }
}

public sealed class CqlSession : ICqlSession
{
    public static IReadOnlyList<string> ConsistencyLevels { get; } =
        ["LOCAL_ONE", "ONE", "TWO", "THREE", "QUORUM", "ALL", "LOCAL_QUORUM", "EACH_QUORUM", "ANY"];

    private readonly Cluster _cluster;
    // One driver session per keyspace, so a USE in one tab cannot redirect another tab's queries.
    private readonly ConcurrentDictionary<string, Lazy<Task<ISession>>> _sessions = new();

    public ServerInfo Server { get; private set; } = new("", "", "", []);

    private CqlSession(Cluster cluster) => _cluster = cluster;

    public static async Task<CqlSession> ConnectAsync(ConnectionProfile profile, string? password, CancellationToken ct = default)
    {
        var hosts = profile.ParseHosts();
        var endpoints = new List<IPEndPoint>();
        var names = new Dictionary<IPAddress, string>();
        foreach (var (host, port) in hosts)
        {
            // IPv4 first: container port mappings often listen on IPv4 only.
            var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            foreach (var address in addresses.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1))
            {
                endpoints.Add(new IPEndPoint(address, port));
                names.TryAdd(address, host);
            }
        }

        var builder = Cluster.Builder()
            .AddContactPoints(endpoints)
            .WithPort(hosts[0].Port)
            .WithApplicationName("CQLient")
            .WithTypeSerializers(DriverSerializers.Create())
            .WithSocketOptions(new SocketOptions().SetConnectTimeoutMillis(5000));
        if (profile.LocalDatacenter.Length > 0)
            builder.WithLoadBalancingPolicy(Policies.NewDefaultLoadBalancingPolicy(profile.LocalDatacenter));
        if (profile.NeedsPassword) builder.WithCredentials(profile.Username, password ?? "");
        if (profile.UseTls)
        {
            RemoteCertificateValidationCallback validate = (_, _, _, errors) => profile.TrustAnyCertificate || errors == SslPolicyErrors.None;
            builder.WithSSL(new SSLOptions(SslProtocols.None, false, validate)
                .SetHostNameResolver(ip => names.GetValueOrDefault(ip, ip.ToString())));
        }

        var session = new CqlSession(builder.Build());
        try
        {
            await session.InitializeAsync(ct).ConfigureAwait(false);
            return session;
        }
        catch
        {
            _ = Task.Run(session.DisposeAsync, CancellationToken.None);
            throw;
        }
    }

    private async Task InitializeAsync(CancellationToken ct)
    {
        var local = await ExecuteAsync(new("SELECT cluster_name, release_version, data_center FROM system.local"), ct).ConfigureAwait(false);
        var peers = await ExecuteAsync(new("SELECT data_center FROM system.peers"), ct).ConfigureAwait(false);
        var row = local.Rows[0];
        string product = "Cassandra", version = CqlValue.ToDisplay(row[1]);
        try
        {
            // This table exists only in ScyllaDB, which otherwise reports a compatible Cassandra version.
            var scylla = await ExecuteAsync(new("SELECT version FROM system.versions"), ct).ConfigureAwait(false);
            if (scylla.Rows.Count > 0) (product, version) = ("ScyllaDB", CqlValue.ToDisplay(scylla.Rows[0][0]));
        }
        catch (QueryValidationException) { }
        var datacenters = peers.Rows.Append([row[2]]).Select(r => CqlValue.ToDisplay(r[0])).Where(d => d.Length > 0).Distinct().Order().ToArray();
        Server = new ServerInfo(product, version, CqlValue.ToDisplay(row[0]), datacenters);
    }

    private async Task<ISession> SessionAsync(string? keyspace, CancellationToken ct)
    {
        var key = keyspace ?? "";
        var lazy = _sessions.GetOrAdd(key, k => new(() => Task.Run(() => k.Length == 0 ? _cluster.ConnectAsync() : _cluster.ConnectAsync(k))));
        try { return await lazy.Value.WaitAsync(ct).ConfigureAwait(false); }
        catch when (lazy.Value.IsFaulted)
        {
            _sessions.TryRemove(KeyValuePair.Create(key, lazy)); // allow a retry
            throw;
        }
    }

    public async Task<ResultPage> ExecuteAsync(QueryRequest request, CancellationToken ct = default)
    {
        var session = await SessionAsync(request.Keyspace, ct).ConfigureAwait(false);
        var statement = new SimpleStatement(request.Cql);
        statement.SetAutoPage(false).SetPageSize(request.PageSize).SetPagingState(request.Page)
            .SetReadTimeoutMillis((int)request.Timeout.TotalMilliseconds).EnableTracing(request.Tracing);
        if (request.Consistency is { } level)
            statement.SetConsistencyLevel(Enum.Parse<ConsistencyLevel>(level.Replace("_", ""), ignoreCase: true));

        var clock = Stopwatch.StartNew();
        // The protocol has no cancel: on cancellation we stop waiting, and the server finishes on its own.
        var rows = await session.ExecuteAsync(statement).WaitAsync(ct).ConfigureAwait(false);
        var elapsed = clock.Elapsed;

        var columns = (rows.Columns ?? []).Select(c => new ResultColumn(c.Name, DriverValues.ToType(c.TypeCode, c.TypeInfo), c.Keyspace, c.Table)).ToArray();
        var data = rows.Select(r => columns.Select((c, i) => DriverValues.Normalize(r.GetValue<object>(i), c.Type)).ToArray()).ToArray();
        return new ResultPage(columns, data)
        {
            NextPage = rows.PagingState,
            Elapsed = elapsed,
            Coordinator = rows.Info.QueriedHost?.ToString() ?? "",
            TraceId = request.Tracing ? rows.Info.QueryTrace?.TraceId : null,
            Warnings = rows.Info.Warnings ?? []
        };
    }

    public Task<SchemaSnapshot> ReadSchemaAsync(CancellationToken ct = default) => SchemaReader.ReadAsync(this, ct);

    public async Task<string> DescribeAsync(string kind, string keyspace, string? name = null, CancellationToken ct = default)
    {
        try
        {
            var target = name is null ? CqlName.Quote(keyspace) : CqlName.Quote(keyspace, name);
            var parts = new List<string>();
            await foreach (var page in this.ExecutePagesAsync(new($"DESCRIBE {kind} {target}"), ct).ConfigureAwait(false))
            {
                var index = page.Columns.ToList().FindIndex(c => c.Name == "create_statement");
                parts.AddRange(page.Rows.Select(r => CqlValue.ToDisplay(r[index]).Trim()));
            }
            return string.Join("\n\n", parts);
        }
        catch (SyntaxError)
        {
            // Cassandra before 4.0 has no server-side DESCRIBE.
            var schema = await ReadSchemaAsync(ct).ConfigureAwait(false);
            const string note = "-- Rebuilt from schema tables; storage options are not included.\n";
            if (name is not null && schema.Table(keyspace, name) is { } table) return note + DdlBuilder.Describe(table);
            if (kind == "TYPE" && name is not null && schema.Type(keyspace, name) is { } type) return note + DdlBuilder.CreateType(type);
            if (name is null && schema.Keyspace(keyspace) is { } ks)
                return note + string.Join("\n\n", ks.Types.Select(DdlBuilder.CreateType).Concat(ks.Tables.Concat(ks.Views).Select(DdlBuilder.Describe)));
            throw;
        }
    }

    public async Task<TraceInfo> ReadTraceAsync(Guid id, CancellationToken ct = default)
    {
        // Trace rows are written asynchronously after the query returns, so give them a moment.
        ResultPage summary;
        for (var attempt = 0; ; attempt++)
        {
            summary = await ExecuteAsync(new($"SELECT coordinator, duration FROM system_traces.sessions WHERE session_id = {id}"), ct).ConfigureAwait(false);
            if ((summary.Rows.Count > 0 && summary.Rows[0][1] is not null) || attempt == 9) break;
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        var events = await ExecuteAsync(new($"SELECT source_elapsed, activity, source, thread FROM system_traces.events WHERE session_id = {id}") { PageSize = 5000 }, ct).ConfigureAwait(false);
        var row = summary.Rows.FirstOrDefault();
        return new TraceInfo(id, CqlValue.ToDisplay(row?[0]), row?[1] is int us ? TimeSpan.FromMicroseconds(us) : null,
            events.Rows.Select(r => new TraceEvent(TimeSpan.FromMicroseconds(r[0] is int e ? e : 0),
                CqlValue.ToDisplay(r[1]), CqlValue.ToDisplay(r[2]), CqlValue.ToDisplay(r[3]))).ToArray());
    }

    public async ValueTask DisposeAsync() => await _cluster.ShutdownAsync().ConfigureAwait(false);
}

public static class CqlErrors
{
    /// <summary>Whether a write that failed this way may still take effect.</summary>
    public static bool IsUncertain(Exception error) => error is OperationTimedOutException or WriteTimeoutException || error.Message.Contains("write_timeout_exception");

    /// <summary>A message fit for the user: unwraps aggregates and lists what each unreachable host answered.</summary>
    public static string Describe(Exception error) => error switch
    {
        AggregateException { InnerException: { } inner } => Describe(inner),
        NoHostAvailableException { Errors.Count: > 0 } none =>
            "Could not reach any host.\n" + string.Join("\n", none.Errors.Select(e => $"{e.Key}: {Describe(e.Value)}")),
        OperationTimedOutException => "Timed out waiting for the server. The statement may still be running there.",
        OperationCanceledException => "Cancelled. The server may still finish the statement.",
        SocketException { SocketErrorCode: SocketError.HostNotFound } => "Host name not found.",
        _ when error is ReadTimeoutException || error.Message.Contains("read_timeout_exception") =>
            "The server reached its own time limit for this query. Narrow it down, or on ScyllaDB add USING TIMEOUT 60s to the end.\n" + error.Message,
        _ => error.Message
    };
}
