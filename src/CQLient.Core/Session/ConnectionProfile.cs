using System.Net;
using System.Text.Json.Serialization;

namespace CQLient.Core.Session;

public sealed record ConnectionProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    /// <summary>Comma-separated contact points: host, host:port or [ipv6]:port.</summary>
    public string Hosts { get; init; } = "localhost:9042";
    public string Username { get; init; } = "";
    public string LocalDatacenter { get; init; } = "";
    public bool UseTls { get; init; }
    public bool TrustAnyCertificate { get; init; }
    public bool SavePassword { get; init; }
    /// <summary>Encrypted by <see cref="Storage.ISecretProtector"/>; never plain text.</summary>
    public string? ProtectedPassword { get; init; }

    [JsonIgnore] public bool NeedsPassword => Username.Length > 0;

    public IReadOnlyList<(string Host, int Port)> ParseHosts()
    {
        var result = Hosts.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(ParseHost).ToArray();
        return result.Length > 0 ? result : throw new FormatException("Enter at least one host.");
    }

    private static (string, int) ParseHost(string text)
    {
        const int defaultPort = 9042;
        if (IPAddress.TryParse(text, out _) && !text.StartsWith('[')) return (text, defaultPort);
        var colon = text.LastIndexOf(':');
        if (colon < 0 || text.EndsWith(']')) return (text.Trim('[', ']'), defaultPort);
        if (colon == 0 || !int.TryParse(text[(colon + 1)..], out var port) || port is < 1 or > 65535)
            throw new FormatException($"'{text}' is not a valid host:port.");
        return (text[..colon].Trim('[', ']'), port);
    }
}
