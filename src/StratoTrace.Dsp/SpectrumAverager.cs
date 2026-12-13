namespace StratoTrace.Dsp;

/// <summary>
/// Averages dB spectra as power, for <see cref="CarrierDetector"/>.
/// </summary>
/// <remarks>
/// Averaging the dB values instead takes a geometric mean, which favours the weaker parts of a
/// signal: on real M10 and M20 recordings it moved the detected carrier more than 6 kHz.
/// </remarks>
public sealed class SpectrumAverager(int size)
{
    private readonly double[] _sum = new double[size];

    public int Size => _sum.Length;

    /// <summary>Spectra added since the last <see cref="Reset"/>.</summary>
    public int Count { get; private set; }

    public void Add(ReadOnlySpan<float> spectrumDb)
    {
        if (spectrumDb.Length != _sum.Length)
        {
            throw new ArgumentException($"Expected {_sum.Length} bins, got {spectrumDb.Length}.", nameof(spectrumDb));
        }

        for (var i = 0; i < _sum.Length; i++)
        {
            _sum[i] += Math.Pow(10, spectrumDb[i] / 10.0);
        }

        Count++;
    }

    /// <summary>The mean power of every spectrum added, in dB.</summary>
    public float[] Average()
    {
        var average = new float[_sum.Length];
        if (Count == 0)
        {
            return average;
        }

        for (var i = 0; i < _sum.Length; i++)
        {
            average[i] = (float)(10 * Math.Log10(Math.Max(_sum[i] / Count, 1e-30)));
        }

        return average;
    }

    public void Reset()
    {
        Array.Clear(_sum);
        Count = 0;
    }
}
