using StratoTrace.Core;

namespace StratoTrace.Dsp.Tests;

public class CarrierDetectorTests
{
    /// <summary>Builds a synthetic spectrum in dB with peaks at the given bins.</summary>
    private static float[] Spectrum(int size, float floorDb, params (int Bin, float Db)[] peaks)
    {
        var spectrum = new float[size];
        Array.Fill(spectrum, floorDb);

        foreach (var (bin, db) in peaks)
        {
            spectrum[bin] = db;

            // Give each peak shoulders so it is a genuine local maximum.
            if (bin > 0)
            {
                spectrum[bin - 1] = Math.Max(spectrum[bin - 1], (floorDb + db) / 2);
            }

            if (bin < size - 1)
            {
                spectrum[bin + 1] = Math.Max(spectrum[bin + 1], (floorDb + db) / 2);
            }
        }

        return spectrum;
    }

    [Fact]
    public void NoiseFloorIsTheMedianSoStrongSignalsDoNotSkewIt()
    {
        var spectrum = Spectrum(1024, -90, (500, -20), (600, -30));

        Assert.Equal(-90, CarrierDetector.EstimateNoiseFloor(spectrum), 1);
    }

    [Fact]
    public void DcSpike_IsIgnoredOnlyWhenTheRadioDoesNotCorrectIt()
    {
        // 2048 bins over 1 MS/s: the centre bin is the DC spike, bin 1434 a real signal 200 kHz up.
        var spectrum = Spectrum(2048, -80, (1024, -30), (1434, -50));
        var detector = new CarrierDetector();
        var exclusion = CarrierDetector.DcExclusionFor(radioCorrectsDcOffset: false);

        var uncorrected = detector.Detect(spectrum, 404.6e6, 1e6, exclusion);
        var corrected = detector.Detect(spectrum, 404.6e6, 1e6, CarrierDetector.DcExclusionFor(radioCorrectsDcOffset: true));

        Assert.DoesNotContain(uncorrected, c => Math.Abs(c.FrequencyHz - 404.6e6) <= exclusion);
        Assert.Contains(uncorrected, c => Math.Abs(c.FrequencyHz - 404.8e6) < 1_000);
        Assert.Contains(corrected, c => Math.Abs(c.FrequencyHz - 404.6e6) < 1_000);
    }

    [Fact]
    public void QuietSpectrumYieldsNoCandidates()
    {
        var detector = new CarrierDetector();
        var spectrum = new float[1024];
        Array.Fill(spectrum, -95f);

        Assert.Empty(detector.Detect(spectrum, 403e6, 2.048e6));
    }

    [Fact]
    public void PeaksBelowTheSnrThresholdAreIgnored()
    {
        var detector = new CarrierDetector(new CarrierDetectorOptions { MinimumSnrDb = 10 });

        // Only 4 dB above the floor.
        var spectrum = Spectrum(1024, -90, (400, -86));

        Assert.Empty(detector.Detect(spectrum, 403e6, 2.048e6));
    }

    [Fact]
    public void TwoTonesAtTheFskSpacingAreReportedAsOneCarrierAtTheirMidpoint()
    {
        const int size = 4096;
        const double sampleRate = 31_250;
        const double centre = 405_800_240;

        var binWidth = sampleRate / size;
        var spacingBins = (int)Math.Round(4_800 / binWidth);

        // Straddle a carrier 10 kHz above centre, as in the reference capture.
        var carrierBin = (size / 2) + (int)Math.Round(10_000 / binWidth);
        var lower = carrierBin - (spacingBins / 2);
        var upper = lower + spacingBins;

        var detector = new CarrierDetector();
        var spectrum = Spectrum(size, -90, (lower, -66), (upper, -66));

        var candidates = detector.Detect(spectrum, centre, sampleRate);

        var best = Assert.Single(candidates);
        Assert.True(best.IsFskPair);
        Assert.InRange(best.ToneSpacingHz!.Value, 4_600, 5_000);

        // The reported carrier must be the midpoint, within a bin or two.
        Assert.InRange(best.FrequencyHz, centre + 9_950, centre + 10_050);
    }

    [Fact]
    public void AnUnpairedPeakIsStillReportedButRankedBelowPairs()
    {
        const int size = 4096;
        const double sampleRate = 31_250;

        var binWidth = sampleRate / size;
        var spacingBins = (int)Math.Round(4_800 / binWidth);

        var pairLower = 1_200;
        var pairUpper = pairLower + spacingBins;
        var lonePeak = 3_000;

        var detector = new CarrierDetector();

        // Make the lone peak stronger, to prove pairing wins on evidence, not amplitude.
        var spectrum = Spectrum(size, -90, (pairLower, -70), (pairUpper, -70), (lonePeak, -60));

        var candidates = detector.Detect(spectrum, 405.8e6, sampleRate);

        Assert.Equal(2, candidates.Count);
        Assert.True(candidates[0].IsFskPair, "an FSK pair should outrank a stronger single peak");
        Assert.False(candidates[1].IsFskPair);
    }

