using System.Diagnostics;
using NAudio.Wave;
using SabhaMujic.Contracts;

namespace SabhaMujic.Audio.Output;

/// <summary>Receives every rendered block (interleaved samples). Runs on the render thread; must not block.</summary>
public delegate void RenderedSamplesHandler(ReadOnlySpan<float> samples);

/// <summary>
/// An output without a device, for tests, Linux hosts and soak runs.
/// <list type="bullet">
/// <item>Real-time mode: a background thread pulls 10 ms blocks at real time × <see cref="SpeedFactor"/>.</item>
/// <item>Manual mode (<see cref="CreateManual"/>): nothing runs by itself; <see cref="Pump(int)"/> renders an exact number
/// of frames on the calling thread, waiting for read-ahead first so results are deterministic.</item>
/// </list>
/// <para>
/// Devices are scripted (<see cref="AddDevice"/>, <see cref="RemoveDevice"/>, <see cref="SetDefaultDevice"/>,
/// <see cref="SetDeviceFailing"/>) so device selection, fallback and switch-back can be tested without hardware. It starts
/// with one default device, <see cref="DefaultDeviceId"/>. Routing follows <see cref="AudioOutputRouting"/> exactly like
/// the WASAPI output; while no device works (<see cref="AudioOutputStatus.NoDevice"/>) nothing is rendered and
/// <see cref="DeviceLost"/> is raised, like a real device loss.
/// </para>
/// </summary>
public sealed class NullRealtimeOutput : ISelectableAudioOutput
{
    public const int BlockFrames = 480;

    /// <summary>Id of the device every instance starts with (the system default).</summary>
    public const string DefaultDeviceId = "null-output";

    public const string DefaultDeviceName = "Silent output";

    private readonly object _gate = new();
    private readonly float[] _block = new float[BlockFrames * AudioFormat.Channels];
    private ISampleProvider? _provider;
    private Thread? _thread;
    private volatile PlaybackState _state = PlaybackState.Stopped;
    private volatile bool _disposed;
    private long _framesRendered;
    private double _speedFactor;

    // Scripted devices (guarded by _gate).
    private readonly List<FakeDevice> _devices = [new(DefaultDeviceId, DefaultDeviceName)];
    private string? _defaultDeviceId = DefaultDeviceId;
    private string? _preferredId;
    private string? _preferredName;
    private bool _initialized;
    private bool _lost;
    private AudioOutputState _outputState = AudioOutputState.None;
    private volatile bool _hasDevice = true;

    /// <param name="speedFactor">Real-time multiplier for the background thread (ignored in manual mode).</param>
    /// <param name="manual">True for <see cref="Pump(int)"/>-driven rendering without a thread.</param>
    public NullRealtimeOutput(double speedFactor = 1.0, bool manual = false)
    {
        SpeedFactor = speedFactor;
        IsManual = manual;
    }

    public event EventHandler<AudioDeviceEventArgs>? DeviceLost;

    public event EventHandler<AudioDeviceEventArgs>? DeviceRestored;

    public event EventHandler<AudioOutputState>? OutputStateChanged;

    public bool IsManual { get; }

