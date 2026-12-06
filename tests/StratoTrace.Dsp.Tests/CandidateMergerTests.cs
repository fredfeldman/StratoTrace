using StratoTrace.Dsp;

namespace StratoTrace.Dsp.Tests;

public class CandidateMergerTests
{
    private static CarrierCandidate Candidate(double frequencyHz, double snrDb, double? spacing = null) =>
        new() { FrequencyHz = frequencyHz, SnrDb = snrDb, ToneSpacingHz = spacing };

    [Fact]
    public void DistinctSignalsAreKept()
    {
        var merged = CandidateMerger.Merge(
        [
            Candidate(403_000_000, 10),
            Candidate(404_500_000, 12),
            Candidate(405_800_000, 8),
        ]);

        Assert.Equal(3, merged.Count);
    }

    [Fact]
    public void TheSameSignalSeenInOverlappingSegmentsIsMergedOnce()
    {
        // A sweep with overlapping windows reports the same carrier more than once.
        var merged = CandidateMerger.Merge(
        [
            Candidate(405_810_000, 11),
            Candidate(405_810_500, 14),
            Candidate(405_811_000, 9),
        ]);

        var single = Assert.Single(merged);
        Assert.Equal(14, single.SnrDb);
    }

    [Fact]
    public void AnFskPairBeatsAStrongerLonePeakAtTheSameFrequency()
    {
        var merged = CandidateMerger.Merge(
        [
            Candidate(405_810_000, 20),
            Candidate(405_810_400, 11, spacing: 4_800),
        ]);

        var single = Assert.Single(merged);
        Assert.True(single.IsFskPair, "the identified pair is better evidence than a stronger peak");
        Assert.Equal(4_800, single.ToneSpacingHz);
    }

    [Fact]
    public void SignalsJustOutsideToleranceStaySeparate()
    {
        var merged = CandidateMerger.Merge(
            [Candidate(405_800_000, 10), Candidate(405_804_000, 10)],
            toleranceHz: 3_000);

        Assert.Equal(2, merged.Count);
    }

    [Fact]
    public void ResultsAreOrderedByEvidenceThenStrength()
    {
        var merged = CandidateMerger.Merge(
        [
            Candidate(403_000_000, 25),
            Candidate(404_000_000, 8, spacing: 4_800),
            Candidate(405_000_000, 15),
        ]);

        Assert.True(merged[0].IsFskPair);
        Assert.Equal(25, merged[1].SnrDb);
        Assert.Equal(15, merged[2].SnrDb);
    }

    [Fact]
    public void AChainOfCloseCandidatesDoesNotMergeItsEnds()
    {
        // A~B and B~C are each within tolerance, but A and C are 5 kHz apart: two sondes.
        var merged = CandidateMerger.Merge(
            [
                Candidate(405_800_000, 12),
                Candidate(405_802_500, 14),
                Candidate(405_805_000, 12),
            ],
            toleranceHz: 3_000);

        Assert.Equal(2, merged.Count);
        Assert.Contains(merged, c => c.SnrDb == 14);
        Assert.Contains(merged, c => Math.Abs(c.FrequencyHz - 405_805_000) < 1);
    }

    [Fact]
    public void MergedGroupsNeverSpanMoreThanTheTolerance()
    {
        // A dense run of peaks 1 kHz apart over 10 kHz. Greedy chaining would collapse it to one.
        var candidates = Enumerable.Range(0, 11)
            .Select(i => Candidate(405_800_000 + (i * 1_000), 10 + (i % 3)))
            .ToList();

        var merged = CandidateMerger.Merge(candidates, toleranceHz: 2_000);

        // Each survivor can only have absorbed inputs within 2 kHz of it, so at least
        // 10 kHz / (2 * 2 kHz) groups are needed to cover the span.
        Assert.True(merged.Count >= 3, $"expected several groups, got {merged.Count}");
        foreach (var input in candidates)
        {
            Assert.Contains(merged, survivor => Math.Abs(survivor.FrequencyHz - input.FrequencyHz) <= 2_000);
        }
    }

    [Fact]
    public void TwoFskPairsAFewKilohertzApartStayDistinct()
    {
        var merged = CandidateMerger.Merge(
        [
            Candidate(405_800_000, 15, spacing: 4_800),
            Candidate(405_800_300, 12, spacing: 4_800),
            Candidate(405_804_000, 13, spacing: 4_800),
            Candidate(405_804_200, 9),
        ]);

        Assert.Equal(2, merged.Count);
        Assert.All(merged, c => Assert.True(c.IsFskPair));
        Assert.Contains(merged, c => Math.Abs(c.FrequencyHz - 405_800_000) < 1);
        Assert.Contains(merged, c => Math.Abs(c.FrequencyHz - 405_804_000) < 1);
    }

    [Fact]
    public void EmptyInputGivesEmptyOutput() =>
        Assert.Empty(CandidateMerger.Merge([]));

    [Fact]
    public void MergingIsIndependentOfInputOrder()
    {
        CarrierCandidate[] candidates =
        [
            Candidate(405_811_000, 9),
            Candidate(405_810_000, 14),
            Candidate(403_000_000, 20),
        ];

        var forward = CandidateMerger.Merge(candidates);
        var reversed = CandidateMerger.Merge(candidates.Reverse());

        Assert.Equal(
            forward.Select(c => Math.Round(c.FrequencyHz)),
            reversed.Select(c => Math.Round(c.FrequencyHz)));
    }
}
