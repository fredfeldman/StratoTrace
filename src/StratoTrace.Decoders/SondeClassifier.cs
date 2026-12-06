using System.Buffers.Binary;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Core;
using StratoTrace.Dsp;

namespace StratoTrace.Decoders;

/// <summary>
/// Identifies the sonde type on one frequency by recording a few seconds of it from the live IQ
/// stream and handing that to dft_detect. Sondes send a frame header about once a second, so a
/// few seconds is enough for the detector to lock on.
/// </summary>
public sealed class SondeClassifier
{
    /// <summary>dft_detect's filters are designed around this rate; it is also what the decoders use.</summary>
    private const double ClipSampleRate = 48_000;

    /// <summary>
    /// Where the sonde is placed in the clip, as a fraction of its sample rate. dft_detect is very
    /// sensitive to small frequency errors when told the signal sits at exactly zero (40 Hz is
    /// enough to miss an RS41), but tolerates several hundred Hz at an offset like this one.
    /// </summary>
    internal const double ClipOffsetFraction = 0.2;

    private readonly string _dftDetectPath;
    private readonly ILogger _logger;

    public SondeClassifier(string dftDetectPath, ILogger? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dftDetectPath);
        _dftDetectPath = dftDetectPath;
        _logger = logger ?? NullLogger.Instance;
    }

    public static TimeSpan DefaultDuration { get; } = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Records <paramref name="duration"/> of the signal at <paramref name="sondeFrequencyHz"/>
    /// from <paramref name="source"/> and returns the best dft_detect match, or null when nothing
    /// was recognised. Blocks read from <paramref name="source"/> are disposed.
    /// </summary>
    public async Task<DftDetectAdapter.Detection?> ClassifyAsync(
        ChannelReader<IqBlock> source,
        double sondeFrequencyHz,
        TimeSpan? duration = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        var clip = await RecordClipAsync(
            source, sondeFrequencyHz, duration ?? DefaultDuration, cancellationToken).ConfigureAwait(false);

        var path = Path.Combine(Path.GetTempPath(), $"stratotrace-classify-{Guid.NewGuid():N}.wav");
        try
        {
            await File.WriteAllBytesAsync(path, BuildWav(clip.Samples, clip.SampleRate), cancellationToken)
                .ConfigureAwait(false);

            var detections = await DftDetectAdapter
                .DetectAsync(
                    _dftDetectPath, path, relativeFrequency: ClipOffsetFraction, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            var best = detections.FirstOrDefault();
            _logger.LogInformation(
                "Classified {Frequency:N0} Hz as {Type} (score {Score})",
                sondeFrequencyHz, best?.Type.ToString() ?? "nothing", best?.Score);
            return best;
        }
        finally
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
        }
    }

    internal static async Task<(Complex32[] Samples, double SampleRate)> RecordClipAsync(
        ChannelReader<IqBlock> source,
        double sondeFrequencyHz,
        TimeSpan duration,
        CancellationToken cancellationToken)
    {
        ChannelExtractor? extractor = null;
        Complex32[] clip = [];
        Complex32[] scratch = [];
        var collected = 0;

        await foreach (var block in source.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            using (block)
            {
                if (extractor is null)
                {
                    var offset = sondeFrequencyHz - block.CenterFrequency;
                    if (Math.Abs(offset) > block.SampleRate / 2)
                    {
                        throw new ArgumentOutOfRangeException(
                            nameof(sondeFrequencyHz),
                            sondeFrequencyHz,
                            $"Outside the tuned window {block.CenterFrequency:N0} +/- {block.SampleRate / 2:N0} Hz.");
                    }

                    // Same rounding as ChannelExtractor, so the sonde lands exactly at the offset.
                    var targetRate = Math.Min(ClipSampleRate, block.SampleRate);
                    var outputRate = block.SampleRate / Math.Max(1, (int)Math.Round(block.SampleRate / targetRate));
                    extractor = new ChannelExtractor(
                        block.SampleRate, offset - (ClipOffsetFraction * outputRate), targetRate);
                    clip = new Complex32[(int)Math.Ceiling(duration.TotalSeconds * extractor.OutputSampleRate)];
                }

                var needed = extractor.MaxOutputFor(block.Length);
                if (scratch.Length < needed)
                {
                    scratch = new Complex32[needed];
                }

                var produced = extractor.Process(block.Span, scratch);
                var take = Math.Min(produced, clip.Length - collected);
                scratch.AsSpan(0, take).CopyTo(clip.AsSpan(collected));
                collected += take;

                if (collected >= clip.Length)
                {
                    return (clip, extractor.OutputSampleRate);
                }
            }
        }

        // The stream ended early; classify whatever arrived.
        if (extractor is null || collected == 0)
        {
            throw new InvalidOperationException("No IQ arrived to classify.");
        }

        return (clip[..collected], extractor.OutputSampleRate);
    }

    /// <summary>A stereo 32-bit float WAV (I left, Q right), the layout dft_detect reads.</summary>
    internal static byte[] BuildWav(ReadOnlySpan<Complex32> samples, double sampleRate)
    {
        const int headerSize = 44;
        var dataSize = samples.Length * 8;
        var rate = (int)Math.Round(sampleRate);
        var wav = new byte[headerSize + dataSize];
        var span = wav.AsSpan();

        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], headerSize - 8 + dataSize);
        "WAVE"u8.CopyTo(span[8..]);
        "fmt "u8.CopyTo(span[12..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(span[20..], 3); // IEEE float
        BinaryPrimitives.WriteInt16LittleEndian(span[22..], 2); // I and Q
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], rate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], rate * 8);
        BinaryPrimitives.WriteInt16LittleEndian(span[32..], 8);
        BinaryPrimitives.WriteInt16LittleEndian(span[34..], 32);
        "data"u8.CopyTo(span[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..], dataSize);

        var data = span[headerSize..];
        for (var i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(data[(i * 8)..], samples[i].Real);
            BinaryPrimitives.WriteSingleLittleEndian(data[((i * 8) + 4)..], samples[i].Imaginary);
        }

        return wav;
    }
}
