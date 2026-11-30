using System.Runtime;
using NAudio.Wave;
using SabhaMujic.Audio.Output;
using SabhaMujic.Contracts;
using Xunit.Abstractions;

namespace SabhaMujic.Audio.Tests;

/// <summary>A 48 kHz stereo source that counts frames and produces a known signal.</summary>
internal sealed class ScriptedSource(Func<long, (float Left, float Right)> signal) : ISampleProvider
{
    public long FramesRead { get; private set; }

    public WaveFormat WaveFormat { get; } = AudioFormat.WaveFormat;

    public int Read(Span<float> buffer)
    {
        int frames = buffer.Length / 2;
        for (int f = 0; f < frames; f++)
        {
            var (l, r) = signal(FramesRead + f);
            buffer[2 * f] = l;
            buffer[2 * f + 1] = r;
        }

        FramesRead += frames;
        return frames * 2;
    }

    /// <summary>Exactly representable, distinct per frame: L = n + 1, R = -(n + 1) (scaled).</summary>
    public static ScriptedSource Ramp() => new(n => ((n + 1) / 65536f, -(n + 1) / 65536f));

    public static ScriptedSource Sine(double hz, float amplitude = 0.5f) =>
        new(n =>
        {
            float v = amplitude * (float)Math.Sin(2 * Math.PI * hz * n / AudioFormat.SampleRate);
            return (v, -v);
        });
}

public class DeviceFormatAdapterTests
{
    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    [InlineData(64)]
    public void Stereo_goes_to_channels_1_and_2_and_every_other_channel_is_silent(int channels)
    {
        var source = ScriptedSource.Ramp();
        var adapter = new DeviceFormatAdapter(source, AudioFormat.SampleRate, channels);
        Assert.Equal(channels, adapter.WaveFormat.Channels);
        Assert.Equal(AudioFormat.SampleRate, adapter.WaveFormat.SampleRate);
        Assert.Equal(WaveFormatEncoding.IeeeFloat, adapter.WaveFormat.Encoding);
        Assert.False(adapter.Resamples);

        long frame = 0;
        foreach (int frames in new[] { 1, 480, 7, 1024, 333 })
        {
            var buffer = new float[frames * channels];
            Array.Fill(buffer, float.NaN); // every sample must be written
            Assert.Equal(buffer.Length, adapter.Read(buffer));
            for (int f = 0; f < frames; f++, frame++)
            {
                Assert.Equal((frame + 1) / 65536f, buffer[f * channels]);
                Assert.Equal(-(frame + 1) / 65536f, buffer[f * channels + 1]);
                for (int c = 2; c < channels; c++)
                {
                    Assert.Equal(0f, buffer[f * channels + c]);
                }
            }
        }

        Assert.Equal(frame, source.FramesRead);
    }

    [Fact]
    public void A_mono_device_gets_the_average_of_left_and_right()
    {
        var source = new ScriptedSource(n => (0.5f, 0.25f));
        var adapter = new DeviceFormatAdapter(source, AudioFormat.SampleRate, 1);
        var buffer = new float[100];
        Assert.Equal(100, adapter.Read(buffer));
        Assert.All(buffer, s => Assert.Equal(0.375f, s));
    }

    [Fact]
    public void A_48k_stereo_device_gets_the_source_itself()
    {
        var source = ScriptedSource.Ramp();
        Assert.Same(source, DeviceFormatAdapter.For(source, AudioFormat.SampleRate, 2));
        Assert.IsType<DeviceFormatAdapter>(DeviceFormatAdapter.For(source, AudioFormat.SampleRate, 8));
        Assert.IsType<DeviceFormatAdapter>(DeviceFormatAdapter.For(source, 96_000, 2));
    }

    [Fact]
    public void A_short_source_read_is_padded_with_silence_and_partial_frames_are_never_written()
    {
        var short1 = new ShortSource(30);
        var adapter = new DeviceFormatAdapter(short1, AudioFormat.SampleRate, 4);
        var buffer = new float[4 * 50 + 3];
        Array.Fill(buffer, float.NaN);
        Assert.Equal(4 * 50, adapter.Read(buffer));
        Assert.Equal(1f, buffer[4 * 29]);       // frame 29 came from the source
        Assert.Equal(0f, buffer[4 * 30]);       // frame 30 is padding
        Assert.True(float.IsNaN(buffer[^1]));  // the trailing partial frame is untouched
    }

