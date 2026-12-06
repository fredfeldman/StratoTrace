using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Core;
using StratoTrace.Decoders;
using StratoTrace.Sdr;

namespace StratoTrace.Decoders.Tests;

/// <summary>
/// Proves several pipelines can share one IQ stream, which is what multi-sonde decoding relies on.
/// </summary>
public sealed class ConcurrentPipelineTests
{
    private static readonly string CapturePath = ReferenceCapture.Path;
    private const double SondeFrequencyHz = 405_810_482;

    [SkippableFact]
    public async Task TwoPipelinesShareOneStreamAndBothDecode()
    {
        Skip.IfNot(File.Exists(CapturePath), "Reference capture not available.");

        var decoder = new DecoderCatalog().FindExecutable(SondeType.Rs41);
        Skip.If(decoder is null, "RS41 decoder not built.");

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        await using var device = new IqReplayRadioDevice(
            IqReplayRadioDevice.OptionsForFile(CapturePath, loop: false));
        await using var distributor = new IqDistributor(NullLogger<IqDistributor>.Instance);

        await device.StartAsync(cts.Token);
        distributor.Start(device.Samples, cts.Token);

        // Both target the same sonde: the second pipeline must not starve the first.
        await using var first = CreatePipeline(decoder!);
        await using var second = CreatePipeline(decoder!);

        var firstFeed = distributor.Subscribe(32);
        var secondFeed = distributor.Subscribe(32);

        await first.StartAsync(firstFeed, cts.Token);
        await second.StartAsync(secondFeed, cts.Token);

        var counts = await Task.WhenAll(
            CountFramesAsync(first, cts.Token),
            CountFramesAsync(second, cts.Token));

        Assert.True(counts[0] > 0, $"First pipeline decoded {counts[0]} frames.");
        Assert.True(counts[1] > 0, $"Second pipeline decoded {counts[1]} frames.");
    }

    private static SondePipeline CreatePipeline(string decoderPath) =>
        new(new SondePipelineOptions
        {
            SondeType = SondeType.Rs41,
            DecoderPath = decoderPath,
            SondeFrequencyHz = SondeFrequencyHz,
        });

    private static async Task<int> CountFramesAsync(SondePipeline pipeline, CancellationToken cancellationToken)
    {
        var frames = 0;
        try
        {
            await foreach (var _ in pipeline.Telemetry.ReadAllAsync(cancellationToken))
            {
                frames++;
            }
        }
        catch (OperationCanceledException)
        {
        }

        return frames;
    }
}
