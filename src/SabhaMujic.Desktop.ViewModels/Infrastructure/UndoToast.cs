using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace SabhaMujic.Desktop.ViewModels.Infrastructure;

/// <summary>
/// A short "Removed 2 tracks · Undo" note that disappears by itself after <see cref="Duration"/>. Used instead of a
/// confirmation for actions that are easy to take back (remove from playlist).
/// </summary>
public sealed partial class UndoToast : ObservableObject, IDisposable
{
    public static readonly TimeSpan Duration = TimeSpan.FromSeconds(5);

    private readonly Func<Task> _undo;
    private IDisposable? _timer;

    public UndoToast(IScheduler scheduler, string message, Func<Task> undo)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        Message = message ?? "";
        _undo = undo ?? throw new ArgumentNullException(nameof(undo));
        _timer = scheduler.Schedule(Duration, Dismiss);
    }

    public string Message { get; }

    /// <summary>False once undone, dismissed or expired.</summary>
    [ObservableProperty]
    public partial bool IsOpen { get; private set; } = true;

    /// <summary>Raised once when the toast closes (any reason).</summary>
    public event Action<UndoToast>? Closed;

    [RelayCommand]
    private async Task UndoAsync()
    {
        if (!IsOpen)
        {
            return;
        }

        Dismiss();
        await _undo().ConfigureAwait(true);
    }

    [RelayCommand]
    public void Dismiss()
    {
        if (!IsOpen)
        {
            return;
        }

        _timer?.Dispose();
        _timer = null;
        IsOpen = false;
        Closed?.Invoke(this);
    }

    public void Dispose() => Dismiss();
}
