using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CQLient.Core.Session;

namespace CQLient.Core.Storage;

/// <summary>Encrypts saved passwords. Add a macOS Keychain or Linux Secret Service implementation here.</summary>
public interface ISecretProtector
{
    bool IsAvailable { get; }
    string Protect(string secret);
    /// <returns>Null when the value was protected by another user or machine.</returns>
    string? Unprotect(string value);
}

public static class SecretProtector
{
    public static ISecretProtector ForCurrentPlatform() => OperatingSystem.IsWindows() ? new Dpapi() : new Unavailable();

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private sealed class Dpapi : ISecretProtector
    {
        public bool IsAvailable => true;
        public string Protect(string secret) =>
            Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(secret), null, DataProtectionScope.CurrentUser));
        public string? Unprotect(string value)
        {
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser)); }
            catch (Exception e) when (e is CryptographicException or FormatException) { return null; }
        }
    }

    /// <summary>No storage: the app asks for the password on each connection instead.</summary>
    private sealed class Unavailable : ISecretProtector
    {
        public bool IsAvailable => false;
        public string Protect(string secret) => throw new PlatformNotSupportedException("Saving passwords is not supported on this system yet.");
        public string? Unprotect(string value) => null;
    }
}

public sealed record AppSettings
{
    public string Theme { get; init; } = "System";
    public int PageSize { get; init; } = 100;
    public InterfaceLayout Layout { get; init; } = new();
    /// <summary>The keys of each command the user changed; the others keep their defaults.</summary>
    public Dictionary<string, string[]>? Shortcuts { get; init; }
}

public enum PanelSide { Left, Right, Top, Bottom }

/// <summary>Where the user put a panel; null keeps the default. Width applies on the left and right, height at the top and bottom.</summary>
public sealed record PanelLayout(PanelSide? Side = null, double? Width = null, double? Height = null);

/// <summary>The size of the window when it is not maximized.</summary>
public sealed record WindowLayout(double Width, double Height, bool IsMaximized);

public sealed record InterfaceLayout
{
    public PanelLayout? Explorer { get; init; }
    public PanelLayout? Results { get; init; }
    public PanelLayout? TableQuery { get; init; }
    public WindowLayout? Window { get; init; }
}

public sealed record HistoryEntry(DateTimeOffset Time, string Connection, string? Keyspace, string Cql, bool Succeeded);

/// <summary>The app's own files, in the per-user configuration folder of each platform.</summary>
public sealed class AppStorage(string folder)
{
    private const int HistoryLimit = 500;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static AppStorage Default() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "CQLient"));

    public List<ConnectionProfile> LoadProfiles() => Load<List<ConnectionProfile>>("connections.json") ?? [];
    public void SaveProfiles(IEnumerable<ConnectionProfile> profiles) => Save("connections.json", profiles);
    public AppSettings LoadSettings() => Load<AppSettings>("settings.json") ?? new();
    public void SaveSettings(AppSettings settings) => Save("settings.json", settings);
    /// <summary>Newest first.</summary>
    public List<HistoryEntry> LoadHistory() => Load<List<HistoryEntry>>("history.json") ?? [];
    public void SaveHistory(IEnumerable<HistoryEntry> entries) => Save("history.json", entries.Take(HistoryLimit));

    /// <summary>The tabs that were open most recently, kept without the user asking.</summary>
    public SavedSession? LoadLastSession()
    {
        var path = Path.Combine(folder, LastSession);
        if (!File.Exists(path)) return null;
        try { return SavedSession.Load(path); }
        catch (FormatException) { File.Move(path, path + ".corrupt", overwrite: true); return null; }
    }
    public void SaveLastSession(SavedSession session)
    {
        Directory.CreateDirectory(folder);
        session.SaveJson(Path.Combine(folder, LastSession));
    }
    private const string LastSession = "last-session.json";

    private T? Load<T>(string name) where T : class
    {
        var path = Path.Combine(folder, name);
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json); }
        catch (JsonException)
        {
            // Keep the unreadable file for recovery instead of overwriting it on the next save.
            File.Move(path, path + ".corrupt", overwrite: true);
            return null;
        }
    }

    private void Save<T>(string name, T value)
    {
        Directory.CreateDirectory(folder);
        JsonFile.Write(Path.Combine(folder, name), value, Json);
    }
}
