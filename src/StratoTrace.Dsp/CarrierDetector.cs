using StratoTrace.Core;

namespace StratoTrace.Dsp;

/// <summary>A signal found in a spectrum, with the evidence that identified it.</summary>
public sealed record CarrierCandidate
{
    /// <summary>Absolute centre frequency of the signal in Hz.</summary>
    public required double FrequencyHz { get; init; }

    /// <summary>How far the strongest component stands above the noise floor.</summary>
    public required double SnrDb { get; init; }

    /// <summary>
    /// Separation of the two FSK tones, when a pair was matched. Radiosondes are 2-FSK, so a
    /// matched pair is much stronger evidence than a single peak.
    /// </summary>
    public double? ToneSpacingHz { get; init; }

    /// <summary>Detected sonde type, when native detection was able to classify the candidate.</summary>
    public SondeType? SondeType { get; init; }

    public bool IsFskPair => ToneSpacingHz is not null;

    public override string ToString()
    {
        var toneLabel = ToneSpacingHz is { } spacing
            ? $"  (FSK {spacing:F0} Hz)"
            : string.Empty;

        if (SondeType is { } detectedType && detectedType != global::StratoTrace.Core.SondeType.Unknown)
        {
            return $"{FrequencyHz / 1e6:F4} MHz  {SnrDb:F1} dB  ({detectedType}){toneLabel}";
        }

        return $"{FrequencyHz / 1e6:F4} MHz  {SnrDb:F1} dB{toneLabel}";
    }
}

public sealed record CarrierDetectorOptions
{
    /// <summary>Minimum height above the noise floor for a peak to count.</summary>
    public double MinimumSnrDb { get; init; } = 6;

    /// <summary>Peaks closer together than this are treated as one signal.</summary>
    public double MinimumSeparationHz { get; init; } = 2_000;

    /// <summary>Expected FSK tone separation. RS41, DFM and M10 all sit near 4.8 kHz.</summary>
    public double FskSpacingHz { get; init; } = 4_800;

    /// <summary>Allowed deviation from <see cref="FskSpacingHz"/> when pairing tones.</summary>
    public double FskToleranceHz { get; init; } = 1_500;

    /// <summary>Ignore this fraction of the spectrum at each edge, where filters roll off.</summary>
    public double EdgeExclusionFraction { get; init; } = 0.05;

    public int MaxCandidates { get; init; } = 16;
}

/// <summary>
/// Finds candidate sonde carriers in an averaged power spectrum.
/// A radiosonde transmits 2-FSK, so it appears as two peaks straddling the true carrier; pairing
/// them and reporting the midpoint gives the frequency a decoder actually needs.
/// </summary>
public sealed class CarrierDetector(CarrierDetectorOptions? options = null)
{
    private readonly CarrierDetectorOptions _options = options ?? new CarrierDetectorOptions();

    public CarrierDetectorOptions Options => _options;

    /// <summary>Estimates the noise floor as the median bin, which ignores the few strong signals.</summary>
    public static double EstimateNoiseFloor(ReadOnlySpan<float> spectrumDb)
    {
        if (spectrumDb.Length == 0)
        {
            return 0;
        }

        var sorted = spectrumDb.ToArray();
        Array.Sort(sorted);
        return sorted[sorted.Length / 2];
    }

    /// <summary>
    /// Half-width of the centre zone to ignore on a radio without DC offset correction: wide
    /// enough to cover the spike and its skirt, narrow enough to lose almost nothing.
    /// </summary>
    public const double UncorrectedDcExclusionHz = 3_000;

    /// <summary>The <c>dcExclusionHz</c> to pass to <see cref="Detect"/> for a radio.</summary>
    public static double DcExclusionFor(bool radioCorrectsDcOffset) =>
        radioCorrectsDcOffset ? 0 : UncorrectedDcExclusionHz;

