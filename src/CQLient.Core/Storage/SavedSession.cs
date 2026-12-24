using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CQLient.Core.Cql;

namespace CQLient.Core.Storage;

/// <summary>Identifies a connection without its settings, so a session file never holds credentials.</summary>
public sealed record SavedConnection(Guid Id, string Name, string Hosts);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "Kind")]
[JsonDerivedType(typeof(SavedQueryTab), "Query")]
[JsonDerivedType(typeof(SavedTableTab), "Table")]
[JsonDerivedType(typeof(SavedTypeTab), "Type")]
[JsonDerivedType(typeof(SavedIndexTab), "Index")]
[JsonDerivedType(typeof(SavedFunctionTab), "Function")]
[JsonDerivedType(typeof(SavedAggregateTab), "Aggregate")]
[JsonDerivedType(typeof(SavedRolesTab), "Roles")]
public abstract record SavedTab(SavedConnection Connection);

/// <param name="IsUnsaved">The text was neither run nor saved to a file of the user's; only the last session records this.</param>
public sealed record SavedQueryTab(SavedConnection Connection, string Title, string? Keyspace, string Text, int Caret,
    string Consistency, bool Tracing, decimal? Limit, bool IsUnsaved = false) : SavedTab(Connection);

public sealed record SavedFilter(string Column, string Operator, string Value);

/// <param name="Text">The editor's text, which may not have been run.</param>
/// <param name="Executed">The statement behind the grid.</param>
/// <param name="IsFilterQuery">Whether the filter bar wrote <paramref name="Executed"/>.</param>
public sealed record SavedTableTab(SavedConnection Connection, string Keyspace, string Table, string Text, int Caret, string Executed,
    bool IsFilterQuery, IReadOnlyList<SavedFilter> Filters, decimal? Limit, bool UseConditions, bool UseBatch = false) : SavedTab(Connection);

/// <summary>A schema object without rows. Its content is read from the server again.</summary>
public abstract record SavedObjectTab(SavedConnection Connection, string Keyspace, string Name) : SavedTab(Connection);
public sealed record SavedTypeTab(SavedConnection Connection, string Keyspace, string Name) : SavedObjectTab(Connection, Keyspace, Name);
public sealed record SavedIndexTab(SavedConnection Connection, string Keyspace, string Name) : SavedObjectTab(Connection, Keyspace, Name);
/// <param name="Name">The signature, e.g. area(int, int).</param>
public sealed record SavedFunctionTab(SavedConnection Connection, string Keyspace, string Name) : SavedObjectTab(Connection, Keyspace, Name);
/// <param name="Name">The signature, e.g. average(int).</param>
public sealed record SavedAggregateTab(SavedConnection Connection, string Keyspace, string Name) : SavedObjectTab(Connection, Keyspace, Name);

/// <summary>The roles of a server, which are read again.</summary>
public sealed record SavedRolesTab(SavedConnection Connection) : SavedTab(Connection);

