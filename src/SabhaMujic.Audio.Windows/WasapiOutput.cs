using System.Collections.Concurrent;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using SabhaMujic.Audio.Output;
using SabhaMujic.Contracts;
using Role = NAudio.CoreAudioApi.Role;

namespace SabhaMujic.Audio.Windows;

/// <summary>
/// WASAPI shared-mode, event-driven output (~100 ms latency) on a chosen render endpoint, using NAudio 3's
/// <see cref="WasapiPlayer"/> (<c>WasapiOut</c> is obsolete in NAudio 3).
/// <para>
/// <b>Device choice.</b> With a preferred endpoint (<see cref="SetPreferredDevice"/>, e.g. Dante Virtual Soundcard in WDM
/// mode) the output opens it by id while it is Active; otherwise, or when opening it fails, it opens the Windows default
/// endpoint and reports <see cref="AudioOutputStatus.Fallback"/>; when nothing opens it reports
/// <see cref="AudioOutputStatus.NoDevice"/>, raises <see cref="DeviceLost"/> and keeps retrying. Without a preference it
/// follows the Windows default. A switch keeps the play/pause state: the new stream is initialized before the old one is
/// closed, so a failed attempt never interrupts the device that is playing.
/// </para>
/// <para>
/// <b>Re-evaluation.</b> <c>IMMNotificationClient</c> callbacks (device added/removed/state changed, default changed) and
/// stream failures only signal a worker task; the worker debounces bursts (~200 ms) and does the COM work, so the
/// notification thread is never blocked. While the chosen device is not in use the worker also polls (0.5 s backing off
/// to 5 s); a device that failed to open is retried after its own backoff (0.5 s doubling to 30 s), or at once when
/// Windows reports a change for it.
/// </para>
/// <para>
/// <b>Format.</b> NAudio 3.3's <see cref="WasapiPlayer"/> in standard shared mode passes the source format unchanged to
/// <c>IAudioClient::Initialize</c> with <c>AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | SRC_DEFAULT_QUALITY</c>, i.e. it leaves
/// every rate and channel conversion to the Windows audio engine (it only adapts formats itself in exclusive and
/// IAudioClient3 low-latency modes, and never resamples). How the engine would map a stereo stream onto a 64-channel
/// Dante endpoint is not specified, so this output hands the engine the endpoint's exact mix format instead: a
/// <see cref="DeviceFormatAdapter"/> puts left/right on channels 1–2 (silence on the rest) and resamples 48 kHz to the
/// mix rate. Only rates <see cref="DeviceFormatAdapter"/> cannot convert fall back to the engine's resampler (channels are
/// still mapped here).
/// </para>
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WasapiOutput : ISelectableAudioOutput
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MaxDebounce = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MinPoll = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaxPoll = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MinDeviceBackoff = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaxDeviceBackoff = TimeSpan.FromSeconds(30);

    // Guards everything below; held during device work (enumeration, open, close). Never taken by WASAPI or
    // notification callbacks, so closing a player (which joins its thread) under it cannot deadlock.
    private readonly object _gate = new();
    private readonly int _latencyMilliseconds;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly ConcurrentQueue<string> _touchedDevices = new();
    private readonly Dictionary<string, (DateTime RetryAt, TimeSpan Backoff)> _failedDevices = new(AudioOutputRouting.IdComparer);
    private ISampleProvider? _source;
    private MMDeviceEnumerator? _enumerator;
    private MMDeviceNotificationClient? _notifications;
    private volatile WasapiPlayer? _player;
    private MMDevice? _device;
    private string? _activeId;
    private string? _preferredId;
    private string? _preferredName;
    private AudioOutputState _state = AudioOutputState.None;
    private TimeSpan _poll = MinPoll;
    private object? _faultedPlayer;
    private string? _faultMessage;
    private int _urgent;
    private volatile bool _wantPlaying;
    private volatile bool _disposed;
    private bool _lost;
    private Task _worker = Task.CompletedTask;

    public WasapiOutput(int latencyMilliseconds = 100)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(latencyMilliseconds, 10);
        _latencyMilliseconds = latencyMilliseconds;
    }

    public event EventHandler<AudioDeviceEventArgs>? DeviceLost;

    public event EventHandler<AudioDeviceEventArgs>? DeviceRestored;

    public event EventHandler<AudioOutputState>? OutputStateChanged;

    /// <summary>Friendly name of the device in use, or null while no device is open.</summary>
    public string? DeviceName => OutputState.ActiveDeviceName;

    /// <summary>Format sent to the device in use, for logs (e.g. "96000 Hz, 8 ch float; resampled from 48000 Hz").</summary>
    public string? ActiveFormat { get; private set; }

    /// <summary>Why the last device attempt failed (diagnostics; may name the device).</summary>
    public string? LastError { get; private set; }

    public bool IsDeviceLost
    {
        get
        {
            lock (_gate)
            {
                return _lost;
            }
        }
    }

    public AudioOutputState OutputState
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    public void Init(ISampleProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.WaveFormat.Encoding != WaveFormatEncoding.IeeeFloat || provider.WaveFormat.Channels != AudioFormat.Channels)
        {
            throw new ArgumentException("The provider must produce stereo IEEE float samples.", nameof(provider));
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_source is not null)
            {
                throw new InvalidOperationException("Init may only be called once.");
            }

            _source = provider;
        }

        Reevaluate();
        _worker = Task.Run(WorkerAsync);
    }

    public IReadOnlyList<AudioOutputDevice> GetDevices()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                return EnumerateLocked();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LastError = $"Windows audio is unavailable ({ex.GetType().Name}: {ex.Message}).";
                return [];
            }
        }
    }

    public void SetPreferredDevice(string? deviceId, string? nameHint)
    {
        AudioOutputState? beforeInit = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _preferredId = string.IsNullOrEmpty(deviceId) ? null : deviceId;
            _preferredName = _preferredId is null ? null : nameHint;
            if (_preferredId is not null)
            {
                _failedDevices.Remove(_preferredId); // an explicit choice gets a fresh attempt
            }

            if (_source is null)
            {
                beforeInit = _state = new AudioOutputState(_preferredId, _preferredName, null, null, AudioOutputStatus.NoDevice);
            }
        }

        if (beforeInit is not null)
        {
            Raise(OutputStateChanged, beforeInit);
            return;
        }

        Reevaluate();
        Signal(urgent: false); // the worker recomputes its poll schedule
    }

    public void Play()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _wantPlaying = true;
            _player?.Play();
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            _wantPlaying = false;
            _player?.Pause();
        }
    }

    public void Stop()
    {
        WasapiPlayer? player;
        lock (_gate)
        {
            _wantPlaying = false;
            player = _player;
        }

        player?.Stop();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _wantPlaying = false;
        }

        _lifetime.Cancel();
        lock (_gate)
        {
            if (_notifications is not null)
            {
                Unsubscribe(_notifications);
                _notifications.Dispose();
                _notifications = null;
            }

            CloseLocked();
            _enumerator?.Dispose();
            _enumerator = null;
        }

        try
        {
            _worker.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }
    }

    // ---------------------------------------------------------------- re-evaluation (never on a callback thread)

    private async Task WorkerAsync()
    {
        var token = _lifetime.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var wait = NextWake();
                bool signalled = await _wake.WaitAsync(wait, token).ConfigureAwait(false);
                if (signalled && Interlocked.Exchange(ref _urgent, 0) == 0)
                {
                    // Debounce: a device change usually arrives as several notifications within a few milliseconds.
                    var until = DateTime.UtcNow + MaxDebounce;
                    while (DateTime.UtcNow < until && await _wake.WaitAsync(Debounce, token).ConfigureAwait(false))
                    {
                        if (Interlocked.Exchange(ref _urgent, 0) != 0)
                        {
                            break;
                        }
                    }
                }

                bool timedPoll = !signalled;
                try
                {
                    Reevaluate();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Device work already reports its own failures; anything else must not end recovery for good.
                    LastError = $"Audio device re-evaluation failed ({ex.GetType().Name}: {ex.Message}).";
                }

                lock (_gate)
                {
                    _poll = _state.Status == AudioOutputStatus.Ok ? MinPoll
                        : timedPoll ? TimeSpan.FromTicks(Math.Min(MaxPoll.Ticks, _poll.Ticks * 2)) : _poll;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>When to look again without a notification: never while the chosen device plays, else poll/backoff.</summary>
    private TimeSpan NextWake()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return Timeout.InfiniteTimeSpan;
            }

            if (_state.Status == AudioOutputStatus.Ok)
            {
                return Timeout.InfiniteTimeSpan;
            }

            var wait = _poll;
            var now = DateTime.UtcNow;
            foreach (var (_, failure) in _failedDevices)
            {
                // Only backoffs still running: one that already ran out is retried by the next attempt anyway (and a stale
                // entry for a device that is gone must not make this spin).
                var due = failure.RetryAt - now;
                if (due > TimeSpan.Zero && due < wait)
                {
                    wait = due;
                }
            }

            return wait;
        }
    }

    private void Signal(bool urgent)
    {
        if (urgent)
        {
            Interlocked.Exchange(ref _urgent, 1);
        }

        try
        {
            _wake.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Opens the best device per <see cref="AudioOutputRouting.Plan"/>, keeping the current stream when it still wins.</summary>
    private void Reevaluate()
    {
        AudioOutputState state;
        bool changed;
        bool raiseLost = false;
        bool raiseRestored = false;
        string? lostMessage = null;
        lock (_gate)
        {
            if (_disposed || _source is null)
            {
                return;
            }

            while (_touchedDevices.TryDequeue(out var touched))
            {
                _failedDevices.Remove(touched); // Windows reported a change: try it again at once
            }

            if (_faultedPlayer is not null)
            {
                if (ReferenceEquals(_faultedPlayer, _player))
                {
                    LastError = _faultMessage;
                    if (_activeId is not null)
                    {
                        MarkFailedLocked(_activeId);
                    }

                    CloseLocked();
                }

                _faultedPlayer = null;
            }

            IReadOnlyList<AudioOutputDevice> devices;
            try
            {
                devices = EnumerateLocked();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LastError = $"Windows audio is unavailable ({ex.GetType().Name}: {ex.Message}).";
                if (_player is not null)
                {
                    return; // a stream that still plays is kept; the next notification or poll looks again
                }

                devices = [];
            }

            AudioOutputDevice? active = null;
            var status = AudioOutputStatus.NoDevice;
            var now = DateTime.UtcNow;
            foreach (var (candidate, candidateStatus) in AudioOutputRouting.Plan(_preferredId, devices))
            {
                if (_player is not null && _activeId is not null && AudioOutputRouting.IdComparer.Equals(_activeId, candidate.Id))
                {
                    active = candidate;
                    status = candidateStatus;
                    break;
                }

                if (_failedDevices.TryGetValue(candidate.Id, out var failure) && failure.RetryAt > now)
                {
                    continue;
                }

                if (TryOpenLocked(candidate.Id))
                {
                    _failedDevices.Remove(candidate.Id);
                    active = candidate;
                    status = candidateStatus;
                    break;
                }

                MarkFailedLocked(candidate.Id);
            }

            if (active is null)
            {
                CloseLocked();
            }

            state = AudioOutputRouting.StateFor(_preferredId, _preferredName, active, status, devices);
            if (state.PreferredDeviceName is not null)
            {
                _preferredName = state.PreferredDeviceName;
            }

            changed = state != _state;
            _state = state;
            if (active is null && !_lost)
            {
                _lost = raiseLost = true;
                lostMessage = LastError ?? "No audio output device is available.";
            }
            else if (active is not null && _lost)
            {
                _lost = false;
                raiseRestored = true;
            }
        }

        if (changed)
        {
            Raise(OutputStateChanged, state);
        }

        if (raiseLost)
        {
            Raise(DeviceLost, new AudioDeviceEventArgs(lostMessage!));
        }
        else if (raiseRestored)
        {
            Raise(DeviceRestored, new AudioDeviceEventArgs($"Audio output restored on {state.ActiveDeviceName ?? "a device"}."));
        }
    }

    private void MarkFailedLocked(string id)
    {
        var backoff = _failedDevices.TryGetValue(id, out var previous)
            ? TimeSpan.FromTicks(Math.Min(MaxDeviceBackoff.Ticks, previous.Backoff.Ticks * 2))
            : MinDeviceBackoff;
        _failedDevices[id] = (DateTime.UtcNow + backoff, backoff);
    }

    private void EnsureEnumeratorLocked()
    {
        if (_enumerator is not null)
        {
            return;
        }

        // Created lazily so a machine whose audio service is unavailable still gets DeviceLost + retries.
        var enumerator = new MMDeviceEnumerator();
        try
        {
            var notifications = enumerator.CreateNotificationClient(useSynchronizationContext: false);
            notifications.DeviceStateChanged += OnDeviceStateChanged;
            notifications.DeviceAdded += OnDeviceAddedOrRemoved;
            notifications.DeviceRemoved += OnDeviceAddedOrRemoved;
            notifications.DefaultDeviceChanged += OnDefaultDeviceChanged;
            _notifications = notifications;
        }
        catch
        {
            enumerator.Dispose();
            throw;
        }

        _enumerator = enumerator;
    }

    /// <summary>Active render endpoints, default (multimedia role) first.</summary>
    private IReadOnlyList<AudioOutputDevice> EnumerateLocked()
    {
        EnsureEnumeratorLocked();
        var enumerator = _enumerator!;
        string? defaultId = null;
        if (enumerator.TryGetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia, out var defaultDevice))
        {
            using (defaultDevice)
            {
                defaultId = defaultDevice.ID;
            }
        }

        var devices = new List<AudioOutputDevice>();
        using var collection = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        foreach (var device in collection)
        {
            using (device)
            {
                var id = device.ID;
                devices.Add(new AudioOutputDevice(id, device.FriendlyName, defaultId is not null && AudioOutputRouting.IdComparer.Equals(id, defaultId)));
            }
        }

        return AudioOutputRouting.Sort(devices);
    }

    /// <summary>
    /// Initializes a stream on the endpoint; only once that worked is the current stream closed and the new one started.
    /// Returns false (current stream untouched) on failure.
    /// </summary>
    private bool TryOpenLocked(string deviceId)
    {
        MMDevice? device = null;
        WasapiPlayer? player = null;
        try
        {
            device = _enumerator!.GetDevice(deviceId);
            if (device.State != DeviceState.Active)
            {
                LastError = $"The audio device is not active ({device.State}).";
                device.Dispose();
                return false;
            }

            player = new WasapiPlayerBuilder()
                .WithDevice(device)
                .WithSharedMode()
                .WithEventSync()
                .WithLatency(_latencyMilliseconds)
                .Build();
            var (wave, description) = AdaptToDevice(_source!, player.DeviceMixFormat);
            player.PlaybackStopped += OnPlaybackStopped;
            player.Init(wave); // does not read from the source yet

            CloseLocked();
            _player = player;
            _device = device;
            _activeId = deviceId;
            ActiveFormat = description;
            if (_wantPlaying)
            {
                player.Play();
            }

            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (player is not null)
            {
                player.PlaybackStopped -= OnPlaybackStopped;
                TryDispose(player);
            }

            device?.Dispose();
            LastError = $"The audio device could not be opened ({ex.GetType().Name}: {ex.Message}).";
            return false;
        }
    }

    /// <summary>
    /// The wave provider for a device with <paramref name="mix"/> as its shared-mode mix format: the mix itself when the
    /// adapter can produce it (no engine conversion at all), else channels mapped at 48 kHz for the engine to resample.
    /// </summary>
    public static (IWaveProvider Wave, string Description) AdaptToDevice(ISampleProvider source, WaveFormat mix)
    {
        int channels = Math.Max(1, (int)mix.Channels);
        int mask = mix is WaveFormatExtensible extensible ? extensible.ChannelMask : channels switch { 1 => 0x4, 2 => 0x3, _ => 0 };
        bool mixIsFloat = mix.BitsPerSample == 32 && (mix.Encoding == WaveFormatEncoding.IeeeFloat ||
            (mix is WaveFormatExtensible e && e.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT));
        string mapping = channels switch { 1 => "stereo mixed to mono", 2 => "stereo", _ => "stereo on 1–2, rest silent" };
        if (DeviceFormatAdapter.CanResample(mix.SampleRate))
        {
            var adapted = DeviceFormatAdapter.For(source, mix.SampleRate, channels);
            var format = mixIsFloat ? mix : new WaveFormatExtensible(mix.SampleRate, 32, channels, AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT, 32, mask);
            string rate = mix.SampleRate == AudioFormat.SampleRate ? "" : $"; resampled from {AudioFormat.SampleRate} Hz";
            string conversion = mixIsFloat ? "" : $"; Windows converts float to the {mix.BitsPerSample}-bit mix format";
            return (new FloatWaveProvider(adapted, format), $"{mix.SampleRate} Hz, {channels} ch float ({mapping}){rate}{conversion}");
        }

        var mapped = DeviceFormatAdapter.For(source, AudioFormat.SampleRate, channels);
        var engineResampled = new WaveFormatExtensible(AudioFormat.SampleRate, 32, channels, AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT, 32, mask);
        return (new FloatWaveProvider(mapped, engineResampled),
            $"{AudioFormat.SampleRate} Hz, {channels} ch float ({mapping}); Windows resamples to {mix.SampleRate} Hz");
    }

    /// <summary>Disposes the player (which joins its thread) and releases the endpoint.</summary>
    private void CloseLocked()
    {
        if (_player is { } player)
        {
            _player = null;
            player.PlaybackStopped -= OnPlaybackStopped;
            TryDispose(player);
        }

        _device?.Dispose();
        _device = null;
        _activeId = null;
        ActiveFormat = null;
    }

    // ---------------------------------------------------------------- callbacks: signal only, never block or reopen inline

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        // Raised on the WASAPI thread as it exits. Lock-free on purpose (see CloseLocked).
        bool unexpected = !_disposed && sender is not null && ReferenceEquals(sender, _player) && (e.Exception is not null || _wantPlaying);
        if (!unexpected)
        {
            return;
        }

        Volatile.Write(ref _faultMessage, e.Exception is null
            ? "Audio playback stopped unexpectedly."
            : $"The audio device stopped working ({e.Exception.GetType().Name}: {e.Exception.Message}).");
        Volatile.Write(ref _faultedPlayer, sender);
        Signal(urgent: true); // fall back without the debounce delay
    }

    private void OnDeviceStateChanged(object? sender, DeviceStateChangedEventArgs e)
    {
        _touchedDevices.Enqueue(e.DeviceId);
        Signal(urgent: false);
    }

    private void OnDeviceAddedOrRemoved(object? sender, DeviceNotificationEventArgs e)
    {
        _touchedDevices.Enqueue(e.DeviceId);
        Signal(urgent: false);
    }

    private void OnDefaultDeviceChanged(object? sender, DefaultDeviceChangedEventArgs e)
    {
        if (e.Flow == DataFlow.Render && e.Role == Role.Multimedia)
        {
            Signal(urgent: false);
        }
    }

    private void Unsubscribe(MMDeviceNotificationClient notifications)
    {
        notifications.DeviceStateChanged -= OnDeviceStateChanged;
        notifications.DeviceAdded -= OnDeviceAddedOrRemoved;
        notifications.DeviceRemoved -= OnDeviceAddedOrRemoved;
        notifications.DefaultDeviceChanged -= OnDefaultDeviceChanged;
    }

    private void Raise<T>(EventHandler<T>? handler, T args)
    {
        try
        {
            handler?.Invoke(this, args);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Subscriber errors must not break device recovery.
        }
    }

    private static void TryDispose(WasapiPlayer player)
    {
        try
        {
            player.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The device may already be gone.
        }
    }

    /// <summary>Float samples as bytes, declared with the device's exact <see cref="WaveFormat"/> (including its channel mask).</summary>
    private sealed class FloatWaveProvider(ISampleProvider source, WaveFormat format) : IWaveProvider
    {
        public WaveFormat WaveFormat => format;

        public int Read(Span<byte> buffer)
        {
            var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(buffer);
            return source.Read(samples) * sizeof(float);
        }
    }
}
