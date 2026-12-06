using System.Threading.Channels;
using StratoTrace.Core;
using Xunit.Abstractions;

namespace StratoTrace.Decoders.Tests;

public class SondePipelineTests
{
    private readonly ITestOutputHelper _output;
    private readonly DecoderCatalog _catalog = new();

    public SondePipelineTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task MissingDecoder_FailsFastWithBuildInstructions()
    {
        await using var pipeline = new SondePipeline(new SondePipelineOptions
        {
            SondeType = SondeType.Rs41,
            DecoderPath = Path.Combine(Path.GetTempPath(), "not-a-decoder.exe"),
            SondeFrequencyHz = 404_500_000,
        });

        var channel = Channel.CreateUnbounded<IqBlock>();
        var exception = await Assert.ThrowsAsync<FileNotFoundException>(
            () => pipeline.StartAsync(channel.Reader));

        Assert.Contains("build-decoders.ps1", exception.Message, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task DecoderReceivesTheRateTheExtractorActuallyProduces()
    {
        var executable = _catalog.FindExecutable(SondeType.Rs41);
        Skip.If(executable is null, "rs41mod not built. Run native/build-decoders.ps1.");

        // 2.048 MS/s / 48 kHz is not an integer ratio: decimation 43 gives 47,628 S/s.
        const double inputRate = 2_048_000;
        const double centerFrequency = 403_000_000;

        // 900 kHz above centre, inside the +/-1.024 MHz window.
        const double sondeFrequency = 403_900_000;

        await using var pipeline = new SondePipeline(new SondePipelineOptions
        {
            SondeType = SondeType.Rs41,
            DecoderPath = executable!,
            SondeFrequencyHz = sondeFrequency,
            DecoderSampleRate = 48_000,
        });

        var channel = Channel.CreateUnbounded<IqBlock>();
        await pipeline.StartAsync(channel.Reader);

        for (var i = 0; i < 8; i++)
        {
            var block = IqBlock.Rent(65_536, i * 65_536L, inputRate, centerFrequency);
            block.WritableSpan.Clear();
            await channel.Writer.WriteAsync(block);
        }

        await Task.Delay(1500);

        var expected = inputRate / 43;
        _output.WriteLine($"expected rate {expected:N0}, pipeline reports {pipeline.ActualSampleRate:N0}");

        Assert.Equal(43, (int)Math.Round(inputRate / pipeline.ActualSampleRate));
        Assert.Equal(expected, pipeline.ActualSampleRate, 0);

        channel.Writer.Complete();
        await pipeline.StopAsync();
    }

    [SkippableFact]
    public async Task SampleRateChange_RebuildsTheExtractorAndRelaunchesTheDecoder()
    {
        var executable = _catalog.FindExecutable(SondeType.Rs41);
        Skip.If(executable is null, "rs41mod not built. Run native/build-decoders.ps1.");

        const double centerFrequency = 403_000_000;

        await using var pipeline = new SondePipeline(new SondePipelineOptions
        {
            SondeType = SondeType.Rs41,
            DecoderPath = executable!,
            SondeFrequencyHz = 403_100_000,
            DecoderSampleRate = 48_000,
        });

        var channel = Channel.CreateUnbounded<IqBlock>();
        await pipeline.StartAsync(channel.Reader);

        async Task FeedAsync(double rate, long start)
        {
            for (var i = 0; i < 4; i++)
            {
                var block = IqBlock.Rent(65_536, start + (i * 65_536L), rate, centerFrequency);
                block.WritableSpan.Clear();
                await channel.Writer.WriteAsync(block);
            }
        }

        static async Task WaitForAsync(Func<bool> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!condition() && !timeout.IsCancellationRequested)
            {
                await Task.Delay(50, CancellationToken.None);
            }
        }

        // 2.048 MS/s / 43 = 47,628 S/s.
        await FeedAsync(2_048_000, 0);
        await WaitForAsync(() => pipeline.DecoderRate == 47_628);
        Assert.Equal(47_628, pipeline.DecoderRate);
        Assert.Equal(1, pipeline.DecoderLaunches);

        // 2.4 MS/s / 50 = 48,000 S/s: the old decoder would still be told 47,628.
        await FeedAsync(2_400_000, 1_000_000);
        await WaitForAsync(() => pipeline.DecoderRate == 48_000);

        Assert.Equal(48_000, pipeline.ActualSampleRate, 0);
        Assert.Equal(48_000, pipeline.DecoderRate);
        Assert.Equal(2, pipeline.DecoderLaunches);

        channel.Writer.Complete();
        await pipeline.StopAsync();
    }

    [SkippableFact]
    public async Task SondeOutsideTheTunedSpan_IsSkippedWithoutStartingADecoder()
    {
        var executable = _catalog.FindExecutable(SondeType.Rs41);
        Skip.If(executable is null, "rs41mod not built. Run native/build-decoders.ps1.");

        await using var pipeline = new SondePipeline(new SondePipelineOptions
        {
            SondeType = SondeType.Rs41,
            DecoderPath = executable!,
            // 10 MHz away from a 2.048 MHz-wide window.
            SondeFrequencyHz = 413_000_000,
        });

        var channel = Channel.CreateUnbounded<IqBlock>();
        await pipeline.StartAsync(channel.Reader);

        var block = IqBlock.Rent(4096, 0, 2_048_000, 403_000_000);
        block.WritableSpan.Clear();
        await channel.Writer.WriteAsync(block);

        await Task.Delay(400);

        Assert.Equal(0, pipeline.ActualSampleRate);
        Assert.Equal(0, pipeline.FramesDecoded);

        channel.Writer.Complete();
        await pipeline.StopAsync();
    }

    [SkippableFact]
    public async Task PipelineLaunchesTheRealDecoderAndFeedsIt()
    {
        var executable = _catalog.FindExecutable(SondeType.Rs41);
        Skip.If(executable is null, "rs41mod not built. Run native/build-decoders.ps1.");

        await using var pipeline = new SondePipeline(new SondePipelineOptions
        {
            SondeType = SondeType.Rs41,
            DecoderPath = executable!,
            SondeFrequencyHz = 403_200_000,
            DecoderSampleRate = 48_000,
        });

        var channel = Channel.CreateUnbounded<IqBlock>();
        var diagnostics = new List<string>();
        pipeline.DecoderDiagnostic += (_, line) => diagnostics.Add(line);
        await pipeline.StartAsync(channel.Reader);

        // rs1729 treats a short read as end-of-stream, so the feed must stay continuous
        // for as long as we expect the decoder to live. A live SDR satisfies this naturally.
        using var feeding = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var random = new Random(7);
        var index = 0L;

        var feeder = Task.Run(async () =>
        {
            while (!feeding.IsCancellationRequested)
            {
                var block = IqBlock.Rent(32_768, index, 2_048_000, 403_000_000);
                index += 32_768;

                var span = block.WritableSpan;
                for (var s = 0; s < span.Length; s++)
                {
                    span[s] = new Complex32(
                        (float)((random.NextDouble() * 2) - 1),
                        (float)((random.NextDouble() * 2) - 1));
                }

                await channel.Writer.WriteAsync(block, CancellationToken.None);
                await Task.Delay(10, CancellationToken.None);
            }
        }, CancellationToken.None);

        await Task.Delay(1500);

        var restartsWhileStreaming = pipeline.RestartCount;
        var rateWhileStreaming = pipeline.ActualSampleRate;

        await feeder;
        channel.Writer.Complete();

        _output.WriteLine($"decoder rate {rateWhileStreaming:N0}, restarts {restartsWhileStreaming}");
        foreach (var line in diagnostics)
        {
            _output.WriteLine($"diag: {line}");
        }

        // Noise yields no frames, but the decoder must stay alive on a continuous stream.
        // stderr is not asserted: the C runtime block-buffers it while the process keeps running.
        Assert.True(rateWhileStreaming > 0);
        Assert.Equal(0, restartsWhileStreaming);

        await pipeline.StopAsync();
    }
}

