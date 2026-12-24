using CQLient.Core.Cql;
using CQLient.Core.Schema;
using CQLient.Core.Session;

namespace CQLient.Integration.Tests;

public sealed class CassandraRoleTests(SecuredCassandraServer live) : RoleTests(live), IClassFixture<SecuredCassandraServer>;
[Collection(ScyllaDbServer.OneAtATime)]
public sealed class ScyllaDbRoleTests(SecuredScyllaDbServer live) : RoleTests(live), IClassFixture<SecuredScyllaDbServer>;

/// <summary>Roles and permissions, on servers that enforce them.</summary>
public abstract class RoleTests(LiveServer live)
{
    private async Task<RoleInfo?> Role(string name) => (await RoleReader.RolesAsync(live.Session)).FirstOrDefault(r => r.Name == name);

    [Fact]
    public async Task Roles_are_created_altered_granted_and_dropped()
    {
        RoleInfo odd = new("Odd Role", false, true);
        await live.Run(RoleBuilder.Create(odd, "p'w"));
        await live.Run(RoleBuilder.Create(new("team", false, false), null));
        Assert.Equal(odd, await Role("Odd Role"));
        Assert.Equal(new("team", false, false), await Role("team"));
        Assert.True((await Role("cassandra"))!.IsSuperuser);

        await live.Run(RoleBuilder.GrantRole("team", "Odd Role"));
        Assert.Equal(["team"], await RoleReader.MembershipsAsync(live.Session, "Odd Role"));

        // Permissions say which role they come from, also when that is further away.
        await live.Run(RoleBuilder.Create(new("company", false, false), null));
        await live.Run(RoleBuilder.GrantRole("company", "team"));
        Resource all = new(ResourceKind.AllKeyspaces);
        foreach (var (role, permission) in new[] { ("Odd Role", "SELECT"), ("team", "SELECT"), ("company", "MODIFY") }) await live.Run(RoleBuilder.Grant(permission, all, role));
        Assert.Equal([new("Odd Role", all, "SELECT"), new("company", all, "MODIFY"), new("team", all, "SELECT")],
            (await RoleReader.PermissionsAsync(live.Session, "Odd Role")).OrderBy(p => p.Role, StringComparer.Ordinal));
        await live.Run(RoleBuilder.Revoke("SELECT", all, "Odd Role"));
        Assert.Equal(["company", "team"], (await RoleReader.PermissionsAsync(live.Session, "Odd Role")).Select(p => p.Role).Order());

        // The effect on others is as foretold: without the middle one, the first also loses the last.
        var graph = await RoleReader.GraphAsync(live.Session);
        Assert.Equal(["team"], graph.Members("company"));
        Assert.Equal(["Odd Role"], graph.Members("team"));
        Assert.Empty(graph.Unreadable);
        Assert.Equal(["Odd Role", "team"], graph.AllMembers("company"));
        Assert.Equal("Odd Role: team, company", string.Join("; ", graph.LossesOfDropping("team").Select(l => $"{l.Role}: {string.Join(", ", l.Roles)}")));
        await live.Run(RoleBuilder.Drop("team"));
        Assert.Empty(await RoleReader.PermissionsAsync(live.Session, "Odd Role"));
        await live.Run(RoleBuilder.Create(new("team", false, false), null));
        await live.Run(RoleBuilder.GrantRole("team", "Odd Role"));
        await using (var other = await live.ConnectAsync("Odd Role", "p'w")) Assert.NotEmpty((await RoleReader.GraphAsync(other)).Roles); // what it may not see is no error
        await live.Run(RoleBuilder.Drop("company"));
        await using (var session = await live.ConnectAsync("Odd Role", "p'w"))
        {
            // An ordinary user can connect and read the schema, and is told what it may not see.
            Assert.NotEmpty((await session.ReadSchemaAsync()).Keyspaces);
            Assert.Empty(await RoleReader.PermissionsAsync(session, "Odd Role"));
            Assert.Contains("authorized", CqlErrors.Describe(await Assert.ThrowsAnyAsync<Exception>(() => RoleReader.PermissionsAsync(session, "cassandra"))));
        }
        await live.Run(RoleBuilder.RevokeRole("team", "Odd Role"));
        Assert.Empty(await RoleReader.MembershipsAsync(live.Session, "Odd Role"));

        var changed = odd with { CanLogin = false, IsSuperuser = true };
        await live.Run(RoleBuilder.Alter(odd, changed, null));
        Assert.Equal(changed, await Role("Odd Role"));

        // Having a superuser makes a role one, although LIST ROLES does not say so.
        await live.Run(RoleBuilder.Create(new("deputy", false, true), "pw"));
        await live.Run(RoleBuilder.GrantRole("Odd Role", "deputy"));
        Assert.False((await Role("deputy"))!.IsSuperuser);
        Assert.Equal(["Odd Role"], (await RoleReader.GraphAsync(live.Session)).SuperusersOf("deputy"));
        await using (var session = await live.ConnectAsync("deputy", "pw")) await RoleReader.PermissionsAsync(session, "cassandra"); // which others may not
        await live.Run(RoleBuilder.Drop("deputy"));
        foreach (var name in new[] { "Odd Role", "team" }) await live.Run(RoleBuilder.Drop(name));
        Assert.Null(await Role("Odd Role"));
    }

    [Fact]
    public async Task Every_permission_offered_is_granted_read_back_and_revoked()
    {
        var (ks, server) = (live.Keyspace, live.Session.Server);
        await live.Run("CREATE TABLE \"OddT\" (id int PRIMARY KEY)");
        await live.Run("CREATE TYPE box (w int)");
        await live.Run($"CREATE FUNCTION \"F\"(a tuple<int, text>, b box) CALLED ON NULL INPUT RETURNS int LANGUAGE {(server.IsScylla ? "lua AS 'return 1'" : "java AS 'return 1;'")}");
        await live.Run(RoleBuilder.Create(new("Other One", false, false), null));
        await live.Run(RoleBuilder.Create(new("holder", false, false), null));
        var function = (await live.Session.ReadSchemaAsync()).Keyspace(ks)!.Functions.Single();
        Resource[] resources =
        [
            new(ResourceKind.AllKeyspaces), new(ResourceKind.Keyspace, ks), new(ResourceKind.Table, ks, "OddT"), new(ResourceKind.AllFunctions),
            new(ResourceKind.KeyspaceFunctions, ks), Resource.Of(function), new(ResourceKind.AllRoles), new(ResourceKind.Role, "", "Other One")
        ];
        foreach (var resource in resources)
        {
            var offered = Resource.PermissionsFor(resource.Kind, server);
            foreach (var permission in offered) await live.Run(RoleBuilder.Grant(permission, resource, "holder"));
            var one = await RoleReader.PermissionsAsync(live.Session, "holder");
            Assert.All(one, p => Assert.Equal(resource, p.Resource));
            Assert.Equal(offered.Order(), one.Select(p => p.Permission).Order());
            foreach (var (_, read, permission) in one) await live.Run(RoleBuilder.Revoke(permission, read, "holder"));
            Assert.Empty(await RoleReader.PermissionsAsync(live.Session, "holder"));

            // Nothing the server has was left out.
            await live.Run(RoleBuilder.Grant(RoleBuilder.AllPermissions, resource, "holder"));
            Assert.Equal(offered.Order(), (await RoleReader.PermissionsAsync(live.Session, "holder")).Select(p => p.Permission).Order());
            await live.Run(RoleBuilder.Revoke(RoleBuilder.AllPermissions, resource, "holder"));
            Assert.Empty(await RoleReader.PermissionsAsync(live.Session, "holder"));
        }
    }
}
