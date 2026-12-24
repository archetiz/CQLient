using Cassandra;
using CQLient.Core.Cql;
using CQLient.Core.Session;

namespace CQLient.Core.Schema;

public sealed record RoleInfo(string Name, bool IsSuperuser, bool CanLogin);

/// <param name="Role">Who it was granted to: the role asked about, or one it has.</param>
public sealed record RolePermission(string Role, Resource Resource, string Permission);

/// <summary>What a role loses when another is dropped or taken away.</summary>
/// <param name="Roles">The roles it no longer has, directly or through others.</param>
public sealed record RoleLoss(string Role, IReadOnlyList<string> Roles, bool LosesSuperuser);

/// <summary>Which roles have which others.</summary>
/// <param name="Granted">For each role, those granted to it directly.</param>
/// <param name="Unreadable">Roles whose own roles the current user may not see.</param>
public sealed record RoleGraph(IReadOnlyList<RoleInfo> Roles, IReadOnlyDictionary<string, IReadOnlyList<string>> Granted, IReadOnlyList<string> Unreadable)
{
    public static readonly RoleGraph Empty = new([], new Dictionary<string, IReadOnlyList<string>>(), []);

    /// <summary>The roles that this one was granted to directly.</summary>
    public IReadOnlyList<string> Members(string role) => Granted.Where(g => g.Value.Contains(role)).Select(g => g.Key).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Every role that has this one, directly or through others.</summary>
    public IReadOnlyList<string> AllMembers(string role) => Granted.Keys.Where(r => r != role && Reach(r, (_, _) => true).Contains(role)).Order(StringComparer.Ordinal).ToArray();

    /// <summary>The superusers among the roles this one has. Having one makes it a superuser as well.</summary>
    public IReadOnlyList<string> SuperusersOf(string role)
    {
        var has = Reach(role, (_, _) => true);
        return Roles.Where(r => r.IsSuperuser && has.Contains(r.Name)).Select(r => r.Name).ToArray();
    }

    /// <summary>The roles that are superusers only because they have this one.</summary>
    public IReadOnlyList<string> SuperusersOnlyThrough(string role) =>
        Roles.Where(r => !r.IsSuperuser && r.Name != role && SuperusersOf(r.Name) is [var only] && only == role).Select(r => r.Name).ToArray();

    public IReadOnlyList<RoleLoss> LossesOfDropping(string role) => Losses((from, to) => from != role && to != role, role);
    /// <param name="from">The role that has it now.</param>
    public IReadOnlyList<RoleLoss> LossesOfRevoking(string granted, string from) => Losses((a, b) => !(a == from && b == granted), null);

    private IReadOnlyList<RoleLoss> Losses(Func<string, string, bool> remains, string? dropped)
    {
        var supers = Roles.Where(r => r.IsSuperuser).Select(r => r.Name).ToHashSet();
        var result = new List<RoleLoss>();
        foreach (var role in Granted.Keys.Where(r => r != dropped).Order(StringComparer.Ordinal))
        {
            var (before, after) = (Reach(role, (_, _) => true), Reach(role, remains));
            // Something may still be reached another way, and is then not lost.
            var lost = before.Except(after).ToArray();
            if (lost.Length > 0) result.Add(new(role, lost, !supers.Contains(role) && before.Overlaps(supers) && !after.Overlaps(supers)));
        }
        return result;
    }

    /// <summary>The roles this one has, nearest first.</summary>
    private HashSet<string> Reach(string role, Func<string, string, bool> remains)
    {
        var found = new HashSet<string>();
        var next = new Queue<string>([role]);
        while (next.TryDequeue(out var from))
            foreach (var to in Granted.GetValueOrDefault(from, []))
                if (to != role && remains(from, to) && found.Add(to)) next.Enqueue(to);
        return found;
    }
}

public enum ResourceKind { AllKeyspaces, Keyspace, Table, AllFunctions, KeyspaceFunctions, Function, AllRoles, Role, KeyspaceTables, Other }