    /// <param name="dcExclusionHz">
    /// Ignore peaks within this distance of the centre frequency. Radios without DC offset
    /// correction (HackRF) show a strong spike there that is not a signal.
    /// </param>
    public IReadOnlyList<CarrierCandidate> Detect(
        ReadOnlySpan<float> spectrumDb, double centerFrequency, double sampleRate, double dcExclusionHz = 0)
    {
        if (spectrumDb.Length < 8)
        {
            return [];
        }

        var size = spectrumDb.Length;
        var noiseFloor = EstimateNoiseFloor(spectrumDb);
        var binWidth = sampleRate / size;
        var minSeparationBins = Math.Max(1, (int)(_options.MinimumSeparationHz / binWidth));

        var edge = (int)(size * _options.EdgeExclusionFraction);
        var dcExclusionBins = dcExclusionHz > 0 ? (int)Math.Ceiling(dcExclusionHz / binWidth) : -1;
        var peaks = FindPeaks(spectrumDb, noiseFloor, edge, minSeparationBins, dcExclusionBins);

        if (peaks.Count == 0)
        {
            return [];
        }

        return PairTones(peaks, size, centerFrequency, sampleRate, binWidth);
    }

    private List<(int Bin, double SnrDb)> FindPeaks(
        ReadOnlySpan<float> spectrumDb, double noiseFloor, int edge, int minSeparationBins, int dcExclusionBins)
    {
        var peaks = new List<(int Bin, double SnrDb)>();
        var centreBin = spectrumDb.Length / 2;

        for (var i = Math.Max(edge, 1); i < spectrumDb.Length - Math.Max(edge, 1); i++)
        {
            if (Math.Abs(i - centreBin) <= dcExclusionBins)
            {
                continue;
            }

            var snr = spectrumDb[i] - noiseFloor;
            if (snr < _options.MinimumSnrDb)
            {
                continue;
            }

            // Local maximum only.
            if (spectrumDb[i] < spectrumDb[i - 1] || spectrumDb[i] < spectrumDb[i + 1])
            {
                continue;
            }

            peaks.Add((i, snr));
        }

        // Strongest first, then suppress anything too close to an already-accepted peak.
        peaks.Sort((a, b) => b.SnrDb.CompareTo(a.SnrDb));

        var accepted = new List<(int Bin, double SnrDb)>();
        foreach (var peak in peaks)
        {
            if (accepted.Any(existing => Math.Abs(existing.Bin - peak.Bin) < minSeparationBins))
            {
                continue;
            }

            accepted.Add(peak);
        }

        return accepted;
    }

    private List<CarrierCandidate> PairTones(
        List<(int Bin, double SnrDb)> peaks,
        int size,
        double centerFrequency,
        double sampleRate,
        double binWidth)
    {
        var results = new List<CarrierCandidate>();
        var used = new HashSet<int>();

        // Prefer FSK pairs: two tones at the expected spacing are far more likely to be a sonde
        // than any single peak, and their midpoint is the carrier a decoder must be given.
        // Pairs are chosen jointly rather than greedily, so a strong tone cannot steal a partner
        // from a neighbouring sonde and leave both of them misreported.
        foreach (var (i, j) in SelectPairs(peaks, binWidth))
        {
            var spacing = Math.Abs(peaks[i].Bin - peaks[j].Bin) * binWidth;
            var midBin = (peaks[i].Bin + peaks[j].Bin) / 2.0;
            results.Add(new CarrierCandidate
            {
                FrequencyHz = BinToFrequency(midBin, size, centerFrequency, sampleRate),
                SnrDb = Math.Max(peaks[i].SnrDb, peaks[j].SnrDb),
                ToneSpacingHz = spacing,
            });

            used.Add(i);
            used.Add(j);
        }

        for (var i = 0; i < peaks.Count; i++)
        {
            if (used.Contains(i))
            {
                continue;
            }

            results.Add(new CarrierCandidate
            {
                FrequencyHz = BinToFrequency(peaks[i].Bin, size, centerFrequency, sampleRate),
                SnrDb = peaks[i].SnrDb,
            });
        }

        return [.. results
            .OrderByDescending(candidate => candidate.IsFskPair)
            .ThenByDescending(candidate => candidate.SnrDb)
            .Take(_options.MaxCandidates)];
    }

    private static double BinToFrequency(double bin, int size, double centerFrequency, double sampleRate) =>
        centerFrequency + ((bin - (size / 2.0)) * sampleRate / size);

    // Exhaustive matching is used for groups of interlinked tones up to this size; beyond it
    // (only in pathological spectra) the cheapest pairs are taken greedily.
    private const int MaxExactMatchingPeaks = 16;

