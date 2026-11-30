using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SabhaMujic.Client;
using SabhaMujic.Contracts;
using SabhaMujic.Desktop.ViewModels.Infrastructure;

namespace SabhaMujic.Desktop.ViewModels.Admin;

/// <summary>Texts about where the sound goes, shared by the Audio output page and the now-playing banner.</summary>
public static class AudioOutputText
{
    public const string WindowsDefault = "Windows default (follows the system)";

    /// <summary>The now-playing banner, or null when nothing is wrong (or the service doesn't report it).</summary>
    public static string? Banner(AudioOutputStateDto? state) => state?.Status switch
    {
        AudioOutputStatus.Fallback =>
            $"{state.PreferredDeviceName ?? "The chosen output"} isn't available, so playing on {state.ActiveDeviceName ?? "the Windows default"}. It'll switch back automatically.",
        AudioOutputStatus.NoDevice =>
            "No audio output is working, so nothing can be heard. SabhaMujic keeps trying; check that a speaker or sound card is connected.",
        _ => null,
    };

    /// <summary>The Audio output page's status line.</summary>
    public static string Status(AudioOutputStateDto? state) => state is null
        ? "The service didn't say which output it is using."
        : Banner(state) ?? $"Playing on {state.ActiveDeviceName ?? "the Windows default"}.";
}

/// <summary>One choice in the Audio output radio list.</summary>
public sealed partial class AudioOutputChoice : ObservableObject
{
    private readonly AudioOutputAdminViewModel _owner;

    internal AudioOutputChoice(AudioOutputAdminViewModel owner, string? deviceId, string name, string? detail, bool isConnected, bool isSelected)
    {
        _owner = owner;
        DeviceId = deviceId;
        Name = name;
        Detail = detail;
        IsConnected = isConnected;
        _isSelected = isSelected;
    }

    /// <summary>The device id; null for "Windows default".</summary>
    public string? DeviceId { get; }

    public bool IsWindowsDefault => DeviceId is null;

    public string Name { get; }

    /// <summary>"Windows default now", "Not connected", or the device the default currently means.</summary>
    public string? Detail { get; }

    public bool HasDetail => !string.IsNullOrEmpty(Detail);

    public bool IsConnected { get; }

    private bool _isSelected;

    /// <summary>Bound to the radio button. Choosing applies at once (no Save button).</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            OnPropertyChanged();
            if (value)
            {
                _owner.OnChosen(this);
            }
        }
    }

    internal void SetSelected(bool value)
    {
        if (_isSelected != value)
        {
            _isSelected = value;
            OnPropertyChanged(nameof(IsSelected));
        }
    }
}

/// <summary>
/// Admin › Audio output: choose where the service plays (e.g. "Dante Virtual Soundcard"), or follow the Windows
/// default. The choice applies immediately. A chosen device that is missing stays listed as "(not connected)"; the
/// service then plays on the Windows default and switches back by itself when the device returns.
/// </summary>
public sealed partial class AudioOutputAdminViewModel : ViewModelBase
{
    private readonly ISabhaClient _client;
    private IReadOnlyList<AudioOutputDeviceDto> _devices = [];
    private bool _loaded;
    private bool _saving;