/// <summary>What a permission applies to.</summary>
/// <param name="Name">The table or role; for a function its signature as CQL, quoted where needed; for Other the server's own text.</param>
public sealed record Resource(ResourceKind Kind, string Keyspace = "", string Name = "")
{
    public static Resource Of(FunctionInfo function) =>
        new(ResourceKind.Function, function.Keyspace, FunctionInfo.SignatureOf(CqlName.Quote(function.Name), function.Arguments.Select(a => a.Type)));

    /// <summary>How GRANT and REVOKE name it, or null for a kind this app does not know.</summary>
    public string? ToCql() => Kind switch
    {
        ResourceKind.AllKeyspaces => "ALL KEYSPACES",
        ResourceKind.Keyspace => "KEYSPACE " + CqlName.Quote(Keyspace),
        ResourceKind.KeyspaceTables => "ALL TABLES IN KEYSPACE " + CqlName.Quote(Keyspace),
        ResourceKind.Table => "TABLE " + CqlName.Quote(Keyspace, Name),
        ResourceKind.AllFunctions => "ALL FUNCTIONS",
        ResourceKind.KeyspaceFunctions => "ALL FUNCTIONS IN KEYSPACE " + CqlName.Quote(Keyspace),
        ResourceKind.Function => $"FUNCTION {CqlName.Quote(Keyspace)}.{Name}",
        ResourceKind.AllRoles => "ALL ROLES",
        ResourceKind.Role => "ROLE " + CqlName.Quote(Name),
        _ => null
    };

    public string Label => Kind switch
    {
        ResourceKind.AllKeyspaces => "All keyspaces", ResourceKind.Keyspace => $"Keyspace {Keyspace}", ResourceKind.KeyspaceTables => $"All tables in {Keyspace}",
        ResourceKind.Table => $"Table {Keyspace}.{Name}", ResourceKind.AllFunctions => "All functions", ResourceKind.KeyspaceFunctions => $"All functions in {Keyspace}",
        ResourceKind.Function => $"Function {Keyspace}.{Name}", ResourceKind.AllRoles => "All roles", ResourceKind.Role => $"Role {Name}", _ => Name
    };

    /// <summary>Reads what LIST PERMISSIONS shows, such as &lt;table shop.orders&gt;. The servers do not quote names of tables and roles there.</summary>
    public static Resource Parse(string text)
    {
        var other = new Resource(ResourceKind.Other, "", text);
        if (text is not ['<', .. var inside, '>']) return other;
        switch (inside)
        {
            case "all keyspaces": return new(ResourceKind.AllKeyspaces);
            case "all functions": return new(ResourceKind.AllFunctions);
            case "all roles": return new(ResourceKind.AllRoles);
        }
        string? After(string prefix) => inside.StartsWith(prefix, StringComparison.Ordinal) && inside.Length > prefix.Length ? inside[prefix.Length..] : null;
        if (After("all functions in ") is { } functions) return new(ResourceKind.KeyspaceFunctions, Stored(functions));
        if (After("all tables in ") is { } tables) return new(ResourceKind.KeyspaceTables, Stored(tables));
        if (After("keyspace ") is { } keyspace) return new(ResourceKind.Keyspace, Stored(keyspace));
        if (After("role ") is { } role) return new(ResourceKind.Role, "", role);
        // Names of keyspaces and tables cannot contain a dot.
        if (After("table ") is { } table && table.IndexOf('.') is > 0 and var dot) return new(ResourceKind.Table, Stored(table[..dot]), Stored(table[(dot + 1)..]));
        if (After("function ") is { } function && function.IndexOf('.') is > 0 and var split && ParseSignature(function[(split + 1)..]) is { } signature)
            return new(ResourceKind.Function, Stored(function[..split]), signature);
        return other;
    }

    /// <summary>ScyllaDB quotes some names here and Cassandra none, so without quotes the name is already as stored.</summary>
    private static string Stored(string name) => name.StartsWith('"') ? CqlName.Unquote(name) : name;