    [Theory]
    [InlineData(44_100, 8)]
    [InlineData(88_200, 16)]
    [InlineData(96_000, 2)]
    [InlineData(48_000, 64)]
    public void Reading_does_not_allocate_in_steady_state(int rate, int channels)
    {
        Assert.True(GCSettings.LatencyMode == GCLatencyMode.Batch, "allocation tests need non-concurrent GC");
        var adapter = new DeviceFormatAdapter(ScriptedSource.Sine(440), rate, channels);
        var buffer = new float[rate / 5 * channels];
        int[] sizes = [rate / 100, 441, 1, 960, rate / 10, 37];
        for (int i = 0; i < 50; i++)
        {
            adapter.Read(buffer.AsSpan(0, sizes[i % sizes.Length] * channels)); // warm-up (JIT)
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 2_000; i++)
        {
            adapter.Read(buffer.AsSpan(0, sizes[i % sizes.Length] * channels));
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void Every_standard_device_rate_is_converted_here_and_exotic_ones_are_refused()
    {
        foreach (var rate in new[] { 8_000, 11_025, 16_000, 22_050, 32_000, 44_100, 48_000, 88_200, 96_000, 176_400, 192_000, 352_800, 384_000 })
        {
            Assert.True(DeviceFormatAdapter.CanResample(rate), $"{rate} Hz");
        }

        Assert.False(DeviceFormatAdapter.CanResample(47_999));
        Assert.False(DeviceFormatAdapter.CanResample(5_000)); // more than 8x decimation
        Assert.Throws<NotSupportedException>(() => new DeviceFormatAdapter(ScriptedSource.Ramp(), 47_999, 2));
    }

    private sealed class ShortSource(int frames) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = AudioFormat.WaveFormat;

        public int Read(Span<float> buffer)
        {
            int n = Math.Min(buffer.Length, frames * 2);
            buffer[..n].Fill(1f);
            return n;
        }
    }
}

public class PolyphaseResamplerTests(ITestOutputHelper log)
{
    [Theory]
    [InlineData(44_100, 147, 160)]
    [InlineData(88_200, 147, 80)]
    [InlineData(96_000, 2, 1)]
    [InlineData(32_000, 2, 3)]
    public void Ratio_is_reduced_exactly(int rate, int up, int down)
    {
        var resampler = new PolyphaseResampler(AudioFormat.SampleRate, rate);
        Assert.Equal((up, down), (resampler.Up, resampler.Down));
    }

    /// <summary>A 1 kHz sine comes out as a 1 kHz sine at the device rate, delayed by exactly the filter's group delay.</summary>
    [Theory]
    [InlineData(44_100)]
    [InlineData(88_200)]
    [InlineData(96_000)]
    public void A_sine_is_converted_with_the_correct_frequency_and_amplitude(int rate)
    {
        const double hz = 1000;
        var source = ScriptedSource.Sine(hz);
        var resampler = new PolyphaseResampler(AudioFormat.SampleRate, rate);
        var output = Render(resampler, source, rate); // one second
        int skip = (int)Math.Ceiling(resampler.LatencyOutputFrames * 2) + 16;
        double maxError = 0;
        for (int n = skip; n < output.Length / 2; n++)
        {
            // Output n samples the input at t = (n·M - center) / L input frames.
            double t = (n * (double)resampler.Down - (64.0 * resampler.Up - 1) / 2) / resampler.Up;
            double expected = 0.5 * Math.Sin(2 * Math.PI * hz * t / AudioFormat.SampleRate);
            maxError = Math.Max(maxError, Math.Abs(output[2 * n] - expected));
            maxError = Math.Max(maxError, Math.Abs(output[2 * n + 1] + expected));
        }

        log.WriteLine($"48000 -> {rate}: max error {maxError:E2}, latency {resampler.LatencyOutputFrames:F1} frames");
        Assert.True(maxError < 1e-4, $"max error {maxError}");
    }

