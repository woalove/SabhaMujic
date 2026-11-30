namespace SabhaMujic.Audio.Output;

/// <summary>
/// Stereo, rational-ratio (L/M) polyphase resampler with a Kaiser-windowed sinc low-pass. Converts the 48 kHz mix to a
/// device rate such as 44.1, 88.2 or 96 kHz exactly (an integer phase/position, so it never drifts).
/// <para>
/// Output-driven: <see cref="Process"/> fills exactly the requested number of output frames and pulls exactly the input it
/// needs through a callback. No allocations after construction while requests stay within <c>maxOutputFrames</c>
/// (a larger request grows the input buffer once).
/// </para>
/// </summary>
public sealed class PolyphaseResampler
{
    /// <summary>Largest interpolation factor (L) supported; covers every standard rate from 48 kHz (147 for the 44.1 kHz family).</summary>
    public const int MaxPhases = 1024;

    private const int Channels = 2;

    private readonly int _up;
    private readonly int _down;
    private readonly int _taps;
    private readonly float[] _coefficients; // [phase * _taps + j], applied to x[k - j]
    private float[] _input;                 // interleaved stereo history + newly read frames
    private int _inputFrames;               // valid frames in _input
    private int _newest;                    // index (frames) of x[k] in _input
    private int _phase;

