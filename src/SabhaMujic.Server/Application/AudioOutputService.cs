using System.Text.Json;
using Microsoft.Extensions.Logging;
using SabhaMujic.Audio.Output;
using SabhaMujic.Contracts;
using SabhaMujic.Core.Security;
using SabhaMujic.Data.Repositories;

namespace SabhaMujic.Server.Application;

/// <summary>
/// The audio output choice (contract 3; admin-only per the role matrix): lists the render devices and chooses one, e.g.
/// Dante Virtual Soundcard. The choice (endpoint id + last friendly name) is stored in the settings table and restored
/// at service start before the first open (<see cref="RestorePreferenceAsync"/>). The output itself handles fallback to
/// the Windows default and switching back; its state reaches clients through <see cref="PlaybackStateDto.AudioOutput"/>.
/// </summary>
public sealed class AudioOutputService : IDisposable
{
    /// <summary>Settings key; the value is JSON <c>{"deviceId":"…","name":"…"}</c>. Absent = follow the Windows default.</summary>
    public const string SettingsKey = "audio.output_device";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ISelectableAudioOutput? _output;
    private readonly ISettingsRepository _settings;
    private readonly AuditWriter _audit;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _savedId;
    private string? _savedName;

    public AudioOutputService(ISelectableAudioOutput? output, ISettingsRepository settings, AuditWriter audit, ILogger<AudioOutputService> logger)
    {
        _output = output;
        _settings = settings;
        _audit = audit;
        _logger = logger;
        if (output is not null)
        {
            var state = output.OutputState;
            _savedId = state.PreferredDeviceId;
            _savedName = state.PreferredDeviceName;
            output.OutputStateChanged += OnOutputStateChanged;
        }
    }

    /// <summary>Reads the stored choice and hands it to the output (call before <see cref="IAudioOutput.Init"/>).</summary>
    public static async Task RestorePreferenceAsync(ISettingsRepository settings, ISelectableAudioOutput output, ILogger logger, CancellationToken ct)
    {
        var stored = await LoadAsync(settings, logger, ct).ConfigureAwait(false);
        if (stored is { DeviceId: { Length: > 0 } id })
        {
            output.SetPreferredDevice(id, stored.Name);
            logger.LogInformation("Audio output: restored the chosen device {Name} ({Id}).", stored.Name ?? "(unnamed)", id);
        }
    }

    /// <summary>Enabled render devices, the Windows default first and flagged.</summary>
    public Task<IReadOnlyList<AudioOutputDeviceDto>> GetDevicesAsync(CallerContext caller, CancellationToken ct)
    {
        IReadOnlyList<AudioOutputDeviceDto> devices = _output is null
            ? []
            : _output.GetDevices().Select(d => new AudioOutputDeviceDto(d.Id, d.Name, d.IsSystemDefault)).ToArray();
        return Task.FromResult(devices);
    }

    /// <summary>
    /// Chooses the device (null = follow the Windows default). NotFound, with nothing changed, when the id is not a current
    /// device. The choice is saved first, then applied at once; returns the state after the switch.
    /// </summary>
    public async Task<AudioOutputStateDto> SetAsync(CallerContext caller, string? deviceId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string? name = null;
            if (deviceId is not null)
            {
                var device = _output?.GetDevices().FirstOrDefault(d => AudioOutputRouting.IdComparer.Equals(d.Id, deviceId))
                    ?? throw new SabhaMujicException(ErrorCode.NotFound, "That audio output device is not available on this PC.");
                deviceId = device.Id;
                name = device.Name;
            }

            // Saved before it is applied: if saving fails, nothing has changed.
            await SaveAsync(deviceId, name, ct).ConfigureAwait(false);
            var state = AudioOutputState.None;
            if (_output is not null)
            {
                _output.SetPreferredDevice(deviceId, name);
                state = _output.OutputState;
            }

            await _audit.WriteAsync(caller, "audio_output.set", deviceId is null ? "audio_output:default" : "audio_output:" + deviceId,
                $"name={name ?? "(Windows default)"} status={state.Status} active={state.ActiveDeviceName ?? "(none)"}").ConfigureAwait(false);
            return state.ToDto();
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_output is not null)
        {
            _output.OutputStateChanged -= OnOutputStateChanged;
        }
    }

    private async Task SaveAsync(string? deviceId, string? name, CancellationToken ct)
    {
        if (deviceId is null)
        {
            await _settings.DeleteAsync(SettingsKey, ct).ConfigureAwait(false);
        }
        else
        {
            await _settings.SetAsync(SettingsKey, JsonSerializer.Serialize(new StoredChoice(deviceId, name), Json), ct).ConfigureAwait(false);
        }

        _savedId = deviceId;
        _savedName = name;
    }

    /// <summary>Logs every change and keeps the stored friendly name current (it is shown while the device is missing).</summary>
    private void OnOutputStateChanged(object? sender, AudioOutputState state)
    {
        switch (state.Status)
        {
            case AudioOutputStatus.Ok:
                _logger.LogInformation("Audio output: playing on {Active}.", state.ActiveDeviceName);
                break;
            case AudioOutputStatus.Fallback:
                _logger.LogWarning("Audio output: {Preferred} is unavailable; playing on the Windows default {Active} until it returns.",
                    state.PreferredDeviceName ?? state.PreferredDeviceId, state.ActiveDeviceName);
                break;
            default:
                _logger.LogWarning("Audio output: no output device works; retrying.");
                break;
        }

        if (state.PreferredDeviceId is not null && state.PreferredDeviceName is not null)
        {
            _ = Task.Run(RememberCurrentNameAsync);
        }
    }

    /// <summary>
    /// Saves the chosen device's current friendly name. It reads the output's state when it runs (under the gate) rather
    /// than the state of the event that scheduled it: several of these can be queued by quick changes (device removed, then
    /// re-added under a new name) and run in any order, and the last one to run must not write back an older name.
    /// </summary>
    private async Task RememberCurrentNameAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var current = _output?.OutputState;
            if (current?.PreferredDeviceId is not { } id || current.PreferredDeviceName is not { } name
                || _savedId is null || !AudioOutputRouting.IdComparer.Equals(_savedId, id) || _savedName == name)
            {
                return;
            }

            await SaveAsync(_savedId, name, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Could not save the audio output device name.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<StoredChoice?> LoadAsync(ISettingsRepository settings, ILogger logger, CancellationToken ct)
    {
        var json = await settings.GetAsync(SettingsKey, ct).ConfigureAwait(false);
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<StoredChoice>(json, Json);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "The stored audio output choice is unreadable; following the Windows default.");
            return null;
        }
    }

    private sealed record StoredChoice(string? DeviceId, string? Name);
}