    public AudioOutputAdminViewModel(ISabhaClient client, UiServices ui)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        ArgumentNullException.ThrowIfNull(ui);
        _client.Events.PlaybackStateReceived += state => ui.Dispatcher.Post(() => OnPlaybackState(state));
    }

    public ObservableCollection<AudioOutputChoice> Choices { get; } = [];

    /// <summary>What the service reported last (null: not reported).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText), nameof(IsFallback), nameof(IsNoDevice))]
    public partial AudioOutputStateDto? State { get; private set; }

    /// <summary>"Playing on X", or the fallback / no-device explanation.</summary>
    public string StatusText => AudioOutputText.Status(State);

    public bool IsFallback => State?.Status == AudioOutputStatus.Fallback;

    public bool IsNoDevice => State?.Status == AudioOutputStatus.NoDevice;

    public Task<bool> LoadAsync() => TryAsync(async () =>
    {
        var devices = await _client.Admin.GetAudioOutputDevicesAsync().ConfigureAwait(true);
        var state = (await _client.Playback.GetStateAsync().ConfigureAwait(true)).AudioOutput;
        _devices = devices;
        State = state;
        Rebuild();
        _loaded = true;
    }, showBusy: true);

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync();

    public void Reset()
    {
        _loaded = false;
        Choices.Clear();
        State = null;
        ErrorMessage = StatusMessage = null;
    }

    internal void OnChosen(AudioOutputChoice choice)
    {
        foreach (var other in Choices)
        {
            if (!ReferenceEquals(other, choice))
            {
                other.SetSelected(false);
            }
        }

        if (_saving || !choice.IsConnected || string.Equals(choice.DeviceId, State?.PreferredDeviceId, StringComparison.Ordinal))
        {
            return;
        }

        Run(() => ApplyChoiceAsync(choice));
    }

    private async Task ApplyChoiceAsync(AudioOutputChoice choice)
    {
        _saving = true;
        try
        {
            ErrorMessage = null;
            var state = await _client.Admin.SetAudioOutputAsync(choice.DeviceId).ConfigureAwait(true);
            State = state;
            StatusMessage = choice.IsWindowsDefault ? "Following the Windows default output." : $"Playing on {choice.Name}.";
        }
        catch (Exception ex)
        {
            ErrorMessage = ErrorMessages.For(ex);
        }
        finally
        {
            _saving = false;
        }

        // On failure this puts the selection back where the service has it; on success it shows the new status.
        Rebuild();
    }

    private void OnPlaybackState(PlaybackStateDto state)
    {
        if (!_loaded || _saving || state.AudioOutput is not { } output || output == State)
        {
            return;
        }

        var statusChanged = output.Status != State?.Status || output.ActiveDeviceName != State?.ActiveDeviceName;
        State = output;
        if (statusChanged)
        {
            // A device came or went: list what is there now.
            Run(async () =>
            {
                _devices = await _client.Admin.GetAudioOutputDevicesAsync().ConfigureAwait(true);
                Rebuild();
            });
        }
        else
        {
            Rebuild();
        }
    }

    private void Rebuild()
    {
        var preferred = State?.PreferredDeviceId;
        var systemDefault = _devices.FirstOrDefault(d => d.IsSystemDefault);
        var choices = new List<AudioOutputChoice>
        {
            new(this, null, AudioOutputText.WindowsDefault, systemDefault is null ? null : $"Now: {systemDefault.Name}",
                isConnected: true, isSelected: preferred is null),
        };
        // The state has no active device id: match by name, for display only.
        var active = State?.Status == AudioOutputStatus.NoDevice ? null : State?.ActiveDeviceName;
        foreach (var device in _devices)
        {
            var notes = new List<string>(2);
            if (device.IsSystemDefault)
            {
                notes.Add("Current Windows default");
            }

            if (active is not null && string.Equals(device.Name, active, StringComparison.Ordinal))
            {
                notes.Add("Playing now");
            }

            choices.Add(new AudioOutputChoice(this, device.Id, device.Name, notes.Count == 0 ? null : string.Join(" · ", notes),
                isConnected: true, isSelected: string.Equals(device.Id, preferred, StringComparison.Ordinal)));
        }

        if (preferred is not null && _devices.All(d => !string.Equals(d.Id, preferred, StringComparison.Ordinal)))
        {
            var name = State?.PreferredDeviceName ?? "The chosen device";
            // The service refuses a device that isn't present, so this entry can't be chosen again; it only shows the choice.
            choices.Add(new AudioOutputChoice(this, preferred, $"{name} (not connected)",
                "Plays on the Windows default until it is back", isConnected: false, isSelected: true));
        }

        Choices.Clear();
        foreach (var choice in choices)
        {
            Choices.Add(choice);
        }
    }
}
