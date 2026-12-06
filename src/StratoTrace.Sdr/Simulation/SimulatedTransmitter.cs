using StratoTrace.Core;

namespace StratoTrace.Sdr.Simulation;

/// <summary>
/// One simulated sonde on a fixed frequency. It builds a frame at a time as a modulation waveform
/// (the carrier's frequency offset, -1..+1 of the deviation) at a modest rate, then frequency-
/// modulates the carrier at the radio's sample rate, interpolating the waveform between points.
/// Frames carry the type's real sync header and random payload bits.
/// </summary>
public sealed class SimulatedTransmitter
{
    // Waveform points per symbol; plenty to draw a smooth Gaussian step.
    private const int SamplesPerSymbol = 16;

    // AFSK (iMet-4): audio tones and the rate the audio is generated at.
    private const double MarkHz = 1200;
    private const double SpaceHz = 2200;
    private const double AudioRate = 48_000;

    private readonly Random _random;
    private float[] _waveform = [];
    private double _waveformRate;
    private double _position;
    private double _phase;

    public SimulatedTransmitter(SondeSignalProfile profile, double frequencyHz, float amplitude, int seed)
    {
        ArgumentNullException.ThrowIfNull(profile);
        Profile = profile;
        FrequencyHz = frequencyHz;
        Amplitude = amplitude;
        _random = new Random(seed);
        BuildFrame();
    }

    public SondeSignalProfile Profile { get; }

    public double FrequencyHz { get; }

    public float Amplitude { get; }

    /// <summary>The modulation waveform of the current frame, for tests.</summary>
    internal ReadOnlySpan<float> Waveform => _waveform;

    internal double WaveformRate => _waveformRate;

    /// <summary>
    /// Adds this transmitter's signal to <paramref name="destination"/>, as received by a radio
    /// tuned to <paramref name="centerHz"/>. Out of the window, it only keeps time.
    /// </summary>
    public void Render(Span<Complex32> destination, double centerHz, double sampleRate)
    {
        var offsetHz = FrequencyHz - centerHz;
        var visible = Math.Abs(offsetHz) < (sampleRate / 2) + (4 * Profile.DeviationHz);
        var step = _waveformRate / sampleRate;

        if (!visible)
        {
            Advance(destination.Length * step);
            return;
        }

        var radiansPerHz = 2 * Math.PI / sampleRate;
        for (var i = 0; i < destination.Length; i++)
        {
            var index = (int)_position;
            var fraction = (float)(_position - index);
            var next = index + 1 < _waveform.Length ? _waveform[index + 1] : _waveform[index];
            var deviation = _waveform[index] + ((next - _waveform[index]) * fraction);

            _phase += (offsetHz + (Profile.DeviationHz * deviation)) * radiansPerHz;
            if (_phase > Math.PI)
            {
                _phase -= 2 * Math.PI * Math.Ceiling((_phase - Math.PI) / (2 * Math.PI));
            }
            else if (_phase < -Math.PI)
            {
                _phase += 2 * Math.PI * Math.Ceiling((-Math.PI - _phase) / (2 * Math.PI));
            }

            var (sin, cos) = MathF.SinCos((float)_phase);
            var sample = destination[i];
            destination[i] = new Complex32(sample.Real + (Amplitude * cos), sample.Imaginary + (Amplitude * sin));

            Advance(step);
        }
    }

    private void Advance(double points)
    {
        _position += points;
        while (_position >= _waveform.Length)
        {
            _position -= _waveform.Length;
            BuildFrame();
        }
    }

    private void BuildFrame()
    {
        if (Profile.Coding == LineCoding.Afsk)
        {
            BuildAfskFrame();
            return;
        }

        var symbols = (int)Math.Round(Profile.SymbolRate * Profile.FrameSeconds);
        var bits = LineBits(symbols);

        // NRZ: each line bit holds the frequency for a whole symbol...
        var raw = new float[symbols * SamplesPerSymbol];
        for (var i = 0; i < raw.Length; i++)
        {
            raw[i] = bits[i / SamplesPerSymbol] ? 1f : -1f;
        }

        // ...and the Gaussian filter rounds off each step, which is what narrows GFSK.
        _waveform = Smooth(raw, GaussianKernel(Profile.GaussianBt));
        _waveformRate = Profile.SymbolRate * SamplesPerSymbol;
    }