    /// <param name="inputRate">Source rate (48 kHz in this app).</param>
    /// <param name="outputRate">Device rate.</param>
    /// <param name="tapsPerPhase">Filter length per phase (quality vs. CPU).</param>
    /// <param name="maxOutputFrames">Largest expected request; buffers are sized for it up front.</param>
    public PolyphaseResampler(int inputRate, int outputRate, int tapsPerPhase = 64, int maxOutputFrames = 48_000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(inputRate, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(outputRate, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(tapsPerPhase, 16);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxOutputFrames, 1);
        if (!IsSupported(inputRate, outputRate))
        {
            throw new NotSupportedException($"Resampling {inputRate} Hz to {outputRate} Hz needs more than {MaxPhases} filter phases.");
        }

        int g = Gcd(inputRate, outputRate);
        _up = outputRate / g;
        _down = inputRate / g;
        _taps = tapsPerPhase;
        InputRate = inputRate;
        OutputRate = outputRate;
        _coefficients = Design(_up, _down, _taps);
        _input = new float[InputFramesFor(maxOutputFrames) * Channels];
        Reset();
    }

    public int InputRate { get; }

    public int OutputRate { get; }

    /// <summary>Interpolation factor L (output = input × L / M).</summary>
    public int Up => _up;

    /// <summary>Decimation factor M.</summary>
    public int Down => _down;

    /// <summary>Delay of the filter in output frames (the output lags the input by this much).</summary>
    public double LatencyOutputFrames => (_taps * _up - 1) / 2.0 / _down;

    /// <summary>
    /// True when the ratio needs at most <see cref="MaxPhases"/> phases and decimates by at most 8 (e.g. 48 → 8 kHz is the
    /// lowest from 48 kHz). Every standard device rate qualifies.
    /// </summary>
    public static bool IsSupported(int inputRate, int outputRate) =>
        inputRate > 0 && outputRate > 0 && outputRate / Gcd(inputRate, outputRate) <= MaxPhases && inputRate <= 8L * outputRate;

    /// <summary>Back to silence (as after construction).</summary>
    public void Reset()
    {
        // Output n uses x[k - j] (j < taps) with k = floor(n·M / L): the taps - 1 frames before the first input are silence.
        Array.Clear(_input);
        _inputFrames = _taps - 1;
        _newest = _taps - 1; // x[0], the first frame that will be read
        _phase = 0;
    }

    /// <summary>
    /// Fills <paramref name="output"/> (interleaved stereo) completely. <paramref name="read"/> fills its span with input
    /// frames (interleaved stereo) and returns the samples written; a short read is padded with silence.
    /// </summary>
    public void Process(Span<float> output, SampleReader read)
    {
        int outFrames = output.Length / Channels;
        if (outFrames == 0)
        {
            return;
        }

        // The newest input index the last output needs, relative to the current one.
        long lastNeeded = _newest + ((long)_phase + (long)(outFrames - 1) * _down) / _up;
        int needed = (int)(lastNeeded + 1 - _inputFrames);
        if (needed > 0)
        {
            EnsureCapacity(_inputFrames + needed);
            var target = _input.AsSpan(_inputFrames * Channels, needed * Channels);
            int got = Math.Max(0, read(target));
            if (got < target.Length)
            {
                target[got..].Clear();
            }

            _inputFrames += needed;
        }

        var coefficients = _coefficients;
        var input = _input;
        int taps = _taps;
        for (int n = 0; n < outFrames; n++)
        {
            int c = _phase * taps;
            int x = _newest * Channels;
            float left = 0;
            float right = 0;
            for (int j = 0; j < taps; j++, x -= Channels)
            {
                float h = coefficients[c + j];
                left += h * input[x];
                right += h * input[x + 1];
            }

            output[n * Channels] = left;
            output[n * Channels + 1] = right;
            _phase += _down;
            while (_phase >= _up)
            {
                _phase -= _up;
                _newest++;
            }
        }

        // Keep only the history the next output needs (x[k - taps + 1] .. newest read).
        int keepFrom = _newest - (taps - 1);
        if (keepFrom > 0)
        {
            int keep = _inputFrames - keepFrom;
            if (keep > 0)
            {
                input.AsSpan(keepFrom * Channels, keep * Channels).CopyTo(input);
            }

            // keep >= 0: the next x[k] is at most ceil(M / L) <= 8 frames past the last one read, and taps >= 16.
            _inputFrames = keep;
            _newest -= keepFrom;
        }
    }

    /// <summary>Reads interleaved stereo input into <paramref name="buffer"/>; returns samples written.</summary>
    public delegate int SampleReader(Span<float> buffer);

    private int InputFramesFor(int outputFrames) => (int)((long)outputFrames * _down / _up) + 2 * _taps + 16;

    private void EnsureCapacity(int frames)
    {
        if (frames * Channels > _input.Length)
        {
            Array.Resize(ref _input, Math.Max(frames, _input.Length / Channels * 2) * Channels);
        }
    }

    /// <summary>
    /// Kaiser-windowed sinc prototype at the upsampled rate (L × input), cut off below the lower Nyquist with a 9 % guard
    /// band, split into L phases; each phase is normalized to unity DC gain.
    /// </summary>
    private static float[] Design(int up, int down, int taps)
    {
        int length = up * taps;
        // Cut-off in cycles per upsampled sample: half the lower of the two rates, relative to (input × L).
        double cutoff = 0.5 / Math.Max(up, down) * 0.91;
        const double beta = 8.6; // ≈ 85 dB stop-band
        double center = (length - 1) / 2.0;
        double i0Beta = BesselI0(beta);
        var prototype = new double[length];
        for (int i = 0; i < length; i++)
        {
            double t = i - center;
            double sinc = t == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * t) / (Math.PI * t);
            double r = center == 0 ? 0 : t / center;
            double window = BesselI0(beta * Math.Sqrt(Math.Max(0, 1 - r * r))) / i0Beta;
            prototype[i] = sinc * window;
        }

        var coefficients = new float[length];
        for (int p = 0; p < up; p++)
        {
            double sum = 0;
            for (int j = 0; j < taps; j++)
            {
                sum += prototype[p + j * up];
            }

            for (int j = 0; j < taps; j++)
            {
                coefficients[p * taps + j] = (float)(prototype[p + j * up] / sum);
            }
        }

        return coefficients;
    }

    private static double BesselI0(double x)
    {
        double sum = 1;
        double term = 1;
        double half = x / 2;
        for (int k = 1; k < 64; k++)
        {
            term *= half / k;
            double squared = term * term;
            sum += squared;
            if (squared < sum * 1e-17)
            {
                break;
            }
        }

        return sum;
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }

        return a;
    }
}
