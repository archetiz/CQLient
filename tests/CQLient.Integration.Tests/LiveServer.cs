using CQLient.Core.Schema;
using CQLient.Core.Session;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Testcontainers.Cassandra;

namespace CQLient.Integration.Tests;

/// <summary>A server in a container of its own, with an empty keyspace and a session.</summary>
/// <param name="user">The superuser's name and password, if the server asks for one.</param>
public abstract class LiveServer(bool isScylla, CassandraContainer container, string user = "") : IAsyncLifetime
{
    public string Keyspace => "cqlient_test";
    public CqlSession Session { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        try { await container.StartAsync(); }
        catch (TimeoutException e)
        {
            var (output, errors) = await container.GetLogsAsync();
            throw new InvalidOperationException($"{GetType().Name} did not start. Its last messages:\n" + string.Join('\n', (output + errors).Split('\n').TakeLast(15)), e);
        }
        // A superuser is created shortly after the server starts to listen.
        for (var attempt = 0; Session is null; attempt++)
            try { Session = await ConnectAsync(user, user); }
            catch (Exception) when (user.Length > 0 && attempt < 60) { await Task.Delay(500); }
        Assert.Equal(isScylla, Session.Server.IsScylla);
        var dcs = Session.Server.Datacenters.ToDictionary(d => d, _ => 1);
        // This ScyllaDB build has no counters, views or indexes on tablets, so test them on vnodes.
        await Run(DdlBuilder.Keyspace(Keyspace, dcs, 1, true, isScylla ? TabletMode.Disabled : TabletMode.ServerDefault));
    }

    public Task<CqlSession> ConnectAsync(string name, string password) => CqlSession.ConnectAsync(new ConnectionProfile
    {
        Hosts = $"{container.Hostname}:{container.GetMappedPublicPort(CassandraBuilder.CqlPort)}", Username = name
    }, password);

    public Task<ResultPage> Run(string cql) => Session.ExecuteAsync(new(cql) { Keyspace = cql.Contains("KEYSPACE") ? null : Keyspace });

    public virtual async ValueTask DisposeAsync()
    {
        if (Session is not null) await Session.DisposeAsync();
        await container.DisposeAsync();
    }

    // The time limit does not include downloading the image.
    protected static IWaitForContainerOS Logged(string message) =>
        Wait.ForUnixContainer().UntilMessageIsLogged(message, o => o.WithTimeout(TimeSpan.FromMinutes(2)));
}

public sealed class CassandraServer() : LiveServer(false, new CassandraBuilder("cassandra:5.0")
    // Views are off by default in Cassandra 5. The first two options are the module's own, which this variable replaces;
    // the last skips a disk flush after each schema change.
    .WithEnvironment("JVM_OPTS", "-Dcassandra.skip_wait_for_gossip_to_settle=0 -Dcassandra.initial_token=0"
        + " -Dcassandra.config.allow_system_properties=true -Dcassandra.settings.materialized_views_enabled=true"
        + " -Dcassandra.settings.user_defined_functions_enabled=true"
        + " -Dcassandra.unsafesystem=true")
    .WithEnvironment("MAX_HEAP_SIZE", "512M")
    .WithTmpfsMount("/var/lib/cassandra")
    .WithWaitStrategy(Logged("Startup complete"))
    .Build());

public sealed class ScyllaDbServer : LiveServer
{
    /// <summary>The collection of all classes that start a ScyllaDB. Two at once can use up the kernel's AIO slots.</summary>
    public const string OneAtATime = "ScyllaDB";

    private readonly INetwork _network;
    private readonly IContainer _vectorSearch;

    public ScyllaDbServer() : this(new NetworkBuilder().Build()) { }

    private ScyllaDbServer(INetwork network) : base(true, new CassandraBuilder("scylladb/scylla")
    .WithNetwork(network).WithNetworkAliases("scylla")
    // By default ScyllaDB takes every core and most of the memory. The epoll backend needs far fewer of the kernel's
    // AIO slots (fs.aio-max-nr), which another ScyllaDB container on the same machine may have nearly used up.
    .WithCommand("--smp", "1", "--memory", "768M", "--overprovisioned", "1", "--developer-mode", "1", "--reactor-backend", "epoll",
        "--vector-store-primary-uri", "http://vector-search:6080", "--enable-user-defined-functions", "1", "--experimental-features", "udf")
    .WithWaitStrategy(Logged("initialization completed"))
    .Build())
    {
        _network = network;
        _vectorSearch = new ContainerBuilder("scylladb/vector-store").WithNetwork(network).WithNetworkAliases("vector-search")
            .WithEnvironment("VECTOR_STORE_URI", "0.0.0.0:6080").WithEnvironment("VECTOR_STORE_SCYLLADB_URI", "scylla:9042").Build();
    }

    /// <summary>Starts the separate service that ScyllaDB asks for nearest neighbours. It indexes in the background.</summary>
    public Task StartVectorSearchAsync() => _vectorSearch.StartAsync();

    public override async ValueTask DisposeAsync()
    {
        await _vectorSearch.DisposeAsync();
        await base.DisposeAsync();
        await _network.DisposeAsync();
    }
}

/// <summary>Asks for a password and checks permissions, which the servers above do not.</summary>
public sealed class SecuredCassandraServer() : LiveServer(false, new CassandraBuilder("cassandra:5.0")
    .WithEntrypoint("bash", "-c", "sed -i 's/AllowAllAuthenticator/PasswordAuthenticator/; s/AllowAllAuthorizer/CassandraAuthorizer/' /etc/cassandra/cassandra.yaml && exec docker-entrypoint.sh cassandra -f")
    .WithEnvironment("JVM_OPTS", "-Dcassandra.skip_wait_for_gossip_to_settle=0 -Dcassandra.initial_token=0 -Dcassandra.superuser_setup_delay_ms=0"
        + " -Dcassandra.config.allow_system_properties=true -Dcassandra.settings.user_defined_functions_enabled=true -Dcassandra.unsafesystem=true")
    .WithEnvironment("MAX_HEAP_SIZE", "512M")
    .WithTmpfsMount("/var/lib/cassandra")
    .WithWaitStrategy(Logged("Startup complete"))
    .Build(), "cassandra");

public sealed class SecuredScyllaDbServer() : LiveServer(true, new CassandraBuilder("scylladb/scylla")
    // There is no superuser by default. This is the hash of "cassandra"; the image passes it through a shell, hence the backslashes.
    .WithCommand("--smp", "1", "--memory", "768M", "--overprovisioned", "1", "--developer-mode", "1", "--reactor-backend", "epoll",
        "--enable-user-defined-functions", "1", "--experimental-features", "udf", "--authenticator", "PasswordAuthenticator", "--authorizer", "CassandraAuthorizer",
        "--auth-superuser-name", "cassandra", "--auth-superuser-salted-password",
        @"\$6\$cqlienttest\$FtiwfaUlHMXY/gBDvNH9/cJcPrAMWOw67L9oFAKuvYAJ/LtMXkae/WAWxaQ9ORBFjwi0n5mybsvyKHlQZ0MED.")
    .WithWaitStrategy(Logged("initialization completed"))
    .Build(), "cassandra");
