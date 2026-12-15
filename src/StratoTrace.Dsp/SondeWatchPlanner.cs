namespace StratoTrace.Dsp;

public sealed record SondeWatchOptions
{
    /// <summary>
    /// Two signals this close are taken to be the same sonde. A scan places a carrier to within a
    /// few hundred Hz and sondes drift a little, while separate sondes are at least 10 kHz apart.
    /// </summary>
    public double SameSignalHz { get; init; } = 5_000;

    /// <summary>A signal that was not recognised as a sonde is left alone this long before another try.</summary>
    public TimeSpan RetryUnrecognisedAfter { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>A decoder that gave up on a signal is not started on it again for this long.</summary>
    public TimeSpan RetryRetiredAfter { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>A decoder started by the watch that has had no frame at all after this long is stopped.</summary>
    public TimeSpan NoFirstFrameAfter { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>A decoder started by the watch whose sonde has been silent this long is stopped.</summary>
    public TimeSpan SilentAfter { get; init; } = TimeSpan.FromMinutes(15);
}

/// <summary>
/// Decides, after each scan of the tuned window, which signals are new and worth identifying:
/// not one already being decoded, and not one tried recently without success. Kept free of the
/// radio and UI so it can be tested on its own.
/// </summary>
public sealed class SondeWatchPlanner(SondeWatchOptions? options = null)
{
    private readonly List<(double FrequencyHz, DateTimeOffset Until)> _holds = [];

    public SondeWatchOptions Options { get; } = options ?? new SondeWatchOptions();

    /// <summary>
    /// The signals in <paramref name="found"/> that are not already decoded or on hold, sonde-like
    /// ones (an FSK tone pair) first, then strongest first.
    /// </summary>
    public IReadOnlyList<CarrierCandidate> NewSignals(
        IEnumerable<CarrierCandidate> found, IEnumerable<double> decodingHz, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(found);
        ArgumentNullException.ThrowIfNull(decodingHz);

        _holds.RemoveAll(hold => hold.Until <= now);
        var busy = decodingHz.Concat(_holds.Select(hold => hold.FrequencyHz)).ToList();

        var fresh = new List<CarrierCandidate>();
        foreach (var candidate in found
                     .OrderByDescending(candidate => candidate.IsFskPair)
                     .ThenByDescending(candidate => candidate.SnrDb))
        {
            // Also drop a second report of the same signal within this one scan.
            if (busy.Any(hz => IsSameSignal(hz, candidate.FrequencyHz)))
            {
                continue;
            }

            fresh.Add(candidate);
            busy.Add(candidate.FrequencyHz);
        }

        return fresh;
    }

    /// <summary>dft_detect did not recognise the signal: leave it alone for a while.</summary>
    public void Unrecognised(double frequencyHz, DateTimeOffset now) =>
        Hold(frequencyHz, now + Options.RetryUnrecognisedAfter);

    /// <summary>A decoder on the signal was stopped for decoding nothing: leave it alone for longer.</summary>
    public void Retired(double frequencyHz, DateTimeOffset now) =>
        Hold(frequencyHz, now + Options.RetryRetiredAfter);

    /// <summary>Forgets every hold, so the next scan tries every signal again.</summary>
    public void Reset() => _holds.Clear();

    /// <summary>
    /// Why a decoder the watch started should be stopped, or null to keep it: it never decoded a
    /// frame, or its sonde has gone quiet (landed, or out of range).
    /// </summary>
    public string? RetireReason(DateTimeOffset startedAt, DateTimeOffset? lastFrameAt, DateTimeOffset now)
    {
        if (lastFrameAt is null)
        {
            return now - startedAt >= Options.NoFirstFrameAfter
                ? $"no frame decoded in {Minutes(Options.NoFirstFrameAfter)}"
                : null;
        }

        return now - lastFrameAt.Value >= Options.SilentAfter
            ? $"no frame for {Minutes(Options.SilentAfter)}"
            : null;
    }

    private bool IsSameSignal(double a, double b) => Math.Abs(a - b) < Options.SameSignalHz;

    private void Hold(double frequencyHz, DateTimeOffset until)
    {
        _holds.RemoveAll(hold => IsSameSignal(hold.FrequencyHz, frequencyHz));
        _holds.Add((frequencyHz, until));
    }

    private static string Minutes(TimeSpan span) => $"{span.TotalMinutes:0} min";
}
