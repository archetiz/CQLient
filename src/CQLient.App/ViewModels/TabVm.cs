using AvaloniaEdit.Document;
using CommunityToolkit.Mvvm.ComponentModel;
using CQLient.Core.Session;
using CQLient.Core.Storage;

namespace CQLient.App.ViewModels;

/// <summary>Implemented by view models that own a CQL editor.</summary>
public interface ICqlEditorHost
{
    TextDocument Document { get; }
    /// <summary>Kept up to date by the editor.</summary>
    int Caret { get; set; }
    string Selection { get; set; }
    Shortcuts Shortcuts { get; }
    ConnectionVm Connection { get; }
    string? Keyspace { get; }
    /// <summary>Asks the editor to move to a failed statement.</summary>
    event Action<int>? RevealRequested;
}

public abstract partial class TabVm(MainVm main, ConnectionVm connection) : ObservableObject
{
    public MainVm Main { get; } = main;
    public ConnectionVm Connection { get; } = connection;
    public IDialogs Dialogs => Main.Dialogs;
    public Shortcuts Shortcuts => Main.Shortcuts;
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string? _error;
    [ObservableProperty] private bool _isBusy;
    public abstract string Icon { get; }
    /// <summary>What closing this tab would lose, or null.</summary>
    public virtual string? UnsavedWork => null;
    public virtual void OnClosed() { }
    /// <summary>What a session file keeps of this tab.</summary>
    public abstract SavedTab Capture();
    /// <summary>Called once a session file holds what <see cref="Capture"/> returned.</summary>
    public virtual void OnSessionSaved() { }
    protected SavedConnection SavedConnection => new(Connection.Profile.Id, Connection.Profile.Name, Connection.Profile.Hosts);

    protected ICqlSession Session => Connection.Session ?? throw new InvalidOperationException("Not connected.");

    protected async Task Guard(Func<Task> action)
    {
        Error = null;
        IsBusy = true;
        try { await action(); }
        catch (Exception e) { Error = CqlErrors.Describe(e); }
        finally { IsBusy = false; }
    }
}
