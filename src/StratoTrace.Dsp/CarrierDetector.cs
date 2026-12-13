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

    /// <summary>
    /// Expected separation of two FSK tones that show as separate signals. RS41, DFM and most
    /// others sit near 4.8 kHz. Tones joined into one occupied band need no pairing.
    /// </summary>
    public double FskSpacingHz { get; init; } = 4_800;

    /// <summary>Allowed deviation from <see cref="FskSpacingHz"/> when pairing tones.</summary>
    public double FskToleranceHz { get; init; } = 1_500;

    /// <summary>Ignore this fraction of the spectrum at each edge, where filters roll off.</summary>
    public double EdgeExclusionFraction { get; init; } = 0.05;

    public int MaxCandidates { get; init; } = 16;

    /// <summary>
    /// Resolution the spectrum is smoothed to when finding where a signal starts and ends. A fine
    /// spectrum of a GFSK or Manchester sonde is full of narrow lines and notches; at about 1 kHz
    /// it is one smooth hump.
    /// </summary>
    public double SmoothingHz { get; init; } = 1_000;

    /// <summary>
    /// How far below its peak a signal's occupied band reaches. Deep enough to take in the whole
    /// of an M10 or M20, whose strongest lines stand 20 dB or more above the rest of the signal.
    /// </summary>
    public double OccupiedBandDepthDb { get; init; } = 25;

    /// <summary>Dips in the occupied band narrower than this do not end it.</summary>
    public double BandGapHz { get; init; } = 500;

    /// <summary>
    /// A weaker peak whose band runs into a stronger signal's is a signal of its own only if it
    /// rises this far above the lowest point between them; otherwise it is the stronger one's skirt.
    /// </summary>
    public double MinimumProminenceDb { get; init; } = 6;

    /// <summary>Range of tone spacings recognised inside one occupied band (M10 and M20 are near 9.6 kHz).</summary>
    public double MinimumToneSpacingHz { get; init; } = 2_000;

    /// <inheritdoc cref="MinimumToneSpacingHz"/>
    public double MaximumToneSpacingHz { get; init; } = 15_000;

    /// <summary>The two tones of one transmitter are within this many dB of the band's peak.</summary>
    public double ToneBalanceDb { get; init; } = 10;

    /// <summary>
    /// A signal this many dB weaker than another within <see cref="SidebandRangeHz"/> is taken to be
    /// a sideband of it and dropped. A strong M10 or M20 shows lobes about 16 kHz either side that
    /// look just like a weak sonde.
    /// </summary>
    public double SidebandRejectionDb { get; init; } = 20;

    /// <inheritdoc cref="SidebandRejectionDb"/>
    public double SidebandRangeHz { get; init; } = 25_000;
}