    [Fact]
    public void AdjacentSondesKeepTheirOwnTonePairs()
    {
        const int size = 4096;
        const double sampleRate = 31_250;
        const double centre = 405_800_000;

        var binWidth = sampleRate / size;
        var spacingBins = (int)Math.Round(4_800 / binWidth);

        // Two sondes 9.6 kHz apart, so the upper tone of the first and the lower tone of the
        // second are themselves exactly one FSK spacing apart. The tones are unbalanced so the
        // two inner tones are the strongest pair of peaks; pairing greedily by strength would
        // match them to each other and report a phantom carrier between the two sondes.
        var s1Low = 1_000;
        var s1High = s1Low + spacingBins;
        var s2Low = s1High + spacingBins;
        var s2High = s2Low + spacingBins;

        var detector = new CarrierDetector();
        var spectrum = Spectrum(size, -90, (s1High, -60), (s2Low, -62), (s1Low, -64), (s2High, -66));

        var candidates = detector.Detect(spectrum, centre, sampleRate);

        Assert.Equal(2, candidates.Count);
        Assert.All(candidates, c => Assert.True(c.IsFskPair));

        double Expected(int low, int high) => centre + ((((low + high) / 2.0) - (size / 2.0)) * binWidth);

        Assert.Contains(candidates, c => Math.Abs(c.FrequencyHz - Expected(s1Low, s1High)) < 1);
        Assert.Contains(candidates, c => Math.Abs(c.FrequencyHz - Expected(s2Low, s2High)) < 1);
    }

    [Fact]
    public void TwoSondesAFewKilohertzApartAreNotMergedIntoOne()
    {
        const int size = 8192;
        const double sampleRate = 62_500;
        const double centre = 405_800_000;

        var binWidth = sampleRate / size;
        var spacingBins = (int)Math.Round(4_800 / binWidth);
        var offsetBins = (int)Math.Round(2_500 / binWidth);

        // Carriers 2.5 kHz apart: their tones interleave, every tone is resolvable (more than the
        // 2 kHz peak separation from its neighbours), and each pair is still at the FSK spacing.
        var aLow = 3_000;
        var bLow = aLow + offsetBins;

        var detector = new CarrierDetector();
        var spectrum = Spectrum(
            size, -90, (aLow, -60), (aLow + spacingBins, -60), (bLow, -63), (bLow + spacingBins, -63));

        var candidates = detector.Detect(spectrum, centre, sampleRate);

        Assert.Equal(2, candidates.Count);
        Assert.All(candidates, c => Assert.True(c.IsFskPair));
        Assert.InRange(
            Math.Abs(candidates[0].FrequencyHz - candidates[1].FrequencyHz), 2_400, 2_600);
    }

    [Fact]
    public void PeaksCloserThanTheSeparationLimitCollapseIntoOne()
    {
        const int size = 4096;
        const double sampleRate = 2.048e6;

        var detector = new CarrierDetector(new CarrierDetectorOptions
        {
            MinimumSeparationHz = 50_000,
            FskSpacingHz = 4_800,
            FskToleranceHz = 1_000,
        });

        // Two peaks 1 kHz apart at this rate are far inside the separation limit.
        var spectrum = Spectrum(size, -90, (2_000, -60), (2_002, -62));

        var candidates = detector.Detect(spectrum, 403e6, sampleRate);

        Assert.Single(candidates);
    }

    [Fact]
    public void SignalsAtTheSpectrumEdgesAreExcluded()
    {
        const int size = 1024;
        var detector = new CarrierDetector(new CarrierDetectorOptions { EdgeExclusionFraction = 0.1 });

        var spectrum = Spectrum(size, -90, (20, -40), (size - 20, -40));

        Assert.Empty(detector.Detect(spectrum, 403e6, 2.048e6));
    }

    [Fact]
    public void CandidatesAreCappedAndOrderedByStrength()
    {
        const int size = 8192;
        var peaks = new List<(int, float)>();
        for (var i = 0; i < 30; i++)
        {
            peaks.Add((500 + (i * 200), -80 + i));
        }

        var detector = new CarrierDetector(new CarrierDetectorOptions
        {
            MaxCandidates = 5,
            FskToleranceHz = 1,
        });

        var candidates = detector.Detect(Spectrum(size, -95, [.. peaks]), 403e6, 2.048e6);

        Assert.Equal(5, candidates.Count);
        Assert.Equal(
            candidates.Select(c => c.SnrDb).OrderByDescending(snr => snr),
            candidates.Select(c => c.SnrDb));
    }
}
