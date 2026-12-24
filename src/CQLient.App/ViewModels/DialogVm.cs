using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CQLient.Core.Session;

namespace CQLient.App.ViewModels;

/// <summary>Everything view models need from the window system, so they can be tested without one.</summary>
public interface IDialogs
{
    /// <returns>True when the user accepted.</returns>
    Task<bool> ShowAsync(DialogVm dialog);
    Task<string?> PickSaveAsync(string suggestedName, string extension);
    Task<string?> PickOpenAsync(string extension);
    Task CopyAsync(string text);
}

/// <summary>A form that stays open, keeping its input, until the action succeeds or the user cancels.</summary>
public abstract partial class DialogVm(string title, string okText) : ObservableObject
{
    public string Title { get; } = title;
    public string OkText { get; } = okText;
    public bool IsDanger { get; init; }
    public virtual bool CanCancel => true;
    /// <summary>A second way to accept, offered as a button of its own when set.</summary>
    public string? AlternateText { get; init; }
    public bool ChoseAlternate { get; private set; }
    [RelayCommand]
    public void Alternate() { ChoseAlternate = true; Closed?.Invoke(true); }
    public virtual double Width => 520;

    [ObservableProperty] private string? _error;
    /// <summary>The CQL this form will run, kept current while the user types.</summary>
    [ObservableProperty] private string? _preview;
    /// <summary>Why there is no preview yet.</summary>
    [ObservableProperty] private string? _hint;
    [ObservableProperty] private bool _isBusy;

    public event Action<bool>? Closed;
    public virtual bool HasPreview => false;

    protected virtual string? BuildPreview() => null;
    protected virtual Task<bool> AcceptAsync() => Task.FromResult(true);

    public void Refresh()
    {
        try { (Preview, Hint) = (BuildPreview(), null); }
        catch (FormatException e) { (Preview, Hint) = (null, e.Message); }
    }

    [RelayCommand]
    public async Task OkAsync()
    {
        if (IsBusy) return;
        Refresh();
        Error = Hint;
        if (Error is not null) return;
        IsBusy = true;
        try { if (await AcceptAsync()) Closed?.Invoke(true); }
        catch (Exception e) { Error = CqlErrors.Describe(e); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    public virtual void Cancel() => Closed?.Invoke(false);
}

public sealed partial class ConfirmVm(string title, string message, string okText) : DialogVm(title, okText)
{
    public string Message { get; } = message;
    /// <summary>When set, the user must type this before the action is allowed.</summary>
    public string? RequiredText { get; init; }
    public string? Detail { get; init; }
    /// <summary>A consequence that is easy to miss, shown highlighted.</summary>
    public string? Warning { get; init; }
    public bool IsMessage { get; init; }
    public override bool CanCancel => !IsMessage;
    [ObservableProperty] private string _typed = "";

    protected override Task<bool> AcceptAsync() => RequiredText is null || Typed.Trim() == RequiredText
        ? Task.FromResult(true) : throw new FormatException($"Type {RequiredText} exactly as shown to confirm.");
}

public sealed partial class PasswordVm(string user, string connection) : DialogVm("Password", "Connect")
{
    public string Message { get; } = $"Password for {user} on {connection}";
    [ObservableProperty] private string _password = "";
}

public sealed class ValueVm(string title, string text, IDialogs dialogs) : DialogVm(title, "Copy")
{
    public string Text { get; } = text;
    public override double Width => 760;
    protected override async Task<bool> AcceptAsync() { await dialogs.CopyAsync(Text); return true; }
}

/// <summary>Shows pending row writes and applies them: one by one, stopping at the first failure, or as one batch.</summary>
public sealed class ReviewVm(IReadOnlyList<string> statements, Func<Task<bool>> apply, string? batch = null)
    : DialogVm($"Apply {statements.Count} statement{(statements.Count == 1 ? "" : "s")}{(batch is null ? "" : " together")}", "Apply")
{
    public string Explanation { get; } = (batch is null ? "These statements will run in order, stopping at the first error." : "These statements will be applied together: all of them or none.")
        + " Inserts and updates overwrite existing rows with the same key.";
    public string Text { get; } = batch ?? string.Join("\n", statements);
    public override double Width => 760;
    protected override Task<bool> AcceptAsync() => apply();
}
