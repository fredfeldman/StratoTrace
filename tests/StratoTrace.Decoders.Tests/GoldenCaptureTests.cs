using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using StratoTrace.Core;
using StratoTrace.Sdr;
using Xunit.Abstractions;

namespace StratoTrace.Decoders.Tests;

/// <summary>Routes library logging into the test output.</summary>
internal sealed class TestOutputLogger(ITestOutputHelper output) : ILogger
{
    public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        try
        {
            output.WriteLine($"[{logLevel}] {formatter(state, exception)}");
            if (exception is not null)
            {
                output.WriteLine(exception.ToString());
            }
        }
        catch (InvalidOperationException)
        {
            // Test already finished.
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();

        public void Dispose()
        {
        }
    }
}

/// <summary>
/// End-to-end regression against a real radiosonde recording: WAV -> channel extraction ->
/// decoder process -> parsed telemetry. This exercises the whole receive chain with a known
/// answer, so a break anywhere in the DSP, transport or parsing shows up here.
///
/// Capture: Vaisala RS41-SG S1720982, recorded 2021-12-26 near Herstmonceux, UK.
/// Skips when the capture is absent, since it is too large to commit.
/// </summary>
public class GoldenCaptureTests
{
    private static readonly string CapturePath =
        ReferenceCapture.Path;

    // Measured from the midpoint of the two FSK tones; the capture centre is 405,800,240 Hz.
    private const double SondeFrequencyHz = 405_810_482;

    private readonly ITestOutputHelper _output;
    private readonly DecoderCatalog _catalog = new();

    public GoldenCaptureTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public async Task DecodesTheRealRs41CaptureThroughTheFullPipeline()
    {
        Skip.IfNot(File.Exists(CapturePath), $"Capture not found at {CapturePath}");
        var executable = _catalog.FindExecutable(SondeType.Rs41);
        Skip.If(executable is null, "rs41mod not built. Run native/build-decoders.ps1.");

        using var reader = WavIqReader.Open(CapturePath);
        var centre = reader.CenterFrequency ?? 0;

        _output.WriteLine($"capture   : {reader.SampleRate:N0} S/s, centre {centre:N0} Hz");
        _output.WriteLine($"sonde     : {SondeFrequencyHz:N0} Hz (offset {SondeFrequencyHz - centre:+#;-#;0} Hz)");

        await using var pipeline = new SondePipeline(
            new SondePipelineOptions
            {
                SondeType = SondeType.Rs41,
                DecoderPath = executable!,
                SondeFrequencyHz = SondeFrequencyHz,
                // The capture is already narrowband, so this decimates by 1 and only shifts.
                DecoderSampleRate = 48_000,
            },
            new TestOutputLogger(_output));

        var source = Channel.CreateBounded<IqBlock>(
            new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.Wait });

        var diagnostics = new List<string>();
        pipeline.DecoderDiagnostic += (_, line) =>
        {
            lock (diagnostics)
            {
                diagnostics.Add(line);
            }
        };

        await pipeline.StartAsync(source.Reader);

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var telemetry = new List<SondeTelemetry>();

        var collector = Task.Run(async () =>
        {
            await foreach (var frame in pipeline.Telemetry.ReadAllAsync(timeout.Token))
            {
                telemetry.Add(frame);
            }
        }, timeout.Token);

        // Feed roughly 45 seconds of the capture; that is ample for many frames.
        // Blocks are kept under the 64 KB OS pipe buffer so a single write cannot deadlock.
        const int blockSize = 4096;
        var maxBlocks = (int)(reader.SampleRate * 45.0 / blockSize);
        var samples = new Complex32[blockSize];
        var index = 0L;
        var fed = 0;

        for (var i = 0; i < maxBlocks && !timeout.IsCancellationRequested; i++)
        {
            var read = reader.ReadSamples(samples);
            if (read == 0)
            {
                break;
            }

            var block = IqBlock.Rent(read, index, reader.SampleRate, centre);
            samples.AsSpan(0, read).CopyTo(block.WritableSpan);
            index += read;

            await source.Writer.WriteAsync(block, timeout.Token);
            fed++;

            if (fed % 100 == 0)
            {
                _output.WriteLine(
                    $"fed {fed}/{maxBlocks}, rate {pipeline.ActualSampleRate:N0}, " +
                    $"restarts {pipeline.RestartCount}, frames {telemetry.Count}");
            }
        }

        _output.WriteLine($"finished feeding {fed} blocks");

        lock (diagnostics)
        {
            foreach (var line in diagnostics.Take(8))
            {
                _output.WriteLine($"diag: {line}");
            }
        }

        // Give the decoder time to drain its input before shutting down.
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

        _output.WriteLine($"decoder rate : {pipeline.ActualSampleRate:N0} S/s");
        _output.WriteLine($"restarts     : {pipeline.RestartCount}");
        _output.WriteLine($"frames       : {telemetry.Count}");

        Assert.NotEmpty(telemetry);

        var first = telemetry[0];
        var last = telemetry[^1];

        _output.WriteLine($"serial       : {first.SerialNumber}");
        _output.WriteLine($"subtype      : {last.Subtype}");
        _output.WriteLine($"frame range  : {first.FrameNumber} -> {last.FrameNumber}");
        _output.WriteLine($"altitude     : {first.AltitudeMeters:N0} m -> {last.AltitudeMeters:N0} m");
        _output.WriteLine($"position     : {last.Latitude:F5}, {last.Longitude:F5}");
        _output.WriteLine($"temperature  : {last.TemperatureCelsius} C");
        _output.WriteLine($"humidity     : {last.RelativeHumidity} %");
        _output.WriteLine($"satellites   : {last.SatelliteCount}");

        // Identity and type must be recovered exactly.
        Assert.All(telemetry, frame => Assert.Equal(SondeType.Rs41, frame.Type));
        Assert.All(telemetry, frame => Assert.Equal("S1720982", frame.SerialNumber));

        // The balloon was ascending over south-east England.
        Assert.All(telemetry, frame => Assert.True(frame.HasValidPosition));
        Assert.All(telemetry, frame => Assert.InRange(frame.Latitude, 50.0, 51.5));
        Assert.All(telemetry, frame => Assert.InRange(frame.Longitude, 0.0, 2.0));
        Assert.All(telemetry, frame => Assert.InRange(frame.AltitudeMeters, 9_000, 20_000));

        Assert.True(
            last.AltitudeMeters > first.AltitudeMeters,
            $"expected ascent, got {first.AltitudeMeters:N0} -> {last.AltitudeMeters:N0}");
        Assert.True(last.VerticalVelocity > 0, "expected a positive climb rate");
        Assert.True(last.SatelliteCount >= 4, "expected a usable GPS fix");

        // Frame numbers must increase monotonically.
        Assert.Equal(
            telemetry.Select(frame => frame.FrameNumber).OrderBy(number => number),
            telemetry.Select(frame => frame.FrameNumber));

        Assert.Equal(0, pipeline.RestartCount);
    }
}