/// <summary>
/// Finds candidate sonde carriers in an averaged power spectrum (average the frames as power, not
/// dB: see <see cref="SpectrumAverager"/>).
/// </summary>
/// <remarks>
/// A sonde's spectrum is not two clean tones. GFSK, Manchester coding and the data pattern give it
/// lines and lobes that are often stronger than the tones themselves, so pairing the strongest
/// peaks reports a carrier several kHz off. Instead each strong peak is grown into the band its
/// signal occupies, and the band's power centroid is reported: for 2-FSK sending balanced data,
/// that is the carrier. Where the two tones stand apart as separate signals with only noise
/// between them, they are paired and their midpoint is reported, as before.
/// </remarks>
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

        var edge = Math.Max((int)(size * _options.EdgeExclusionFraction), 1);
        var dcExclusionBins = dcExclusionHz > 0 ? (int)Math.Ceiling(dcExclusionHz / binWidth) : -1;
        var usable = new bool[size];
        for (var i = edge; i < size - edge; i++)
        {
            usable[i] = Math.Abs(i - (size / 2)) > dcExclusionBins;
        }

        var spectrum = spectrumDb.ToArray();
        var peaks = FindPeaks(spectrum, usable, noiseFloor, minSeparationBins);
        if (peaks.Count == 0)
        {
            return [];
        }

        var signals = MeasureSignals(spectrum, usable, noiseFloor, binWidth, peaks);
        return Describe(signals, size, centerFrequency, sampleRate, binWidth);
    }

    private List<(int Bin, double SnrDb)> FindPeaks(
        float[] spectrumDb, bool[] usable, double noiseFloor, int minSeparationBins)
    {
        var peaks = new List<(int Bin, double SnrDb)>();

        for (var i = 1; i < spectrumDb.Length - 1; i++)
        {
            if (!usable[i])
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

    /// <summary>One signal's occupied band, measured from the raw spectrum.</summary>
    /// <param name="Bin">Power centroid of the band, in fractional bins.</param>
    /// <param name="ToneSpacingHz">Spacing of two balanced tones seen inside the band, if any.</param>
    private sealed record Signal(double Bin, double SnrDb, double? ToneSpacingHz);

    /// <summary>
    /// Grows each peak, strongest first, into the band its signal occupies and measures the band.
    /// A peak inside a stronger signal's band, or on its skirt, is part of that signal.
    /// </summary>
    private List<Signal> MeasureSignals(
        float[] spectrumDb,
        bool[] usable,
        double noiseFloor,
        double binWidth,
        List<(int Bin, double SnrDb)> peaks)
    {
        var size = spectrumDb.Length;

        // Linear power, with excluded bins (edges, DC spike) held at the floor so they add nothing.
        var floorPower = Math.Pow(10, noiseFloor / 10);
        var power = new double[size];
        var prefix = new double[size + 1];
        for (var i = 0; i < size; i++)
        {
            power[i] = usable[i] ? Math.Pow(10, spectrumDb[i] / 10) : floorPower;
            prefix[i + 1] = prefix[i] + power[i];
        }

        var half = Math.Max(0, (int)Math.Round(_options.SmoothingHz / binWidth / 2));
        var smoothedDb = new double[size];
        for (var i = 0; i < size; i++)
        {
            var from = Math.Max(0, i - half);
            var to = Math.Min(size, i + half + 1);
            smoothedDb[i] = 10 * Math.Log10(Math.Max((prefix[to] - prefix[from]) / (to - from), 1e-30));
        }

        var gapBins = (int)(_options.BandGapHz / binWidth);
        var owner = new int[size];
        Array.Fill(owner, -1);
        var signals = new List<Signal>();

        foreach (var peak in peaks)
        {
            if (owner[peak.Bin] >= 0)
            {
                continue;
            }

            var smoothedPeak = double.NegativeInfinity;
            for (var i = Math.Max(0, peak.Bin - half); i <= Math.Min(size - 1, peak.Bin + half); i++)
            {
                smoothedPeak = Math.Max(smoothedPeak, smoothedDb[i]);
            }

            var threshold = Math.Max(
                noiseFloor + (_options.MinimumSnrDb / 2),
                smoothedPeak - _options.OccupiedBandDepthDb);

            bool InBand(int bin) =>
                usable[bin] && owner[bin] < 0 &&
                (smoothedDb[bin] >= threshold || spectrumDb[bin] >= threshold);

            var (low, lowNeighbour, lowSaddle) = Grow(peak.Bin, -1);
            var (high, highNeighbour, highSaddle) = Grow(peak.Bin, +1);

            // Running into a stronger signal without first rising clear of the dip between them:
            // this peak is that signal's skirt or a lobe of it.
            var neighbour = -1;
            if (lowNeighbour >= 0 && smoothedPeak - lowSaddle < _options.MinimumProminenceDb)
            {
                neighbour = lowNeighbour;
            }
            else if (highNeighbour >= 0 && smoothedPeak - highSaddle < _options.MinimumProminenceDb)
            {
                neighbour = highNeighbour;
            }

            if (neighbour >= 0)
            {
                for (var i = low; i <= high; i++)
                {
                    owner[i] = neighbour;
                }

                continue;
            }

            for (var i = low; i <= high; i++)
            {
                owner[i] = signals.Count;
            }

            signals.Add(Measure(low, high, peak.SnrDb));

            (int Edge, int Neighbour, double Saddle) Grow(int from, int step)
            {
                var last = from;
                var saddle = smoothedDb[from];
                for (var bin = from + step; bin >= 0 && bin < size && Math.Abs(bin - last) <= gapBins + 1; bin += step)
                {
                    if (owner[bin] >= 0)
                    {
                        return (last, owner[bin], saddle);
                    }

                    saddle = Math.Min(saddle, smoothedDb[bin]);
                    if (InBand(bin))
                    {
                        last = bin;
                    }
                }

                return (last, -1, saddle);
            }
        }

        return signals;

        Signal Measure(int low, int high, double snrDb)
        {
            double weight = 0, moment = 0;
            for (var i = low; i <= high; i++)
            {
                if (usable[i])
                {
                    weight += power[i];
                    moment += power[i] * i;
                }
            }

            var centroid = weight > 0 ? moment / weight : (low + high) / 2.0;

            // Look for the two tones either side of the centroid. Both must be near the band's
            // peak, so a lone carrier with a sloping skirt is not mistaken for FSK.
            var guard = Math.Max(1.0, _options.MinimumToneSpacingHz / 2 / binWidth);
            int? lowTone = null, highTone = null;
            for (var i = low; i <= high; i++)
            {
                if (!usable[i])
                {
                    continue;
                }

                if (i <= centroid - guard && (lowTone is null || spectrumDb[i] > spectrumDb[lowTone.Value]))
                {
                    lowTone = i;
                }
                else if (i >= centroid + guard && (highTone is null || spectrumDb[i] > spectrumDb[highTone.Value]))
                {
                    highTone = i;
                }
            }

            double? spacing = null;
            if (lowTone is { } lowBin && highTone is { } highBin)
            {
                var peakDb = snrDb + noiseFloor;
                var hz = (highBin - lowBin) * binWidth;
                if (Math.Min(spectrumDb[lowBin], spectrumDb[highBin]) >= peakDb - _options.ToneBalanceDb &&
                    hz >= _options.MinimumToneSpacingHz && hz <= _options.MaximumToneSpacingHz)
                {
                    spacing = hz;
                }
            }

            return new Signal(centroid, snrDb, spacing);
        }
    }

    private List<CarrierCandidate> Describe(
        List<Signal> signals,
        int size,
        double centerFrequency,
        double sampleRate,
        double binWidth)
    {
        var results = new List<CarrierCandidate>();

        // A band holding both tones is a sonde on its own.
        foreach (var signal in signals.Where(signal => signal.ToneSpacingHz is not null))
        {
            results.Add(new CarrierCandidate
            {
                FrequencyHz = BinToFrequency(signal.Bin, size, centerFrequency, sampleRate),
                SnrDb = signal.SnrDb,
                ToneSpacingHz = signal.ToneSpacingHz,
            });
        }

        // Tones that stand apart, with noise between them, are paired. Two tones at the expected
        // spacing are far more likely to be a sonde than any single peak, and their midpoint is
        // the carrier a decoder must be given. Pairs are chosen jointly rather than greedily, so a
        // strong tone cannot steal a partner from a neighbouring sonde and leave both misreported.
        var tones = signals.Where(signal => signal.ToneSpacingHz is null).ToList();
        var used = new HashSet<int>();
        foreach (var (i, j) in SelectPairs(tones, binWidth))
        {
            results.Add(new CarrierCandidate
            {
                FrequencyHz = BinToFrequency((tones[i].Bin + tones[j].Bin) / 2, size, centerFrequency, sampleRate),
                SnrDb = Math.Max(tones[i].SnrDb, tones[j].SnrDb),
                ToneSpacingHz = Math.Abs(tones[i].Bin - tones[j].Bin) * binWidth,
            });

            used.Add(i);
            used.Add(j);
        }

        for (var i = 0; i < tones.Count; i++)
        {
            if (used.Contains(i))
            {
                continue;
            }

            results.Add(new CarrierCandidate
            {
                FrequencyHz = BinToFrequency(tones[i].Bin, size, centerFrequency, sampleRate),
                SnrDb = tones[i].SnrDb,
            });
        }

        var strongestFirst = results.OrderByDescending(candidate => candidate.SnrDb).ToList();
        var kept = strongestFirst
            .Where(candidate => !strongestFirst.Any(stronger =>
                stronger.SnrDb - candidate.SnrDb > _options.SidebandRejectionDb &&
                Math.Abs(stronger.FrequencyHz - candidate.FrequencyHz) <= _options.SidebandRangeHz));

        return [.. kept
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
    private List<(int I, int J)> SelectPairs(List<Signal> peaks, double binWidth)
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
