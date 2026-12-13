using System.Threading.Channels;
using StratoTrace.Core;
using StratoTrace.Dsp;
using StratoTrace.Sdr;
using Xunit.Abstractions;

namespace StratoTrace.Decoders.Tests;

/// <summary>
/// One clean recording per sonde type, from radiosonde_auto_rx's test set
/// (https://rfhead.net/sondes/sonde_samples.tar.gz, unpacked to <c>testdata/samples</c> with a
/// <c>.json</c> sidecar per <c>.cf32</c>). Each is replayed through what the Radio tab does:
/// find the carrier, extract the channel and run that type's decoder. Skips when the samples
/// are absent, since they are far too large to commit.
/// </summary>
public class GoldenSampleTests
{
    private readonly ITestOutputHelper _output;
    private readonly DecoderCatalog _catalog = new();

    public GoldenSampleTests(ITestOutputHelper output) => _output = output;

    public static TheoryData<string, SondeType, int> Samples => new()
    {
        // File stem, type, frames that must decode at least (the archive notes say how many it holds).
        { "rs41", SondeType.Rs41, 100 },
        { "dfm09", SondeType.Dfm09, 80 },
        { "m10", SondeType.M10, 100 },
        { "m20", SondeType.M20, 80 },
        { "imet4", SondeType.Imet4, 80 },
        { "imet54", SondeType.Imet54, 200 },
        { "lms6-400", SondeType.Lms6, 100 },
        // mp3h1mod writes JSON only for complete frames: 20 from this minute-long recording.
        { "mrz", SondeType.Mrz, 15 },
    };

    /// <summary>
    /// <c>testdata/samples</c> in the repository. Found from this source file, since the tests may
    /// be built to a folder outside the repository.
    /// </summary>
    private static string? SamplesDirectory([System.Runtime.CompilerServices.CallerFilePath] string source = "")
    {
        for (var directory = new FileInfo(source).Directory; directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "testdata", "samples");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    [SkippableTheory]
    [MemberData(nameof(Samples))]
    public async Task DecodesTheGoldenSample(string stem, SondeType type, int minimumFrames)
    {
        var directory = SamplesDirectory();
        var path = directory is null ? null : Path.Combine(directory, $"{stem}_96k.cf32");
        Skip.If(path is null || !File.Exists(path), $"Sample {stem}_96k.cf32 not found under testdata/samples");
        var executable = _catalog.FindExecutable(type);
        Skip.If(executable is null, $"No decoder built for {type}. Run native/build-decoders.ps1.");

        var options = IqReplayRadioDevice.OptionsForFile(path!, loop: false);
        var (detected, centroid, candidates) = FindCarrier(path!, options.SampleRate, options.CenterFrequency);
        var frequency = Environment.GetEnvironmentVariable("GOLDEN_USE_DETECTOR") == "1" ? detected : centroid;
        _output.WriteLine(
            $"{stem}: {options.SampleRate:N0} S/s, detector {detected - options.CenterFrequency:+0;-0} Hz, " +
            $"energy centre {centroid - options.CenterFrequency:+0;-0} Hz from centre");
        foreach (var candidate in candidates)
        {
            _output.WriteLine($"  candidate {candidate.FrequencyHz - options.CenterFrequency:+0;-0} Hz, {candidate.SnrDb:F1} dB, spacing {candidate.ToneSpacingHz:F0}");
        }

        await using var pipeline = new SondePipeline(
            new SondePipelineOptions { SondeType = type, DecoderPath = executable!, SondeFrequencyHz = frequency },
            new TestOutputLogger(_output));

        var diagnostics = new List<string>();
        pipeline.DecoderDiagnostic += (_, line) =>
        {
            lock (diagnostics)
            {
                diagnostics.Add(line);
            }
        };

        var source = Channel.CreateBounded<IqBlock>(new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.Wait });
        await pipeline.StartAsync(source.Reader);

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var telemetry = new List<SondeTelemetry>();
        var collector = Task.Run(async () =>
        {
            await foreach (var frame in pipeline.Telemetry.ReadAllAsync(timeout.Token))
            {
                lock (telemetry)
                {
                    telemetry.Add(frame);
                }
            }
        }, timeout.Token);

        // The whole recording, as fast as the decoder takes it. Blocks stay under the 64 KB pipe buffer.
        const int blockSize = 4096;
        var buffer = new byte[blockSize * 8];
        await using (var file = File.OpenRead(path!))
        {
            var index = 0L;
            int read;
            while ((read = await file.ReadAsync(buffer, timeout.Token)) >= 8)
            {
                var count = read / 8;
                var block = IqBlock.Rent(count, index, options.SampleRate, options.CenterFrequency);
                var span = block.WritableSpan;
                for (var i = 0; i < count; i++)
                {
                    span[i] = new Complex32(BitConverter.ToSingle(buffer, i * 8), BitConverter.ToSingle(buffer, (i * 8) + 4));
                }

                index += count;
                await source.Writer.WriteAsync(block, timeout.Token);
            }
        }

        await Task.Delay(TimeSpan.FromSeconds(5), timeout.Token);
        source.Writer.Complete();
        await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token);
        await pipeline.StopAsync();
        try
        {
            await collector.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
        }