    /// <summary>
    /// Chooses which peaks pair up as FSK tones. Within each group of peaks linked by a plausible
    /// spacing, the matching with the most pairs wins, and among those the one whose spacings are
    /// closest to the expected value and whose tone levels are best balanced.
    /// </summary>
    private List<(int I, int J)> SelectPairs(List<(int Bin, double SnrDb)> peaks, double binWidth)
    {
        var count = peaks.Count;
        var edges = new List<(int I, int J, double Cost)>();
        var adjacency = new List<(int Other, double Cost)>[count];
        for (var i = 0; i < count; i++)
        {
            adjacency[i] = [];
        }

        for (var i = 0; i < count; i++)
        {
            for (var j = i + 1; j < count; j++)
            {
                var spacing = Math.Abs(peaks[i].Bin - peaks[j].Bin) * binWidth;
                var error = Math.Abs(spacing - _options.FskSpacingHz);
                if (error > _options.FskToleranceHz)
                {
                    continue;
                }

                // The two tones of one transmitter have nearly equal power, so imbalance is a
                // secondary penalty after the spacing error.
                var cost = (error / Math.Max(_options.FskToleranceHz, 1e-9)) +
                           (Math.Abs(peaks[i].SnrDb - peaks[j].SnrDb) / 20.0);

                edges.Add((i, j, cost));
                adjacency[i].Add((j, cost));
                adjacency[j].Add((i, cost));
            }
        }

        var pairs = new List<(int I, int J)>();
        if (edges.Count == 0)
        {
            return pairs;
        }

        // Connected components of the "could be a pair" graph are independent problems.
        var component = new int[count];
        Array.Fill(component, -1);
        var components = new List<List<int>>();

        for (var start = 0; start < count; start++)
        {
            if (component[start] >= 0 || adjacency[start].Count == 0)
            {
                continue;
            }

            var members = new List<int>();
            var stack = new Stack<int>();
            stack.Push(start);
            component[start] = components.Count;

            while (stack.Count > 0)
            {
                var vertex = stack.Pop();
                members.Add(vertex);
                foreach (var (other, _) in adjacency[vertex])
                {
                    if (component[other] < 0)
                    {
                        component[other] = components.Count;
                        stack.Push(other);
                    }
                }
            }

            members.Sort();
            components.Add(members);
        }

        foreach (var members in components)
        {
            if (members.Count <= MaxExactMatchingPeaks)
            {
                pairs.AddRange(BestMatching(members, adjacency));
                continue;
            }

            var taken = new HashSet<int>();
            foreach (var (i, j, _) in edges
                         .Where(edge => component[edge.I] == component[members[0]])
                         .OrderBy(edge => edge.Cost))
            {
                if (taken.Contains(i) || taken.Contains(j))
                {
                    continue;
                }

                taken.Add(i);
                taken.Add(j);
                pairs.Add((i, j));
            }
        }

        return pairs;
    }

    private static List<(int I, int J)> BestMatching(
        List<int> members, List<(int Other, double Cost)>[] adjacency)
    {
        var matched = new HashSet<int>();
        var current = new List<(int I, int J)>();
        var best = new List<(int I, int J)>();
        var bestCost = double.PositiveInfinity;

        void Search(int index, double cost)
        {
            while (index < members.Count && matched.Contains(members[index]))
            {
                index++;
            }

            if (index == members.Count)
            {
                if (current.Count > best.Count || (current.Count == best.Count && cost < bestCost))
                {
                    best = [.. current];
                    bestCost = cost;
                }

                return;
            }

            var vertex = members[index];
            matched.Add(vertex);

            foreach (var (other, edgeCost) in adjacency[vertex])
            {
                if (matched.Contains(other))
                {
                    continue;
                }

                matched.Add(other);
                current.Add((Math.Min(vertex, other), Math.Max(vertex, other)));
                Search(index + 1, cost + edgeCost);
                current.RemoveAt(current.Count - 1);
                matched.Remove(other);
            }

            // Or leave this peak unpaired.
            Search(index + 1, cost);
            matched.Remove(vertex);
        }

        Search(0, 0);
        return best;
    }
}
