namespace StratoTrace.Dsp;

/// <summary>
/// Merges carrier candidates found in overlapping scan segments. A sweep deliberately overlaps
/// its windows so nothing falls in a filter roll-off, which means the same signal is usually
/// seen more than once.
/// </summary>
public static class CandidateMerger
{
    /// <summary>
    /// Combines candidates that are within <paramref name="toleranceHz"/> of each other, keeping
    /// the strongest and preferring one identified by an FSK pair.
    /// </summary>
    /// <remarks>
    /// Merging is not transitive: every member of a merged group is within the tolerance of every
    /// other member, so a chain A~B~C never pulls A and C (two separate sondes) together. Groups
    /// are seeded from the best evidence first, so the surviving candidate is the one a decoder
    /// should be given.
    /// </remarks>
    public static IReadOnlyList<CarrierCandidate> Merge(
        IEnumerable<CarrierCandidate> candidates, double toleranceHz = 3_000)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(toleranceHz);

        // Best evidence first; frequency breaks ties so the result does not depend on input order.
        var remaining = candidates
            .OrderByDescending(candidate => candidate.IsFskPair)
            .ThenByDescending(candidate => candidate.SnrDb)
            .ThenBy(candidate => candidate.FrequencyHz)
            .ToList();

        var merged = new List<CarrierCandidate>();

        while (remaining.Count > 0)
        {
            var seed = remaining[0];
            remaining.RemoveAt(0);

            var group = new List<CarrierCandidate> { seed };

            // Absorb the nearest candidates first, and only those within the tolerance of every
            // member already in the group (complete linkage).
            foreach (var candidate in remaining
                         .Where(c => Math.Abs(c.FrequencyHz - seed.FrequencyHz) <= toleranceHz)
                         .OrderBy(c => Math.Abs(c.FrequencyHz - seed.FrequencyHz))
                         .ThenBy(c => c.FrequencyHz)
                         .ToList())
            {
                if (group.All(member => Math.Abs(member.FrequencyHz - candidate.FrequencyHz) <= toleranceHz))
                {
                    group.Add(candidate);
                    remaining.Remove(candidate);
                }
            }

            // The seed is already the best in its group.
            merged.Add(seed);
        }

        return [.. merged
            .OrderByDescending(candidate => candidate.IsFskPair)
            .ThenByDescending(candidate => candidate.SnrDb)
            .ThenBy(candidate => candidate.FrequencyHz)];
    }
}