    [Fact]
    public void Input_is_consumed_at_exactly_the_rational_rate_without_drift()
    {
        var source = ScriptedSource.Ramp();
        var resampler = new PolyphaseResampler(AudioFormat.SampleRate, 44_100);
        var random = new Random(5);
        var buffer = new float[2 * 4410];
        long produced = 0;
        for (int i = 0; i < 3_000; i++) // ~2.5 minutes of output in random period sizes
        {
            int frames = random.Next(1, 4410);
            resampler.Process(buffer.AsSpan(0, frames * 2), source.Read);
            produced += frames;
        }

        // Output n needs input frame floor(n·M / L); the last one produced is n = produced - 1.
        Assert.Equal((produced - 1) * 160 / 147 + 1, source.FramesRead);
    }

    [Fact]
    public void Dc_passes_with_unity_gain_on_every_phase()
    {
        var source = new ScriptedSource(_ => (0.25f, -0.5f));
        var resampler = new PolyphaseResampler(AudioFormat.SampleRate, 44_100);
        var output = Render(resampler, source, 44_100);
        for (int n = 200; n < output.Length / 2; n++)
        {
            Assert.InRange(output[2 * n], 0.25f - 1e-5f, 0.25f + 1e-5f);
            Assert.InRange(output[2 * n + 1], -0.5f - 1e-5f, -0.5f + 1e-5f);
        }
    }

    /// <summary>Content above the device's Nyquist must not fold back as an audible alias.</summary>
    [Fact]
    public void A_tone_above_the_output_nyquist_is_rejected()
    {
        var source = ScriptedSource.Sine(23_000);
        var resampler = new PolyphaseResampler(AudioFormat.SampleRate, 44_100);
        var output = Render(resampler, source, 44_100);
        double sum = 0;
        int count = 0;
        for (int n = 500; n < output.Length / 2; n++, count++)
        {
            sum += output[2 * n] * (double)output[2 * n];
        }

        double rms = Math.Sqrt(sum / count);
        double db = 20 * Math.Log10(rms / (0.5 / Math.Sqrt(2)));
        log.WriteLine($"23 kHz alias at 44.1 kHz: {db:F1} dB");
        Assert.True(db < -60, $"{db} dB");
    }

