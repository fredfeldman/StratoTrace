using StratoTrace.Core;

namespace StratoTrace.Dsp;

/// <summary>
/// Extracts one narrowband channel from a wideband IQ stream: shift the wanted offset to
/// baseband, low-pass filter, then decimate. One instance per active sonde.
/// </summary>
/// <remarks>
/// Large decimations are done in two stages. A single filter at a high input rate (say 10 Msps
/// down to 48 kS/s) would need many thousands of taps to keep the channel's transition band
/// narrow; a coarse first stage with a wide transition followed by the sharp channel filter at a
/// low rate gives the same selectivity at a fraction of the cost.
/// </remarks>
public sealed class ChannelExtractor
{
    // Channel filter shape, as fractions of the output rate: -6 dB at 0.40, stopband from 0.45.
    private const double CutoffFraction = 0.40;
    private const double TransitionFraction = 0.10;

    private readonly ComplexNco _oscillator;
    private readonly DecimatingFirFilter? _coarse;
    private readonly DecimatingFirFilter _channel;
    private Complex32[] _mixScratch = new Complex32[8192];
    private Complex32[] _stageScratch = [];

    /// <param name="inputSampleRate">Sample rate of the wideband stream.</param>
    /// <param name="offsetHz">Channel offset from the tuned centre frequency; may be negative.</param>
    /// <param name="targetSampleRate">Wanted output rate. The achieved rate is the nearest integer division.</param>
    public ChannelExtractor(double inputSampleRate, double offsetHz, double targetSampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inputSampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetSampleRate);

        if (targetSampleRate > inputSampleRate)
        {
            throw new ArgumentOutOfRangeException(
                nameof(targetSampleRate), targetSampleRate, "Cannot upsample.");
        }

        Decimation = Math.Max(1, (int)Math.Round(inputSampleRate / targetSampleRate));
        OutputSampleRate = inputSampleRate / Decimation;
        OffsetHz = offsetHz;

        // Mixing to baseband is a negative shift of the channel offset.
        _oscillator = new ComplexNco(inputSampleRate, -offsetHz);

        // The channel filter's tap count grows with its own decimation, so give it the smallest
        // factor and let a cheap coarse stage do the rest. A prime decimation cannot be split
        // without changing the output rate, so it stays a single (longer) filter.
        var channelDecimation = SmallestPrimeFactor(Decimation);
        var coarseDecimation = Decimation / channelDecimation;

        var channelInputRate = inputSampleRate / coarseDecimation;
        if (coarseDecimation > 1)
        {
            // Pass everything the channel filter passes (up to its stopband edge) flat, and stop
            // whatever would alias onto that band after decimating by the coarse factor.
            var protectedEdge = OutputSampleRate * (CutoffFraction + (TransitionFraction / 2));
            var stopbandEdge = channelInputRate - protectedEdge;

            _coarse = new DecimatingFirFilter(
                FirDesign.LowPass(
                    inputSampleRate,
                    (protectedEdge + stopbandEdge) / 2,
                    stopbandEdge - protectedEdge),
                coarseDecimation);
        }

        _channel = new DecimatingFirFilter(
            FirDesign.LowPass(
                channelInputRate,
                OutputSampleRate * CutoffFraction,
                OutputSampleRate * TransitionFraction),
            channelDecimation);

        StageDecimations = _coarse is null ? [channelDecimation] : [coarseDecimation, channelDecimation];
    }

    public double OutputSampleRate { get; }

    public double OffsetHz { get; }

    /// <summary>Overall decimation from input to output; the product of <see cref="StageDecimations"/>.</summary>
    public int Decimation { get; }

    /// <summary>Decimation of each filter stage, input side first.</summary>
    public IReadOnlyList<int> StageDecimations { get; }

    /// <summary>Total taps across all filter stages.</summary>
    public int TapCount => (_coarse?.TapCount ?? 0) + _channel.TapCount;

    public int MaxOutputFor(int inputLength) =>
        _channel.MaxOutputFor(_coarse?.MaxOutputFor(inputLength) ?? inputLength);

    public int Process(ReadOnlySpan<Complex32> input, Span<Complex32> output)
    {
        if (_mixScratch.Length < input.Length)
        {
            _mixScratch = new Complex32[input.Length];
        }

        var mixed = _mixScratch.AsSpan(0, input.Length);
        _oscillator.Mix(input, mixed);

        if (_coarse is null)
        {
            return _channel.Process(mixed, output);
        }

        var intermediateLength = _coarse.MaxOutputFor(input.Length);
        if (_stageScratch.Length < intermediateLength)
        {
            _stageScratch = new Complex32[intermediateLength];
        }

        var written = _coarse.Process(mixed, _stageScratch);
        return _channel.Process(_stageScratch.AsSpan(0, written), output);
    }

    public void Reset()
    {
        _oscillator.Reset();
        _coarse?.Reset();
        _channel.Reset();
    }

    private static int SmallestPrimeFactor(int value)
    {
        if (value < 4)
        {
            return value;
        }

        for (var factor = 2; factor * factor <= value; factor++)
        {
            if (value % factor == 0)
            {
                return factor;
            }
        }

        return value;
    }
}
