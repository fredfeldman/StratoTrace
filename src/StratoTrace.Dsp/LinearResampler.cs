namespace StratoTrace.Dsp;

/// <summary>
/// Changes the sample rate of a real stream by linear interpolation, continuously across calls.
/// Good enough for listening: the channel rate the radio gives (its rate divided by a whole
/// number, such as 48,387 S/s) is brought to the sound card's 48,000 S/s. Its own low-pass
/// effect is mild, so the input should already be band-limited, as an extracted channel is.
/// </summary>
public sealed class LinearResampler
{
    private readonly double _step;
    private double _position;
    private float _last;

    public LinearResampler(double inputRate, double outputRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inputRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputRate);
        InputRate = inputRate;
        OutputRate = outputRate;
        _step = inputRate / outputRate;
    }

    public double InputRate { get; }

    public double OutputRate { get; }

    /// <summary>Most samples <see cref="Process"/> can write for <paramref name="inputLength"/> input samples.</summary>
    public int MaxOutputFor(int inputLength) => (int)Math.Ceiling(inputLength / _step) + 1;

    /// <summary>Resamples <paramref name="input"/>; returns how many samples were written to <paramref name="output"/>.</summary>
    public int Process(ReadOnlySpan<float> input, Span<float> output)
    {
        if (input.IsEmpty)
        {
            return 0;
        }

        // Index 0 is the last sample of the previous call; index k is input[k - 1].
        var count = input.Length;
        var written = 0;
        while (_position < count)
        {
            var index = (int)_position;
            var fraction = (float)(_position - index);
            var a = index == 0 ? _last : input[index - 1];
            var b = input[index];
            output[written++] = a + ((b - a) * fraction);
            _position += _step;
        }

        _position -= count;
        _last = input[^1];
        return written;
    }

    public void Reset()
    {
        _position = 0;
        _last = 0;
    }
}
