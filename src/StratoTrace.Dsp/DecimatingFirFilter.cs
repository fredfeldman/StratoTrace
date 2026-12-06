using StratoTrace.Core;

namespace StratoTrace.Dsp;

/// <summary>
/// FIR low-pass followed by integer decimation. Only the output samples that survive
/// decimation are computed, so cost scales with the output rate, not the input rate.
/// </summary>
public sealed class DecimatingFirFilter
{
    private readonly float[] _taps;
    private readonly Complex32[] _history;
    private int _historyIndex;
    private int _phase;

    public DecimatingFirFilter(float[] taps, int decimation)
    {
        ArgumentNullException.ThrowIfNull(taps);
        ArgumentOutOfRangeException.ThrowIfLessThan(decimation, 1);

        if (taps.Length == 0)
        {
            throw new ArgumentException("At least one tap is required.", nameof(taps));
        }

        _taps = taps;
        Decimation = decimation;
        _history = new Complex32[taps.Length];
    }

    public int Decimation { get; }

    public int TapCount => _taps.Length;

    /// <summary>Upper bound on the outputs a call to <see cref="Process"/> can produce.</summary>
    public int MaxOutputFor(int inputLength) => (inputLength / Decimation) + 1;

    public int Process(ReadOnlySpan<Complex32> input, Span<Complex32> output)
    {
        var written = 0;

        for (var i = 0; i < input.Length; i++)
        {
            _history[_historyIndex] = input[i];
            _historyIndex = _historyIndex + 1 == _history.Length ? 0 : _historyIndex + 1;

            if (++_phase < Decimation)
            {
                continue;
            }

            _phase = 0;

            if (written >= output.Length)
            {
                throw new ArgumentException("Output buffer is too small.", nameof(output));
            }

            float real = 0;
            float imaginary = 0;
            var index = _historyIndex;

            for (var tap = _taps.Length - 1; tap >= 0; tap--)
            {
                var sample = _history[index];
                var coefficient = _taps[tap];
                real += sample.Real * coefficient;
                imaginary += sample.Imaginary * coefficient;
                index = index + 1 == _history.Length ? 0 : index + 1;
            }

            output[written++] = new Complex32(real, imaginary);
        }

        return written;
    }

    public void Reset()
    {
        Array.Clear(_history);
        _historyIndex = 0;
        _phase = 0;
    }
}