/// <summary>The open tabs, in order.</summary>
/// <param name="IsUnsaved">Differs from the file the user saved, if any; only the last session records this.</param>
public sealed partial record SavedSession(int Version, int SelectedTab, IReadOnlyList<SavedTab> Tabs, bool IsUnsaved = false)
{
    public const string Extension = "cqlsession";
    /// <summary>Version 2 added type and index tabs, version 3 function, aggregate and roles tabs.</summary>
    public const int CurrentVersion = 3;
    /// <summary>The oldest version that can hold these tabs, so older releases still open the sessions they understand.</summary>
    public static int VersionFor(IEnumerable<SavedTab> tabs) => tabs.Select(t => t switch
    {
        SavedFunctionTab or SavedAggregateTab or SavedRolesTab => 3,
        SavedObjectTab => 2,
        _ => 1
    }).DefaultIfEmpty(1).Max();

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true
    };

    /// <summary>For telling whether two sessions are the same apart from cursors and the selected tab.</summary>
    public string Content() => JsonSerializer.Serialize(Tabs.Select(t => t switch
    {
        SavedQueryTab q => q with { Caret = 0, IsUnsaved = false },
        SavedTableTab t2 => t2 with { Caret = 0 },
        _ => t
    }), Json);

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>A copy without statements that may contain a password. Every session file is written from one; tabs that lose nothing stay equal.</summary>
    public SavedSession WithoutPasswords() => this with { Tabs = Tabs.Select(t => t switch
    {
        SavedQueryTab q => q with { Text = Redact(q.Text) },
        SavedTableTab t2 when Redact(t2.Executed) != t2.Executed => t2 with { Text = Redact(t2.Text), Executed = "", Filters = [] },
        SavedTableTab t2 => t2 with { Text = Redact(t2.Text), Filters = t2.Filters.Any(IsOnPassword) ? t2.Filters.Where(f => !IsOnPassword(f)).ToArray() : t2.Filters },
        _ => t
    }).ToArray() };

    private static bool IsOnPassword(SavedFilter filter) => filter.Column.Equals("password", StringComparison.OrdinalIgnoreCase);

    /// <summary>Also covers statements that are commented out, but not comments that merely mention a password.</summary>
    private static string Redact(string text)
    {
        var statements = CqlScript.Split(text).Where(s => CqlTokenizer.MentionsPassword(s.Text)).Select(s => (s.Start, s.End)).ToArray();
        var comments = CqlTokenizer.Tokenize(text).Where(t => t.Kind == CqlTokenKind.Comment && AssignsPassword().IsMatch(t.Text(text)))
            .Select(t => (t.Start, t.End)).Where(c => !statements.Any(s => s.Start <= c.Start && c.End <= s.End));
        var result = new StringBuilder(text);
        foreach (var (start, end) in statements.Concat(comments).OrderByDescending(r => r.Start))
            result.Remove(start, end - start).Insert(start, "/* statement with PASSWORD not kept */");
        return result.ToString();
    }

    [GeneratedRegex(@"\bPASSWORD\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AssignsPassword();

    /// <summary>Starts every binary session file. The first byte is never valid in text; the last is the version of this wrapping.</summary>
    private static ReadOnlySpan<byte> Signature => [0x89, (byte)'C', (byte)'Q', (byte)'L', (byte)'S', 1];

    /// <summary>Writes the binary form: a signature, then the JSON compressed with zlib, whose checksum reveals damage.</summary>
    public void Save(string path) => JsonFile.Write(path, stream =>
    {
        stream.Write(Signature);
        using var compressed = new ZLibStream(stream, CompressionLevel.Optimal);
        JsonSerializer.Serialize(compressed, this, Json);
    });

    /// <summary>Writes readable JSON, which <see cref="Load"/> accepts as well.</summary>
    public void SaveJson(string path) => JsonFile.Write(path, this, Json);

    private static string ReadText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var binary = bytes.AsSpan().StartsWith(Signature[..^1]);
        if (binary && bytes.Length >= Signature.Length && bytes[Signature.Length - 1] > Signature[^1]) throw new FormatException(Newer);
        Stream content = binary ? new ZLibStream(new MemoryStream(bytes, Math.Min(Signature.Length, bytes.Length), Math.Max(0, bytes.Length - Signature.Length)), CompressionMode.Decompress) : new MemoryStream(bytes);
        using var reader = new StreamReader(content);
        return reader.ReadToEnd();
    }

    private const string Newer = "This session was saved by a newer version of CQLient.";

    /// <summary>Reads the binary form or plain JSON, whichever the file contains.</summary>
    /// <exception cref="FormatException">The file is not a session, or comes from a newer version.</exception>
    public static SavedSession Load(string path)
    {
        try
        {
            var text = ReadText(path);
            using (var document = JsonDocument.Parse(text))
                if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty(nameof(Version), out var version)
                    && version.ValueKind == JsonValueKind.Number && version.GetDouble() > CurrentVersion)
                    throw new FormatException(Newer);
            // The serializer lets null list elements through.
            if (JsonSerializer.Deserialize<SavedSession>(text, Json) is { } session
                && session.Tabs.All(t => t is SavedQueryTab or SavedObjectTab or SavedRolesTab || (t is SavedTableTab table && table.Filters.All(f => f is not null))))
                return session;
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or InvalidDataException) { }
        throw new FormatException("This file is not a CQLient session, or it is damaged.");
    }
}

internal static class JsonFile
{
    public static void Write<T>(string path, T value, JsonSerializerOptions json) => Write(path, stream => JsonSerializer.Serialize(stream, value, json));

    /// <summary>Replaces the file only once it is completely written; readable by its owner only.</summary>
    public static void Write(string path, Action<Stream> write)
    {
        var temporary = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(temporary, options)) write(stream);
        File.Move(temporary, path, overwrite: true);
    }
}
