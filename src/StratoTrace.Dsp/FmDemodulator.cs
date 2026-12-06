using StratoTrace.Core;

namespace StratoTrace.Dsp;

/// <summary>
/// Quadrature FM discriminator. Output is the per-sample phase advance scaled so that a tone at
/// the configured deviation reaches +/-1.0, which is the level the sonde decoders expect.
/// </summary>
public sealed class FmDemodulator
{
    private readonly float _scale;
    private Complex32 _previous;
    private bool _hasPrevious;

    public FmDemodulator(double sampleRate, double deviationHz)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(deviationHz);

        SampleRate = sampleRate;
        DeviationHz = deviationHz;
        _scale = (float)(sampleRate / (2.0 * Math.PI * deviationHz));
    }

    public double SampleRate { get; }

    public double DeviationHz { get; }

    public int Process(ReadOnlySpan<Complex32> input, Span<float> output)
    {
        if (output.Length < input.Length)
        {
            throw new ArgumentException("Output buffer is too small.", nameof(output));
        }

        for (var i = 0; i < input.Length; i++)
        {
            var current = input[i];

            // The first sample has no predecessor; comparing it with an arbitrary reference
            // phase would emit a spike of up to +/-pi worth of deviation.
            if (!_hasPrevious)
            {
                output[i] = 0;
                _previous = current;
                _hasPrevious = true;
                continue;
            }

            // arg(current * conj(previous)) is the phase advance since the last sample.
            var product = current * _previous.Conjugate();
            output[i] = MathF.Atan2(product.Imaginary, product.Real) * _scale;

            _previous = current;
        }

        return input.Length;
    }

    public void Reset() => _hasPrevious = false;
}
