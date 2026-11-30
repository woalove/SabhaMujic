using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace SabhaMujic.Desktop.ViewModels.Infrastructure;

/// <summary>Progress of an autosave, shown as a small "Saving… / Saved / Couldn't save" note.</summary>
public enum SaveState
{
    Idle,
    Saving,
    Saved,
    Failed,
}

/// <summary>
/// A text box value that saves itself: on Enter or lost focus (<see cref="Commit"/>), and after
/// <see cref="DefaultIdleDelay"/> without typing. Esc (<see cref="Revert"/>) goes back to the saved value. Saves are
/// optimistic and run one at a time; a failed save puts the saved value back and reports the error. There is no Save
/// button anywhere this is used.
/// </summary>
public sealed partial class AutosaveField : ObservableObject
{
    public static readonly TimeSpan DefaultIdleDelay = TimeSpan.FromMilliseconds(800);

    private readonly Func<string, string?> _validate;
    private readonly Func<string, Task<SaveOutcome>> _save;
    private readonly Debouncer _idle;
    private readonly bool _required;
    private bool _applying;
    private Task _tail = Task.CompletedTask;
    private int _inFlight;

    /// <param name="scheduler">Clock for the idle save.</param>
    /// <param name="savedText">The value as the service has it now.</param>
    /// <param name="save">
    /// Saves the (trimmed, validated) text. Returns the value the service stored (e.g. normalised), or an error message.
    /// Must not throw.
    /// </param>
    /// <param name="validate">Returns a message when the text can't be saved (null: valid). Defaults to "required".</param>
    /// <param name="required">When true (default) an empty value is invalid.</param>
    /// <param name="what">Used in the default validation message, e.g. "The title".</param>
    public AutosaveField(
        IScheduler scheduler,
        string savedText,
        Func<string, Task<SaveOutcome>> save,
        Func<string, string?>? validate = null,
        bool required = true,
        string what = "The name",
        TimeSpan? idleDelay = null)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        _save = save ?? throw new ArgumentNullException(nameof(save));
        _required = required;
        What = what;
        _validate = validate ?? (_ => null);
        _idle = new Debouncer(scheduler, idleDelay ?? DefaultIdleDelay);
        SavedText = savedText ?? "";
        _applying = true;
        Text = SavedText;
        _applying = false;
    }

    /// <summary>"The title", "The name": the subject of validation messages.</summary>
    public string What { get; }

    /// <summary>Bound two-way to the text box (UpdateSourceTrigger=PropertyChanged).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    public partial string Text { get; set; }

    /// <summary>The value the service has (after the last successful save, or the last update from the service).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    public partial string SavedText { get; private set; }

    /// <summary>Inline message under the box (validation or a failed save); null when fine.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    public partial SaveState State { get; private set; }

    public bool HasError => Error is not null;

    /// <summary>True while the box holds text that is not saved yet.</summary>
    public bool IsDirty => !string.Equals(Normalize(Text), SavedText, StringComparison.Ordinal);

    public string StateText => State switch
    {
        SaveState.Saving => "Saving…",
        SaveState.Saved => "Saved",
        SaveState.Failed => "Couldn't save",
        _ => "",
    };

    /// <summary>Raised after a save failed (the message), so the page can show it too.</summary>
    public event Action<string>? SaveFailed;

    /// <summary>Completes when every save started so far has finished (tests, shutdown).</summary>
    public Task Idle => _tail;

    partial void OnTextChanged(string value)
    {
        if (_applying)
        {
            return;
        }

        // While typing: an empty value only shows the hint; it is reverted on Enter / lost focus.
        if (Problem(value) is { } problem)
        {
            Error = problem;
            _idle.Cancel();
            return;
        }

        if (Error is not null && State != SaveState.Failed)
        {
            Error = null;
        }

        _idle.Trigger(() => _ = CommitAsync());
    }

    /// <summary>Enter or lost focus: saves now, or reverts an invalid value with an inline message.</summary>
    [RelayCommand]
    public void Commit() => _ = CommitAsync();

    /// <summary>Esc: back to the saved value.</summary>
    [RelayCommand]
    public void Revert()
    {
        _idle.Cancel();
        SetText(SavedText);
        Error = null;
    }

    /// <summary>The service changed the value (another client). Updates the box unless the user is editing it.</summary>
    public void ApplyServerValue(string value)
    {
        value ??= "";
        var editing = IsDirty;
        SavedText = value;
        if (!editing && _inFlight == 0)
        {
            SetText(value);
        }
    }

    public Task CommitAsync()
    {
        _idle.Cancel();
        var text = Normalize(Text);
        if (Problem(text) is { } problem)
        {
            SetText(SavedText);
            Error = $"{problem} The previous value was kept.";
            return _tail;
        }

        if (string.Equals(text, SavedText, StringComparison.Ordinal) && _inFlight == 0)
        {
            if (!string.Equals(Text, text, StringComparison.Ordinal))
            {
                SetText(text); // only whitespace changed
            }

            return _tail;
        }

        _inFlight++;
        State = SaveState.Saving;
        var previous = _tail;
        _tail = SaveAfterAsync(previous, text);
        return _tail;
    }

    private async Task SaveAfterAsync(Task previous, string text)
    {
        await previous.ConfigureAwait(true);
        SaveOutcome outcome;
        if (string.Equals(text, SavedText, StringComparison.Ordinal))
        {
            outcome = SaveOutcome.Success(text); // an earlier save already stored it
        }
        else
        {
            try
            {
                outcome = await _save(text).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                outcome = SaveOutcome.Failure(ErrorMessages.For(ex));
            }
        }

        _inFlight--;
        if (outcome.Saved is { } stored)
        {
            SavedText = stored;
            if (string.Equals(Normalize(Text), text, StringComparison.Ordinal))
            {
                SetText(stored);
            }

            Error = null;
            State = _inFlight > 0 ? SaveState.Saving : SaveState.Saved;
            return;
        }

        // Failed: put the saved value back (unless the user has typed something newer, which saves on its own).
        if (string.Equals(Normalize(Text), text, StringComparison.Ordinal))
        {
            SetText(SavedText);
        }

        Error = outcome.Error;
        State = SaveState.Failed;
        SaveFailed?.Invoke(outcome.Error ?? "Couldn't save.");
    }

    private string? Problem(string value)
    {
        if (_required && string.IsNullOrWhiteSpace(value))
        {
            return $"{What} can't be empty.";
        }

        return _validate(Normalize(value));
    }

    private void SetText(string value)
    {
        _applying = true;
        try
        {
            Text = value;
        }
        finally
        {
            _applying = false;
        }
    }

    private static string Normalize(string? value) => (value ?? "").Trim();
}

/// <summary>Result of an autosave: the stored value, or an error message.</summary>
public readonly record struct SaveOutcome(string? Saved, string? Error)
{
    public static SaveOutcome Success(string stored) => new(stored, null);

    public static SaveOutcome Failure(string error) => new(null, error);
}
