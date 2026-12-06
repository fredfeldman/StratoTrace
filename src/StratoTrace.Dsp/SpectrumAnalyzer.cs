using StratoTrace.Core;

namespace StratoTrace.Dsp;

public enum WindowFunction
{
    Rectangular,
    Hann,
    Hamming,
    BlackmanHarris,
}

/// <summary>
/// Turns IQ blocks into a frequency-shifted power spectrum in dBFS, ready for a
/// spectrum plot or waterfall row.
/// </summary>
public sealed class SpectrumAnalyzer
{
    private readonly Fft _fft;
    private readonly float[] _window;
    private readonly float _windowPower;
    private readonly Complex32[] _scratch;

    public SpectrumAnalyzer(int size, WindowFunction window = WindowFunction.Hann)
    {
        _fft = new Fft(size);
        _window = BuildWindow(size, window);
        _scratch = new Complex32[size];

        var sum = 0.0;
        foreach (var value in _window)
        {
            sum += value;
        }

        // Coherent gain, so windowed and unwindowed spectra share the same dB reference.
        _windowPower = (float)(sum / size);
    }

    public int Size => _fft.Size;

    /// <summary>
    /// Computes a power spectrum in dBFS. The result is FFT-shifted so index 0 is the lowest
    /// frequency and the centre index corresponds to the tuned frequency.
    /// </summary>
    public void Process(ReadOnlySpan<Complex32> samples, Span<float> destination)
    {
        if (destination.Length != Size)
        {
            throw new ArgumentException($"Expected {Size} bins, got {destination.Length}.", nameof(destination));
        }

        var count = Math.Min(samples.Length, Size);
        for (var i = 0; i < count; i++)
        {
            _scratch[i] = samples[i] * _window[i];
        }

        // Zero-pad a short tail rather than refusing to render a partial block.
        _scratch.AsSpan(count).Clear();

        _fft.Transform(_scratch);

        var scale = 1f / (Size * _windowPower);
        var half = Size / 2;

        for (var i = 0; i < Size; i++)
        {
            var shifted = (i + half) % Size;
            var magnitude = _scratch[shifted].Magnitude * scale;
            destination[i] = 20f * MathF.Log10(magnitude + 1e-12f);
        }
    }

    /// <summary>Frequency in Hz for a given bin index, given the tuning of the source block.</summary>
    public static double BinToFrequency(int bin, int size, double centerFrequency, double sampleRate) =>
        centerFrequency + ((bin - (size / 2.0)) * sampleRate / size);

    private static float[] BuildWindow(int size, WindowFunction function)
    {
        var window = new float[size];

        for (var i = 0; i < size; i++)
        {
            var ratio = 2.0 * Math.PI * i / (size - 1);
            window[i] = function switch
            {
                WindowFunction.Rectangular => 1f,
                WindowFunction.Hann => (float)(0.5 - (0.5 * Math.Cos(ratio))),
                WindowFunction.Hamming => (float)(0.54 - (0.46 * Math.Cos(ratio))),
                WindowFunction.BlackmanHarris => (float)(0.35875
                    - (0.48829 * Math.Cos(ratio))
                    + (0.14128 * Math.Cos(2 * ratio))
                    - (0.01168 * Math.Cos(3 * ratio))),
                _ => throw new ArgumentOutOfRangeException(nameof(function)),
            };
        }

        return window;
    }
}