    public double SpeedFactor
    {
        get => Volatile.Read(ref _speedFactor);
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, 0);
            Volatile.Write(ref _speedFactor, value);
        }
    }

    public PlaybackState State => _state;

    public long FramesRendered => Interlocked.Read(ref _framesRendered);

    /// <summary>Optional tap that sees every rendered block (metering, tests).</summary>
    public RenderedSamplesHandler? Tap { get; set; }

    /// <summary>Maximum time a manual pump waits for read-ahead per block.</summary>
    public TimeSpan ReadAheadTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public static NullRealtimeOutput CreateManual() => new(1.0, manual: true);

    public void Init(ISampleProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (provider.WaveFormat.Channels != AudioFormat.Channels)
        {
            throw new ArgumentException("The provider must be stereo.", nameof(provider));
        }

        _provider = provider;
        lock (_gate)
        {
            _initialized = true;
        }

        Reevaluate();
    }

    public AudioOutputState OutputState
    {
        get
        {
            lock (_gate)
            {
                return _outputState;
            }
        }
    }

    public IReadOnlyList<AudioOutputDevice> GetDevices()
    {
        lock (_gate)
        {
            return AudioOutputRouting.Sort(ListedLocked());
        }
    }

    public void SetPreferredDevice(string? deviceId, string? nameHint)
    {
        lock (_gate)
        {
            _preferredId = deviceId;
            _preferredName = deviceId is null ? null : nameHint;
            if (!_initialized)
            {
                _outputState = AudioOutputRouting.StateFor(_preferredId, _preferredName, null, AudioOutputStatus.NoDevice, ListedLocked());
                return;
            }
        }

        Reevaluate();
    }

    /// <summary>Scripting: a device appears (optionally as the new system default).</summary>
    public void AddDevice(string id, string name, bool makeDefault = false) => Script(() =>
    {
        _devices.RemoveAll(d => AudioOutputRouting.IdComparer.Equals(d.Id, id));
        _devices.Add(new FakeDevice(id, name));
        if (makeDefault)
        {
            _defaultDeviceId = id;
        }
    });

    /// <summary>Scripting: a device disappears (unplugged, disabled, Dante Virtual Soundcard stopped).</summary>
    public void RemoveDevice(string id) => Script(() =>
    {
        _devices.RemoveAll(d => AudioOutputRouting.IdComparer.Equals(d.Id, id));
        if (_defaultDeviceId is not null && AudioOutputRouting.IdComparer.Equals(_defaultDeviceId, id))
        {
            _defaultDeviceId = null;
        }
    });

    /// <summary>Scripting: the system default device changes (null: no default).</summary>
    public void SetDefaultDevice(string? id) => Script(() => _defaultDeviceId = id);

    /// <summary>Scripting: a listed device fails to open or stops working (true), or works again (false).</summary>
    public void SetDeviceFailing(string id, bool failing) => Script(() =>
    {
        foreach (var device in _devices)
        {
            if (AudioOutputRouting.IdComparer.Equals(device.Id, id))
            {
                device.Failing = failing;
            }
        }
    });

    public void Play()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_provider is null)
        {
            throw new InvalidOperationException("Init must be called before Play.");
        }

        _state = PlaybackState.Playing;
        if (!IsManual)
        {
            lock (_gate)
            {
                if (_thread is null)
                {
                    _thread = new Thread(Run) { IsBackground = true, Name = "SabhaMujic null audio output", Priority = ThreadPriority.Highest };
                    _thread.Start();
                }
            }
        }
    }

    public void Pause() => _state = PlaybackState.Paused;

    public void Stop() => _state = PlaybackState.Stopped;

    /// <summary>Manual mode: renders <paramref name="frames"/> frames (discarding them) if playing. Returns frames rendered.</summary>
    public int Pump(int frames)
    {
        int done = 0;
        while (done < frames)
        {
            int n = Math.Min(BlockFrames, frames - done);
            int rendered = Pump(_block.AsSpan(0, n * AudioFormat.Channels));
            if (rendered == 0)
            {
                break;
            }

            done += rendered;
        }

        return done;
    }

    /// <summary>Manual mode: renders into <paramref name="destination"/> (interleaved stereo) in 10 ms blocks. Returns frames rendered.</summary>
    public int Pump(Span<float> destination)
    {
        if (!IsManual)
        {
            throw new InvalidOperationException("Pump is only available in manual mode.");
        }

        var provider = _provider;
        if (provider is null || _state != PlaybackState.Playing || !_hasDevice)
        {
            return 0;
        }

        int frames = destination.Length / AudioFormat.Channels;
        int done = 0;
        while (done < frames)
        {
            int n = Math.Min(BlockFrames, frames - done);
            if (provider is IReadAheadSampleProvider readAhead)
            {
                readAhead.WaitForReadAhead(n, ReadAheadTimeout);
            }

            RenderBlock(provider, destination.Slice(done * AudioFormat.Channels, n * AudioFormat.Channels));
            done += n;
        }

        return done;
    }

    /// <summary>Raises <see cref="DeviceLost"/> (fault-injection for tests).</summary>
    public void SimulateDeviceLost(string message = "Simulated device loss") => DeviceLost?.Invoke(this, new AudioDeviceEventArgs(message));

    /// <summary>Raises <see cref="DeviceRestored"/> (fault-injection for tests).</summary>
    public void SimulateDeviceRestored(string message = "Simulated device restored") => DeviceRestored?.Invoke(this, new AudioDeviceEventArgs(message));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _state = PlaybackState.Stopped;
        _thread?.Join(TimeSpan.FromSeconds(2));
    }

    private void Script(Action change)
    {
        lock (_gate)
        {
            change();
        }

        Reevaluate();
    }

    private IReadOnlyList<AudioOutputDevice> ListedLocked() =>
        _devices.Select(d => new AudioOutputDevice(d.Id, d.Name,
            _defaultDeviceId is not null && AudioOutputRouting.IdComparer.Equals(d.Id, _defaultDeviceId))).ToArray();

    /// <summary>Routes like the WASAPI output: the first planned device that is not failing wins.</summary>
    private void Reevaluate()
    {
        AudioOutputState state;
        bool changed;
        bool raiseLost = false;
        bool raiseRestored = false;
        lock (_gate)
        {
            if (!_initialized || _disposed)
            {
                return;
            }

            var listed = ListedLocked();
            AudioOutputDevice? active = null;
            var status = AudioOutputStatus.NoDevice;
            foreach (var (device, candidateStatus) in AudioOutputRouting.Plan(_preferredId, listed))
            {
                if (!_devices.Single(d => AudioOutputRouting.IdComparer.Equals(d.Id, device.Id)).Failing)
                {
                    active = device;
                    status = candidateStatus;
                    break;
                }
            }

            state = AudioOutputRouting.StateFor(_preferredId, _preferredName, active, status, listed);
            if (state.PreferredDeviceName is not null)
            {
                _preferredName = state.PreferredDeviceName;
            }

            changed = state != _outputState;
            _outputState = state;
            _hasDevice = active is not null;
            if (active is null && !_lost)
            {
                _lost = raiseLost = true;
            }
            else if (active is not null && _lost)
            {
                _lost = false;
                raiseRestored = true;
            }
        }

        if (changed)
        {
            OutputStateChanged?.Invoke(this, state);
        }

        if (raiseLost)
        {
            DeviceLost?.Invoke(this, new AudioDeviceEventArgs("No audio output device is available."));
        }
        else if (raiseRestored)
        {
            DeviceRestored?.Invoke(this, new AudioDeviceEventArgs($"Audio output restored on {state.ActiveDeviceName}."));
        }
    }

    private sealed class FakeDevice(string id, string name)
    {
        public string Id { get; } = id;

        public string Name { get; } = name;

        public bool Failing { get; set; }
    }

    private void RenderBlock(ISampleProvider provider, Span<float> destination)
    {
        int read = provider.Read(destination);
        if (read < destination.Length)
        {
            destination[Math.Max(0, read)..].Clear();
        }

        Tap?.Invoke(destination);
        Interlocked.Add(ref _framesRendered, destination.Length / AudioFormat.Channels);
    }

    private void Run()
    {
        var clock = Stopwatch.StartNew();
        double renderedAtClock = 0;
        bool wasPlaying = false;
        while (!_disposed)
        {
            var provider = _provider;
            if (_state != PlaybackState.Playing || provider is null || !_hasDevice)
            {
                wasPlaying = false;
                Thread.Sleep(5);
                continue;
            }

            if (!wasPlaying)
            {
                clock.Restart();
                renderedAtClock = 0;
                wasPlaying = true;
            }

            double due = clock.Elapsed.TotalSeconds * AudioFormat.SampleRate * SpeedFactor - renderedAtClock;
            int blocks = (int)Math.Min(due / BlockFrames, 100); // at most 1 s of catch-up per wake
            for (int i = 0; i < blocks && _state == PlaybackState.Playing; i++)
            {
                RenderBlock(provider, _block);
                renderedAtClock += BlockFrames;
            }

            if (due > 100.0 * BlockFrames * 2)
            {
                renderedAtClock = clock.Elapsed.TotalSeconds * AudioFormat.SampleRate * SpeedFactor; // fell behind; drop the backlog
            }

            Thread.Sleep(blocks > 0 ? 0 : 1);
        }
    }
}