    private static string? ParseSignature(string text)
    {
        var open = text.StartsWith('"') ? text.IndexOf("\"(", StringComparison.Ordinal) + 1 : text.IndexOf('(');
        if (open <= 0 || !text.EndsWith(')')) return null;
        var arguments = text[(open + 1)..^1];
        try
        {
            // A tuple's arguments are such a list too, so its parser splits this one.
            var types = arguments.Trim().Length == 0 ? [] : CqlType.Parse($"tuple<{arguments}>").Args;
            return FunctionInfo.SignatureOf(CqlName.Quote(Stored(text[..open])), types);
        }
        catch (FormatException) { return null; }
    }

    /// <summary>The permissions this server knows for a kind of resource.</summary>
    public static IReadOnlyList<string> PermissionsFor(ResourceKind kind, ServerInfo server) => kind switch
    {
        ResourceKind.AllKeyspaces or ResourceKind.Keyspace or ResourceKind.KeyspaceTables => ["SELECT", "MODIFY", "CREATE", "ALTER", "DROP", "AUTHORIZE", .. server.HasMasking ? Masking : []],
        ResourceKind.Table => ["SELECT", "MODIFY", "ALTER", "DROP", "AUTHORIZE", .. server.HasMasking ? Masking : []],
        ResourceKind.AllFunctions or ResourceKind.KeyspaceFunctions => ["EXECUTE", "CREATE", "ALTER", "DROP", "AUTHORIZE"],
        ResourceKind.Function => ["EXECUTE", "ALTER", "DROP", "AUTHORIZE"],
        ResourceKind.AllRoles => ["DESCRIBE", "CREATE", "ALTER", "DROP", "AUTHORIZE"],
        // ScyllaDB has DESCRIBE only on all roles together.
        ResourceKind.Role => [.. server.IsScylla ? Array.Empty<string>() : ["DESCRIBE"], "ALTER", "DROP", "AUTHORIZE"],
        _ => []
    };
    private static readonly string[] Masking = ["UNMASK", "SELECT_MASKED"];
}

public static class RoleBuilder
{
    public const string AllPermissions = "ALL PERMISSIONS";

    /// <param name="password">Null or empty for none.</param>
    public static string Create(RoleInfo role, string? password)
    {
        if (role.Name.Length == 0) throw new FormatException("Enter a role name.");
        return $"CREATE ROLE {CqlName.Quote(role.Name)} WITH {string.Join(" AND ", Password(password).Concat([Login(role), Superuser(role)]))};";
    }

    /// <summary>Sets only what differs.</summary>
    /// <param name="password">Null or empty to keep the current one.</param>
    public static string Alter(RoleInfo role, RoleInfo changed, string? password)
    {
        var with = Password(password).ToList();
        if (changed.CanLogin != role.CanLogin) with.Add(Login(changed));
        if (changed.IsSuperuser != role.IsSuperuser) with.Add(Superuser(changed));
        if (with.Count == 0) throw new FormatException("Nothing has been changed yet.");
        return $"ALTER ROLE {CqlName.Quote(role.Name)} WITH {string.Join(" AND ", with)};";
    }

    private static string[] Password(string? password) => string.IsNullOrEmpty(password) ? [] : ["PASSWORD = " + CqlName.QuoteText(password)];
    private static string Login(RoleInfo role) => "LOGIN = " + (role.CanLogin ? "true" : "false");
    private static string Superuser(RoleInfo role) => "SUPERUSER = " + (role.IsSuperuser ? "true" : "false");

    public static string Drop(string role) => $"DROP ROLE {CqlName.Quote(role)};";
    public static string GrantRole(string granted, string to) => $"GRANT {CqlName.Quote(granted)} TO {CqlName.Quote(to)};";
    public static string RevokeRole(string granted, string from) => $"REVOKE {CqlName.Quote(granted)} FROM {CqlName.Quote(from)};";
    public static string Grant(string permission, Resource on, string to) => $"GRANT {Named(permission)} ON {Target(on)} TO {CqlName.Quote(to)};";
    public static string Revoke(string permission, Resource on, string from) => $"REVOKE {Named(permission)} ON {Target(on)} FROM {CqlName.Quote(from)};";

