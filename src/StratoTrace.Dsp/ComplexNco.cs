using StratoTrace.Core;

namespace StratoTrace.Dsp;

/// <summary>
/// Complex numerically-controlled oscillator used to shift a channel to baseband.
/// Advances by repeated complex multiplication, which is far cheaper than sin/cos per sample,
/// and periodically recomputes the phasor exactly so neither magnitude nor phase can drift over
/// the billions of samples a long session produces.
/// </summary>
public sealed class ComplexNco
{
    private const int ResyncInterval = 4096;

    private Complex32 _step;
    private Complex32 _phasor = new(1, 0);
    private double _radiansPerSample;
    private long _sampleIndex;
    private int _sinceResync;

    public ComplexNco(double sampleRate, double frequencyHz)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        SampleRate = sampleRate;
        SetFrequency(frequencyHz);
    }

    public double SampleRate { get; }

    public double FrequencyHz { get; private set; }

    public void SetFrequency(double frequencyHz)
    {
        FrequencyHz = frequencyHz;
        _radiansPerSample = 2.0 * Math.PI * frequencyHz / SampleRate;
        _step = new Complex32((float)Math.Cos(_radiansPerSample), (float)Math.Sin(_radiansPerSample));

        _sampleIndex = 0;
        _sinceResync = 0;
        _phasor = new Complex32(1, 0);
    }

    /// <summary>Multiplies each input sample by the oscillator, shifting it by <see cref="FrequencyHz"/>.</summary>
    public void Mix(ReadOnlySpan<Complex32> input, Span<Complex32> output)
    {
        if (output.Length < input.Length)
        {
            throw new ArgumentException("Output buffer is too small.", nameof(output));
        }

        for (var i = 0; i < input.Length; i++)
        {
            output[i] = input[i] * _phasor;
            Advance();
        }
    }

    public void Reset()
    {
        _phasor = new Complex32(1, 0);
        _sampleIndex = 0;
        _sinceResync = 0;
    }

    private void Advance()
    {
        _phasor *= _step;
        _sampleIndex++;

        if (++_sinceResync < ResyncInterval)
        {
            return;
        }

        _sinceResync = 0;

        // Recompute from the exact sample index; incremental multiplication alone drifts in
        // both magnitude and phase, and renormalising magnitude would hide only half of that.
        var phase = _radiansPerSample * _sampleIndex;
        phase -= 2.0 * Math.PI * Math.Floor(phase / (2.0 * Math.PI));
        _phasor = new Complex32((float)Math.Cos(phase), (float)Math.Sin(phase));
    }
}
