using StratoTrace.Core;

namespace StratoTrace.Dsp;

/// <summary>Levels for setting the receive gain: how close the IQ is to clipping, and each sonde's SNR.</summary>
public static class SignalMeter
{
    /// <summary>At or above this the radio's converter is clipping and the gain should come down.</summary>
    public const double ClippingDbfs = -1;

    /// <summary>Below this the signal sits in the converter's lowest bits; more gain usually helps.</summary>
    public const double LowDbfs = -45;

    /// <summary>Half the width to search around a sonde for its peak; covers every supported type's FSK shift.</summary>
    public const double SondeHalfWidthHz = 6_000;

    /// <summary>The largest I or Q magnitude in the block, relative to full scale (1.0).</summary>
    public static float PeakMagnitude(ReadOnlySpan<Complex32> samples)
    {
        var peak = 0f;
        foreach (var sample in samples)
        {
            peak = Math.Max(peak, Math.Max(Math.Abs(sample.Real), Math.Abs(sample.Imaginary)));
        }

        return peak;
    }

    public static double ToDbfs(double magnitude) =>
        magnitude <= 1e-9 ? -180 : 20 * Math.Log10(magnitude);

    public static bool NeedsGainChange(double peakDbfs) => peakDbfs is >= ClippingDbfs or < LowDbfs;

    /// <summary>One line describing the IQ level, with advice when it is too high or too low.</summary>
    public static string DescribePeak(double peakDbfs) => peakDbfs switch
    {
        >= ClippingDbfs => $"IQ peak {peakDbfs:F0} dBFS: clipping, lower the gain",
        < LowDbfs => $"IQ peak {peakDbfs:F0} dBFS: very low, raise the gain",
        _ => $"IQ peak {peakDbfs:F0} dBFS",
    };

    /// <summary>
    /// The strongest bin within <paramref name="halfWidthHz"/> of <paramref name="frequencyHz"/>,
    /// above the spectrum's noise floor; null when the frequency is outside the spectrum.
    /// </summary>
    public static double? SignalToNoiseDb(
        ReadOnlySpan<float> spectrumDb, double centerFrequencyHz, double sampleRate, double frequencyHz,
        double halfWidthHz = SondeHalfWidthHz)
    {
        var size = spectrumDb.Length;
        if (size < 8 || sampleRate <= 0)
        {
            return null;
        }

        var binWidth = sampleRate / size;
        var centreBin = (int)Math.Round((frequencyHz - centerFrequencyHz) / binWidth) + size / 2;
        var halfBins = Math.Max(1, (int)Math.Ceiling(halfWidthHz / binWidth));
        if (centreBin < 0 || centreBin >= size)
        {
            return null;
        }

        // Near the edge of a narrow window, search only the part that is inside it.
        var peak = float.MinValue;
        for (var bin = Math.Max(0, centreBin - halfBins); bin <= Math.Min(size - 1, centreBin + halfBins); bin++)
        {
            peak = Math.Max(peak, spectrumDb[bin]);
        }

        return Math.Max(0, peak - CarrierDetector.EstimateNoiseFloor(spectrumDb));
    }
}