    [Fact]
    public void Processing_does_not_allocate()
    {
        Assert.True(GCSettings.LatencyMode == GCLatencyMode.Batch, "allocation tests need non-concurrent GC");
        var source = ScriptedSource.Sine(440);
        var resampler = new PolyphaseResampler(AudioFormat.SampleRate, 44_100, maxOutputFrames: 4410);
        PolyphaseResampler.SampleReader read = source.Read;
        var buffer = new float[2 * 4410];
        int[] sizes = [441, 1, 4410, 960, 13];
        for (int i = 0; i < 20; i++)
        {
            resampler.Process(buffer.AsSpan(0, 2 * sizes[i % sizes.Length]), read);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 2_000; i++)
        {
            resampler.Process(buffer.AsSpan(0, 2 * sizes[i % sizes.Length]), read);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    private static float[] Render(PolyphaseResampler resampler, ScriptedSource source, int frames)
    {
        var output = new float[frames * 2];
        int done = 0;
        int chunk = 0;
        while (done < frames)
        {
            int n = Math.Min(frames - done, 100 + chunk++ * 37 % 900);
            resampler.Process(output.AsSpan(done * 2, n * 2), source.Read);
            done += n;
        }

        return output;
    }
}

public class AudioOutputRoutingTests
{
    private static readonly AudioOutputDevice Speakers = new("{0.0.0.00000000}.{speakers}", "Speakers", true);
    private static readonly AudioOutputDevice Dante = new("{0.0.0.00000000}.{dante}", "Dante Virtual Soundcard", false);

    [Fact]
    public void Without_a_preference_the_default_device_plays()
    {
        var plan = AudioOutputRouting.Plan(null, [Dante, Speakers]);
        Assert.Equal([(Speakers, AudioOutputStatus.Ok)], plan);
    }

    [Fact]
    public void The_preferred_device_comes_first_then_the_default_as_fallback()
    {
        Assert.Equal([(Dante, AudioOutputStatus.Ok), (Speakers, AudioOutputStatus.Fallback)],
            AudioOutputRouting.Plan(Dante.Id.ToUpperInvariant(), [Speakers, Dante])); // ids compare case-insensitively
        Assert.Equal([(Speakers, AudioOutputStatus.Fallback)], AudioOutputRouting.Plan(Dante.Id, [Speakers]));
        Assert.Equal([(Speakers, AudioOutputStatus.Ok)], AudioOutputRouting.Plan(Speakers.Id, [Speakers, Dante]));
        Assert.Empty(AudioOutputRouting.Plan(Dante.Id, []));
        Assert.Equal([(Dante, AudioOutputStatus.Ok)], AudioOutputRouting.Plan(Dante.Id, [Dante])); // no default at all
    }

    [Fact]
    public void Devices_are_sorted_default_first()
    {
        var sorted = AudioOutputRouting.Sort([Dante, new AudioOutputDevice("x", "A headset", false), Speakers]);
        Assert.Equal(["Speakers", "A headset", "Dante Virtual Soundcard"], sorted.Select(d => d.Name));
    }
}

/// <summary>The scriptable devices of <see cref="NullRealtimeOutput"/>: choose, lose, regain, follow the default.</summary>
public class NullOutputDeviceTests
{
    private const string Dante = "dante";

    private static NullRealtimeOutput Started(out List<AudioOutputState> states, out List<string> events)
    {
        var output = NullRealtimeOutput.CreateManual();
        var s = new List<AudioOutputState>();
        var e = new List<string>();
        output.OutputStateChanged += (_, state) => { lock (s) { s.Add(state); } };
        output.DeviceLost += (_, _) => { lock (e) { e.Add("lost"); } };
        output.DeviceRestored += (_, _) => { lock (e) { e.Add("restored"); } };
        output.AddDevice(Dante, "Dante Virtual Soundcard");
        output.Init(new ScriptedSource(_ => (0.1f, 0.1f)));
        output.Play();
        states = s;
        events = e;
        return output;
    }

    [Fact]
    public void Choose_lose_regain_and_lose_everything()
    {
        using var output = Started(out var states, out var events);
        Assert.Equal(new AudioOutputState(null, null, NullRealtimeOutput.DefaultDeviceId, NullRealtimeOutput.DefaultDeviceName, AudioOutputStatus.Ok),
            output.OutputState);
        Assert.Equal([NullRealtimeOutput.DefaultDeviceId, Dante], output.GetDevices().Select(d => d.Id));
        Assert.True(output.GetDevices()[0].IsSystemDefault);

        output.SetPreferredDevice(Dante, "Dante");
        Assert.Equal(new AudioOutputState(Dante, "Dante Virtual Soundcard", Dante, "Dante Virtual Soundcard", AudioOutputStatus.Ok), output.OutputState);

        output.RemoveDevice(Dante);
        Assert.Equal(new AudioOutputState(Dante, "Dante Virtual Soundcard", NullRealtimeOutput.DefaultDeviceId, NullRealtimeOutput.DefaultDeviceName,
            AudioOutputStatus.Fallback), output.OutputState);
        Assert.Equal(480, output.Pump(480)); // still playing, on the default

        output.AddDevice(Dante, "Dante Virtual Soundcard");
        Assert.Equal(AudioOutputStatus.Ok, output.OutputState.Status);
        Assert.Equal(Dante, output.OutputState.ActiveDeviceId);

        output.RemoveDevice(Dante);
        output.RemoveDevice(NullRealtimeOutput.DefaultDeviceId);
        Assert.Equal(new AudioOutputState(Dante, "Dante Virtual Soundcard", null, null, AudioOutputStatus.NoDevice), output.OutputState);
        Assert.Equal(0, output.Pump(480)); // nothing renders without a device
        Assert.Equal(["lost"], events);

        output.AddDevice(Dante, "Dante Virtual Soundcard");
        Assert.Equal(AudioOutputStatus.Ok, output.OutputState.Status);
        Assert.Equal(["lost", "restored"], events);
        Assert.Equal(480, output.Pump(480));

        Assert.Equal(
            [AudioOutputStatus.Ok, AudioOutputStatus.Ok, AudioOutputStatus.Fallback, AudioOutputStatus.Ok, AudioOutputStatus.Fallback,
                AudioOutputStatus.NoDevice, AudioOutputStatus.Ok],
            states.Select(s => s.Status));
    }

    [Fact]
    public void A_failing_device_falls_back_and_switches_back_when_it_works_again()
    {
        using var output = Started(out _, out var events);
        output.SetPreferredDevice(Dante, null);
        output.SetDeviceFailing(Dante, true);
        Assert.Equal(AudioOutputStatus.Fallback, output.OutputState.Status);
        Assert.Equal("Dante Virtual Soundcard", output.OutputState.PreferredDeviceName); // still listed: its name is known
        output.SetDeviceFailing(Dante, false);
        Assert.Equal(AudioOutputStatus.Ok, output.OutputState.Status);
        Assert.Empty(events); // sound never stopped
    }

    [Fact]
    public void Without_a_preference_the_output_follows_the_default_device()
    {
        using var output = Started(out _, out _);
        output.SetDefaultDevice(Dante);
        Assert.Equal(new AudioOutputState(null, null, Dante, "Dante Virtual Soundcard", AudioOutputStatus.Ok), output.OutputState);
        output.SetPreferredDevice(NullRealtimeOutput.DefaultDeviceId, null);
        output.SetPreferredDevice(null, "ignored");
        Assert.Equal(new AudioOutputState(null, null, Dante, "Dante Virtual Soundcard", AudioOutputStatus.Ok), output.OutputState);
    }

    [Fact]
    public void A_preference_set_before_init_is_used_by_the_first_open_and_keeps_its_name_while_missing()
    {
        using var output = NullRealtimeOutput.CreateManual();
        output.SetPreferredDevice(Dante, "Dante Virtual Soundcard");
        Assert.Equal(AudioOutputStatus.NoDevice, output.OutputState.Status); // not open yet
        output.Init(new ScriptedSource(_ => (0f, 0f)));
        Assert.Equal(new AudioOutputState(Dante, "Dante Virtual Soundcard", NullRealtimeOutput.DefaultDeviceId, NullRealtimeOutput.DefaultDeviceName,
            AudioOutputStatus.Fallback), output.OutputState);
        output.AddDevice(Dante, "DVS (renamed)");
        Assert.Equal(new AudioOutputState(Dante, "DVS (renamed)", Dante, "DVS (renamed)", AudioOutputStatus.Ok), output.OutputState);
    }
}

public class EngineAudioOutputStateTests
{
    [Fact]
    public async Task The_published_state_carries_the_output_state_and_changes_with_it()
    {
        using var h = new EngineHarness();
        await h.Engine.SyncAsync();
        Assert.Equal(new AudioOutputStateDto(null, null, NullRealtimeOutput.DefaultDeviceName, AudioOutputStatus.Ok), h.State.AudioOutput);
        long revision = h.State.Revision;

        h.Output.AddDevice("dante", "Dante Virtual Soundcard");
        h.Output.SetPreferredDevice("dante", null);
        h.Output.RemoveDevice("dante");
        await h.Engine.SyncAsync();
        await h.Engine.SyncAsync();

        var state = h.State;
        Assert.Equal(new AudioOutputStateDto("dante", "Dante Virtual Soundcard", NullRealtimeOutput.DefaultDeviceName, AudioOutputStatus.Fallback),
            state.AudioOutput);
        Assert.True(state.Revision > revision);
        Assert.Contains(h.States, s => s.AudioOutput?.Status == AudioOutputStatus.Fallback);
        Assert.Null(state.ErrorMessage); // still playing: not an error

        h.Output.RemoveDevice(NullRealtimeOutput.DefaultDeviceId);
        await h.Engine.SyncAsync();
        await h.Engine.SyncAsync();
        Assert.Equal(AudioOutputStatus.NoDevice, h.State.AudioOutput?.Status);
        Assert.NotNull(h.State.ErrorMessage); // the existing device-lost message
    }
}
