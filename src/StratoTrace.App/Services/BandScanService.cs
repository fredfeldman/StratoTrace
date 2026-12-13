using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using StratoTrace.Core;
using StratoTrace.Dsp;

namespace StratoTrace.App.Services;

public sealed record BandScanProgress(
    double CurrentFrequencyHz,
    int SegmentIndex,
    int SegmentCount,
    int CandidatesSoFar)
{
    public double PercentComplete => SegmentCount == 0 ? 0 : 100.0 * SegmentIndex / SegmentCount;
}

public sealed record BandScanOptions
{
    public double StartHz { get; init; } = 400_000_000;

    public double EndHz { get; init; } = 406_000_000;

    /// <summary>
    /// Fraction of the sample rate to advance between segments. Below 1.0 the windows overlap,
    /// so a signal cannot hide in the filter roll-off at a window edge.
    /// </summary>
    public double SegmentOverlap { get; init; } = 0.75;

    /// <summary>IQ blocks to average per segment (every FFT in each); more is slower but sees weaker signals.</summary>
    public int FramesPerSegment { get; init; } = 25;

    /// <summary>Time allowed for the tuner to settle after retuning.</summary>
    public TimeSpan SettleTime { get; init; } = TimeSpan.FromMilliseconds(250);

    public TimeSpan SegmentTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>
/// Sweeps a frequency range by retuning the radio across it, collecting candidates from each
/// window. Retuning interrupts reception, so decoding should be stopped while a scan runs.
/// </summary>
public sealed class BandScanService(ILogger<BandScanService> logger)
{
    private const int FftSize = 4096;

    public async Task<IReadOnlyList<CarrierCandidate>> ScanAsync(
        RadioSession session,
        BandScanOptions options,
        IProgress<BandScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(options);

        var device = session.Device
            ?? throw new InvalidOperationException("Start the radio before scanning.");

        var sampleRate = device.SampleRate;
        if (sampleRate <= 0)
        {
            throw new InvalidOperationException("The device is not streaming.");
        }

        var step = sampleRate * options.SegmentOverlap;
        var originalFrequency = device.CenterFrequency;

        // Centre each window inside the range so the edges are still covered.
        var first = options.StartHz + (sampleRate / 2);
        var last = options.EndHz - (sampleRate / 2);

        var centres = new List<double>();
        if (last <= first)
        {
            centres.Add((options.StartHz + options.EndHz) / 2);
        }
        else
        {
            for (var centre = first; centre <= last + step; centre += step)
            {
                centres.Add(Math.Min(centre, last));
            }
        }

        var analyzer = new SpectrumAnalyzer(FftSize, WindowFunction.BlackmanHarris);
        var detector = new CarrierDetector();
        var found = new List<CarrierCandidate>();

        var feed = session.Subscribe(capacity: 16);

        try
        {
            for (var i = 0; i < centres.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var centre = device.Capabilities.FrequencyRange.Clamp(centres[i]);
                device.SetCenterFrequency(centre);

                await Task.Delay(options.SettleTime, cancellationToken).ConfigureAwait(false);

                // Drop anything captured while the tuner was moving.
                while (feed.TryRead(out var stale))
                {
                    stale.Dispose();
                }

                var averaged = await CollectAsync(
                    feed, analyzer, options, cancellationToken).ConfigureAwait(false);

                if (averaged is not null)
                {
                    found.AddRange(detector.Detect(
                        averaged, centre, sampleRate, CarrierDetector.DcExclusionFor(device.Capabilities.SupportsDcOffsetCorrection)));
                }

                progress?.Report(new BandScanProgress(centre, i + 1, centres.Count, found.Count));
            }
        }
        finally
        {
            session.Unsubscribe(feed);

            try
            {
                device.SetCenterFrequency(originalFrequency);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not restore the original frequency");
            }
        }

        var merged = CandidateMerger.Merge(found);
        logger.LogInformation(
            "Band scan {Start:N0}-{End:N0} Hz found {Count} distinct signal(s)",
            options.StartHz, options.EndHz, merged.Count);

        return merged;
    }

    private static async Task<float[]?> CollectAsync(
        ChannelReader<IqBlock> feed,
        SpectrumAnalyzer analyzer,
        BandScanOptions options,
        CancellationToken cancellationToken)
    {
        var averager = new SpectrumAverager(FftSize);
        var spectrum = new float[FftSize];
        var blocks = 0;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.SegmentTimeout);

        try
        {
            while (blocks < options.FramesPerSegment &&
                   await feed.WaitToReadAsync(timeout.Token).ConfigureAwait(false))
            {
                while (blocks < options.FramesPerSegment && feed.TryRead(out var block))
                {
                    using (block)
                    {
                        if (block.Length < FftSize)
                        {
                            continue;
                        }

                        // Every FFT in the block, not just the first: a sonde's spectrum over one
                        // FFT depends on the few symbols it holds, and a short average puts the
                        // carrier hundreds of Hz out.
                        for (var offset = 0; offset + FftSize <= block.Length; offset += FftSize)
                        {
                            analyzer.Process(block.Span.Slice(offset, FftSize), spectrum);
                            averager.Add(spectrum);
                        }

                        blocks++;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Segment timed out; use whatever was gathered.
        }

        return averager.Count == 0 ? null : averager.Average();
    }
}