        lock (diagnostics)
        {
            foreach (var line in diagnostics.Take(6))
            {
                _output.WriteLine($"diag: {line}");
            }
        }

        SondeTelemetry[] frames;
        lock (telemetry)
        {
            frames = [.. telemetry];
        }

        _output.WriteLine($"frames {frames.Count()}, restarts {pipeline.RestartCount}");
        if (frames.Length > 0)
        {
            var last = frames[^1];
            _output.WriteLine(
                $"serial {last.SerialNumber}, subtype {last.Subtype}, {last.Latitude:F4},{last.Longitude:F4}, " +
                $"{last.AltitudeMeters:N0} m, {last.TemperatureCelsius} C");
        }

        Assert.True(frames.Length >= minimumFrames, $"{stem}: {frames.Length} frames decoded, expected at least {minimumFrames}");
        // imet4iq can pass on a frame before its GPS has a fix; the app does not plot those.
        var positioned = frames.Count(frame => frame.HasValidPosition);
        Assert.True(positioned >= frames.Length * 0.95, $"{stem}: only {positioned} of {frames.Length} frames had a position");
        // A DFM or M20 starts sending before its serial is known, and rs1729 fills the gap with a
        // placeholder such as "DFM-xxxxxxxx". Those frames are left out; the rest must agree.
        var named = frames.Where(frame => !frame.SerialNumber.Contains('x', StringComparison.OrdinalIgnoreCase)).ToArray();
        _output.WriteLine($"placeholder-serial frames {frames.Length - named.Length}");
        Assert.True(named.Length >= minimumFrames, $"{stem}: {named.Length} frames with a real serial, expected at least {minimumFrames}");
        Assert.Single(named.Select(frame => frame.SerialNumber).Distinct());
    }

    /// <summary>The strongest FSK pair in the first 20 seconds, as Find sondes in window would report it.</summary>
    private static (double Detected, double Centroid, IReadOnlyList<CarrierCandidate> Candidates) FindCarrier(string path, double sampleRate, double centre)
    {
        const int size = 4096;
        var analyzer = new SpectrumAnalyzer(size, WindowFunction.BlackmanHarris);
        var averager = new SpectrumAverager(size);
        var frame = new float[size];
        var samples = new Complex32[size];
        var bytes = new byte[size * 8];
        using var file = File.OpenRead(path);
        var limit = (long)(sampleRate * 20) * 8;
        while (file.Position < limit && file.Read(bytes) == bytes.Length)
        {
            for (var i = 0; i < size; i++)
            {
                samples[i] = new Complex32(BitConverter.ToSingle(bytes, i * 8), BitConverter.ToSingle(bytes, (i * 8) + 4));
            }

            analyzer.Process(samples, frame);
            averager.Add(frame);
        }

        // Averaged as power, as the Radio tab does: a dB average put the wide M10 and M20 signals
        // 6 kHz off centre, where they decoded nothing.
        var average = averager.Average();
        var candidates = new CarrierDetector().Detect(average, centre, sampleRate);
        Skip.If(candidates.Count == 0, "No carrier found in the sample");
        var detected = candidates.OrderByDescending(candidate => candidate.SnrDb).First().FrequencyHz;

        // Power-weighted centre of everything 10 dB above the median floor.
        var sorted = average.Order().ToArray();
        var floor = sorted[sorted.Length / 2];
        double weight = 0, moment = 0;
        for (var i = 0; i < size; i++)
        {
            if (average[i] > floor + 10)
            {
                var power = Math.Pow(10, average[i] / 10);
                weight += power;
                moment += power * SpectrumAnalyzer.BinToFrequency(i, size, centre, sampleRate);
            }
        }

        return (detected, weight > 0 ? moment / weight : detected, candidates);
    }
}