    private static string Named(string permission) => permission == AllPermissions ? permission : permission + " PERMISSION";
    private static string Target(Resource on) => on.ToCql() ?? throw new FormatException($"{on.Name} cannot be changed here.");
}

/// <summary>Reads roles with LIST, which works alike on both servers and respects what the current user may see.</summary>
public static class RoleReader
{
    public static async Task<IReadOnlyList<RoleInfo>> RolesAsync(ICqlSession session, CancellationToken ct = default) => await ListAsync(session, "LIST ROLES", ct).ConfigureAwait(false);

    /// <summary>What to tell the user when the server has roles or permissions turned off, else null.</summary>
    public static string? Explain(Exception error)
    {
        var message = CqlErrors.Describe(error);
        if (message.Contains("not anonymous"))
            return "This server does not check logins: it accepts any user name and password and treats everyone as anonymous, so there are no roles to manage. "
                + "To use roles, turn on authentication and authorization in the server's configuration (authenticator and authorizer).";
        return HasNoPermissions(error) ? "This server checks logins but not permissions, so every role that can log in may do everything. "
            + "To use permissions, turn on authorization in the server's configuration (authorizer)." : null;
    }

    public static bool HasNoPermissions(Exception error) => CqlErrors.Describe(error).Contains("AllowAllAuthorizer");

    /// <summary>The roles granted to this one directly.</summary>
    public static async Task<IReadOnlyList<string>> MembershipsAsync(ICqlSession session, string role, CancellationToken ct = default) =>
        (await ListAsync(session, $"LIST ROLES OF {CqlName.Quote(role)} NORECURSIVE", ct).ConfigureAwait(false)).Select(r => r.Name).Where(n => n != role).ToArray();

    /// <summary>Asks for each role what it has, as LIST cannot tell who has a given role.</summary>
    public static async Task<RoleGraph> GraphAsync(ICqlSession session, CancellationToken ct = default)
    {
        var roles = await RolesAsync(session, ct).ConfigureAwait(false);
        using var limit = new SemaphoreSlim(8);
        var read = await Task.WhenAll(roles.Select(async role =>
        {
            await limit.WaitAsync(ct).ConfigureAwait(false);
            try { return (role.Name, Has: (IReadOnlyList<string>?)await MembershipsAsync(session, role.Name, ct).ConfigureAwait(false)); }
            catch (UnauthorizedException) { return (role.Name, Has: (IReadOnlyList<string>?)null); }
            finally { limit.Release(); }
        })).ConfigureAwait(false);
        return new(roles, read.Where(r => r.Has is not null).ToDictionary(r => r.Name, r => r.Has!), read.Where(r => r.Has is null).Select(r => r.Name).ToArray());
    }

    /// <summary>The permissions of this role, including those it has through other roles, directly or not.</summary>
    public static async Task<IReadOnlyList<RolePermission>> PermissionsAsync(ICqlSession session, string role, CancellationToken ct = default)
    {
        var page = await session.ExecuteAsync(new($"LIST ALL PERMISSIONS OF {CqlName.Quote(role)}"), ct).ConfigureAwait(false);
        return page.Rows.Select(r => new RolePermission(Cell(page, r, "role") as string ?? role, Resource.Parse(Cell(page, r, "resource") as string ?? ""), Cell(page, r, "permission") as string ?? "")).ToArray();
    }

    private static async Task<IReadOnlyList<RoleInfo>> ListAsync(ICqlSession session, string cql, CancellationToken ct)
    {
        var page = await session.ExecuteAsync(new(cql), ct).ConfigureAwait(false);
        return page.Rows.Select(r => new RoleInfo(Cell(page, r, "role") as string ?? "", Cell(page, r, "super") is true, Cell(page, r, "login") is true))
            .OrderBy(r => r.Name, StringComparer.Ordinal).ToArray();
    }

    // The columns differ between servers.
    private static object? Cell(ResultPage page, object?[] row, string column)
    {
        for (var i = 0; i < page.Columns.Count; i++) if (page.Columns[i].Name == column) return row[i];
        return null;
    }
}
