using SabhaMujic.Contracts;

namespace SabhaMujic.Audio.Output;

/// <summary>A render device an output can play to (a WASAPI endpoint on Windows, a scripted one in tests).</summary>
/// <param name="Id">Opaque, stable endpoint id.</param>
/// <param name="Name">Friendly name.</param>
/// <param name="IsSystemDefault">True for the device the OS uses as the default output.</param>
public sealed record AudioOutputDevice(string Id, string Name, bool IsSystemDefault);

/// <summary>The chosen output device and what the output is actually using.</summary>
/// <param name="PreferredDeviceId">The chosen device; null = follow the system default device.</param>
/// <param name="PreferredDeviceName">Last known friendly name of the chosen device (kept while it is missing).</param>
/// <param name="ActiveDeviceId">The device sound goes to now; null when <see cref="AudioOutputStatus.NoDevice"/>.</param>
/// <param name="ActiveDeviceName">Friendly name of <paramref name="ActiveDeviceId"/>.</param>
/// <param name="Status">Ok, Fallback (chosen device missing or failed; playing on the default) or NoDevice.</param>
public sealed record AudioOutputState(
    string? PreferredDeviceId,
    string? PreferredDeviceName,
    string? ActiveDeviceId,
    string? ActiveDeviceName,
    AudioOutputStatus Status)
{
    /// <summary>Nothing open yet and no preference.</summary>
    public static AudioOutputState None { get; } = new(null, null, null, null, AudioOutputStatus.NoDevice);

    public AudioOutputStateDto ToDto() => new(PreferredDeviceId, PreferredDeviceName, ActiveDeviceName, Status);
}

/// <summary>
/// An <see cref="IAudioOutput"/> whose device can be chosen. If the chosen device is missing or fails, the output plays on
/// the system default device (<see cref="AudioOutputStatus.Fallback"/>) and switches back by itself as soon as the chosen
/// device works again. With no preference it follows the system default. Playback state (play/pause) is kept across
/// device switches; only the device changes.
/// </summary>
public interface ISelectableAudioOutput : IAudioOutput
{
    /// <summary>Enabled render devices right now, system default first. Safe to call from any thread.</summary>
    IReadOnlyList<AudioOutputDevice> GetDevices();

    /// <summary>
    /// Chooses the device (null = follow the system default). <paramref name="nameHint"/> is the last known friendly name,
    /// reported while the device is missing. Before <see cref="IAudioOutput.Init"/> this only records the choice, so the
    /// first open already uses it; afterwards the output re-evaluates at once (the call returns once that is done).
    /// </summary>
    void SetPreferredDevice(string? deviceId, string? nameHint);

    /// <summary>The current state (an immutable snapshot).</summary>
    AudioOutputState OutputState { get; }

    /// <summary>Raised (on an arbitrary thread, never while a device lock is held) whenever <see cref="OutputState"/> changes.</summary>
    event EventHandler<AudioOutputState>? OutputStateChanged;
}

/// <summary>Which devices to try, in order, for a preference (shared by every <see cref="ISelectableAudioOutput"/>).</summary>
public static class AudioOutputRouting
{
    /// <summary>Endpoint ids compare case-insensitively (WASAPI ids are GUID strings).</summary>
    public static StringComparer IdComparer => StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// The candidates to open, best first, each with the status it gives when it opens: the preferred device (Ok) when it
    /// is listed, then the system default (Ok without a preference, Fallback otherwise). Empty: nothing can play.
    /// </summary>
    public static IReadOnlyList<(AudioOutputDevice Device, AudioOutputStatus Status)> Plan(string? preferredId, IReadOnlyList<AudioOutputDevice> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        AudioOutputDevice? fallback = null;
        AudioOutputDevice? preferred = null;
        foreach (var device in devices)
        {
            if (device.IsSystemDefault && fallback is null)
            {
                fallback = device;
            }

            if (preferredId is not null && preferred is null && IdComparer.Equals(device.Id, preferredId))
            {
                preferred = device;
            }
        }

        if (preferredId is null)
        {
            return fallback is null ? [] : [(fallback, AudioOutputStatus.Ok)];
        }

        var plan = new List<(AudioOutputDevice, AudioOutputStatus)>(2);
        if (preferred is not null)
        {
            plan.Add((preferred, AudioOutputStatus.Ok));
        }

        if (fallback is not null && !ReferenceEquals(fallback, preferred))
        {
            plan.Add((fallback, AudioOutputStatus.Fallback));
        }

        return plan;
    }

    /// <summary>Default first, then by name (the order <see cref="ISelectableAudioOutput.GetDevices"/> returns).</summary>
    public static IReadOnlyList<AudioOutputDevice> Sort(IEnumerable<AudioOutputDevice> devices) =>
        devices.OrderByDescending(d => d.IsSystemDefault).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(d => d.Id, StringComparer.Ordinal)
            .ToArray();

    /// <summary>The state after opening <paramref name="active"/> (or nothing) for a preference.</summary>
    public static AudioOutputState StateFor(string? preferredId, string? preferredName, AudioOutputDevice? active, AudioOutputStatus status,
        IReadOnlyList<AudioOutputDevice> devices)
    {
        // Learn the current friendly name of the preferred device whenever it is listed.
        if (preferredId is not null && devices.FirstOrDefault(d => IdComparer.Equals(d.Id, preferredId)) is { } listed)
        {
            preferredName = listed.Name;
        }

        return active is null
            ? new AudioOutputState(preferredId, preferredId is null ? null : preferredName, null, null, AudioOutputStatus.NoDevice)
            : new AudioOutputState(preferredId, preferredId is null ? null : preferredName, active.Id, active.Name, status);
    }
}
