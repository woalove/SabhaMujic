using NAudio.Wave;

namespace SabhaMujic.Audio.Output;

/// <summary>
/// Adapts the 48 kHz stereo mix to a device's own shared-mode format, so the Windows audio engine has nothing left to
/// convert (no channel matrixing, no engine resampling):
/// <list type="bullet">
/// <item>Channels: left goes to channel 1 and right to channel 2; every other channel is silent (a Dante Virtual
/// Soundcard endpoint may have 4, 8, 16 … 64 channels). A mono device gets (L + R) / 2.</item>
/// <item>Rate: a <see cref="PolyphaseResampler"/> converts 48 kHz to the device rate (44.1, 88.2, 96 kHz …) when they
/// differ.</item>
/// </list>
/// Output is 32-bit float, interleaved. No allocations per <see cref="Read"/> once warmed up to the largest request
/// (buffers are sized for one second up front).
/// </summary>
public sealed class DeviceFormatAdapter : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly PolyphaseResampler? _resampler;
    private readonly PolyphaseResampler.SampleReader? _readSource;
    private float[] _stereo;

    /// <param name="source">The 48 kHz stereo float mix.</param>
    /// <param name="sampleRate">Device rate; must satisfy <see cref="CanResample"/> when it differs from the source.</param>
    /// <param name="channels">Device channel count (1 or more).</param>
    public DeviceFormatAdapter(ISampleProvider source, int sampleRate, int channels)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleRate, 1);
        if (source.WaveFormat.Channels != AudioFormat.Channels || source.WaveFormat.Encoding != WaveFormatEncoding.IeeeFloat)
        {
            throw new ArgumentException("The source must be stereo float.", nameof(source));
        }

        _source = source;
        _channels = channels;
        int sourceRate = source.WaveFormat.SampleRate;
        if (sampleRate != sourceRate)
        {
            _resampler = new PolyphaseResampler(sourceRate, sampleRate, maxOutputFrames: sampleRate);
            _readSource = ReadSource; // created once: a method-group conversion per Read would allocate
        }

        _stereo = new float[sampleRate * AudioFormat.Channels];
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
    }

    public WaveFormat WaveFormat { get; }

    /// <summary>True when the rate differs from the source and is converted here.</summary>
    public bool Resamples => _resampler is not null;

    /// <summary>Whether this adapter can convert 48 kHz to <paramref name="sampleRate"/> itself.</summary>
    public static bool CanResample(int sampleRate) => sampleRate == AudioFormat.SampleRate || PolyphaseResampler.IsSupported(AudioFormat.SampleRate, sampleRate);

    /// <summary>
    /// The provider to hand a device with this format: <paramref name="source"/> itself when the device is 48 kHz stereo,
    /// otherwise an adapter.
    /// </summary>
    public static ISampleProvider For(ISampleProvider source, int sampleRate, int channels) =>
        sampleRate == source.WaveFormat.SampleRate && channels == AudioFormat.Channels ? source : new DeviceFormatAdapter(source, sampleRate, channels);

    /// <summary>Fills whole frames only; always returns a full buffer (the mix never ends), padding a short source read with silence.</summary>
    public int Read(Span<float> buffer)
    {
        int frames = buffer.Length / _channels;
        if (frames == 0)
        {
            return 0;
        }

        if (_stereo.Length < frames * AudioFormat.Channels)
        {
            _stereo = new float[frames * AudioFormat.Channels]; // a larger request than ever before: grow once
        }

        var stereo = _stereo.AsSpan(0, frames * AudioFormat.Channels);
        if (_resampler is not null)
        {
            _resampler.Process(stereo, _readSource!);
        }
        else
        {
            int read = Math.Max(0, _source.Read(stereo));
            if (read < stereo.Length)
            {
                stereo[read..].Clear();
            }
        }

        Spread(stereo, buffer[..(frames * _channels)], _channels);
        return frames * _channels;
    }

    /// <summary>Stereo frames → <paramref name="channels"/>-channel frames: L → 1, R → 2, silence elsewhere (mono: average).</summary>
    public static void Spread(ReadOnlySpan<float> stereo, Span<float> output, int channels)
    {
        int frames = stereo.Length / AudioFormat.Channels;
        if (channels == AudioFormat.Channels)
        {
            stereo[..(frames * 2)].CopyTo(output);
            return;
        }

        if (channels == 1)
        {
            for (int f = 0; f < frames; f++)
            {
                output[f] = 0.5f * (stereo[2 * f] + stereo[2 * f + 1]);
            }

            return;
        }

        output[..(frames * channels)].Clear();
        for (int f = 0, o = 0; f < frames; f++, o += channels)
        {
            output[o] = stereo[2 * f];
            output[o + 1] = stereo[2 * f + 1];
        }
    }

    private int ReadSource(Span<float> buffer) => _source.Read(buffer);
}