    /// <summary>A frame's line bits: the sync header, then random data in the type's coding.</summary>
    private bool[] LineBits(int count)
    {
        var bits = new List<bool>(count + 16);
        bits.AddRange(Profile.HeaderBits.Select(bit => bit == '1'));

        while (bits.Count < count)
        {
            switch (Profile.Coding)
            {
                case LineCoding.Manchester:
                    var one = _random.Next(2) == 1;
                    bits.Add(one);
                    bits.Add(!one);
                    break;

                case LineCoding.Uart8N1:
                    bits.Add(false);
                    var value = _random.Next(256);
                    for (var bit = 0; bit < 8; bit++)
                    {
                        bits.Add(((value >> bit) & 1) == 1);
                    }

                    bits.Add(true);
                    break;

                default:
                    bits.Add(_random.Next(2) == 1);
                    break;
            }
        }

        return [.. bits.Take(count)];
    }

    /// <summary>
    /// iMet-4: a burst of 8N1 bytes at 1200 bit/s, preceded and followed by the idle mark tone,
    /// keying a 1200/2200 Hz audio tone that frequency-modulates the carrier.
    /// </summary>
    private void BuildAfskFrame()
    {
        var bitsPerFrame = (int)Math.Round(Profile.SymbolRate * Profile.FrameSeconds);
        var bits = new List<bool>(bitsPerFrame);
        bits.AddRange(Enumerable.Repeat(true, 60));
        for (var b = 0; b < 40; b++)
        {
            bits.Add(false);
            var value = _random.Next(256);
            for (var bit = 0; bit < 8; bit++)
            {
                bits.Add(((value >> bit) & 1) == 1);
            }

            bits.Add(true);
        }

        while (bits.Count < bitsPerFrame)
        {
            bits.Add(true);
        }

        var points = (int)Math.Round(AudioRate * Profile.FrameSeconds);
        var waveform = new float[points];
        var tonePhase = 0.0;
        for (var i = 0; i < points; i++)
        {
            var bit = bits[Math.Min(bits.Count - 1, (int)(i * Profile.SymbolRate / AudioRate))];
            tonePhase += 2 * Math.PI * (bit ? MarkHz : SpaceHz) / AudioRate;
            waveform[i] = (float)Math.Sin(tonePhase);
        }

        _waveform = waveform;
        _waveformRate = AudioRate;
    }

    /// <summary>
    /// Gaussian pulse-shaping kernel at <see cref="SamplesPerSymbol"/> points per symbol, for a
    /// bandwidth-time product <paramref name="bt"/>, normalised to unit gain.
    /// </summary>
    internal static float[] GaussianKernel(double bt)
    {
        var sigma = SamplesPerSymbol * Math.Sqrt(Math.Log(2)) / (2 * Math.PI * bt);
        var half = (int)Math.Ceiling(3 * sigma);
        var kernel = new float[(2 * half) + 1];
        double sum = 0;
        for (var i = -half; i <= half; i++)
        {
            var value = Math.Exp(-(i * i) / (2 * sigma * sigma));
            kernel[i + half] = (float)value;
            sum += value;
        }

        for (var i = 0; i < kernel.Length; i++)
        {
            kernel[i] = (float)(kernel[i] / sum);
        }

        return kernel;
    }

    private static float[] Smooth(float[] input, float[] kernel)
    {
        var half = kernel.Length / 2;
        var output = new float[input.Length];
        for (var i = 0; i < input.Length; i++)
        {
            float sum = 0;
            for (var k = 0; k < kernel.Length; k++)
            {
                var j = Math.Clamp(i + k - half, 0, input.Length - 1);
                sum += input[j] * kernel[k];
            }

            output[i] = sum;
        }

        return output;
    }
}
