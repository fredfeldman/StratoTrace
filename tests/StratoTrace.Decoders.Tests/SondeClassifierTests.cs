using StratoTrace.Core;
using StratoTrace.Decoders;
using StratoTrace.Sdr;

namespace StratoTrace.Decoders.Tests;

public sealed class SondeClassifierTests
{
    private static readonly string CapturePath = ReferenceCapture.Path;

    [SkippableTheory]
    [InlineData(405_810_482)] // the decoded sonde frequency
    [InlineData(405_810_500)] // what the window scan reports
    [InlineData(405_810_150)] // a coarse scan can be a few hundred Hz out
    public async Task ReferenceCapture_IsClassifiedAsRs41(double frequencyHz)
    {
        Skip.IfNot(File.Exists(CapturePath), "Reference capture not available.");

        var dftDetect = new DecoderCatalog().FindDftDetect();
        Skip.If(dftDetect is null, "dft_detect not built.");

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await using var device = new IqReplayRadioDevice(
            IqReplayRadioDevice.OptionsForFile(CapturePath, loop: false, realTime: false));
        await device.StartAsync(cts.Token);

        var detection = await new SondeClassifier(dftDetect!)
            .ClassifyAsync(device.Samples, frequencyHz, cancellationToken: cts.Token);

        Assert.NotNull(detection);
        Assert.Equal(SondeType.Rs41, detection!.Type);
    }

    [SkippableFact]
    public async Task EmptyChannel_IsNotClassified()
    {
        Skip.IfNot(File.Exists(CapturePath), "Reference capture not available.");

        var dftDetect = new DecoderCatalog().FindDftDetect();
        Skip.If(dftDetect is null, "dft_detect not built.");

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        await using var device = new IqReplayRadioDevice(
            IqReplayRadioDevice.OptionsForFile(CapturePath, loop: false, realTime: false));
        await device.StartAsync(cts.Token);

        // 10 kHz below the centre: noise only, nowhere near the sonde.
        var detection = await new SondeClassifier(dftDetect!)
            .ClassifyAsync(device.Samples, 405_790_000, cancellationToken: cts.Token);

        Assert.Null(detection);
    }

    [Fact]
    public void Wav_IsStereoFloatWithTheRightSizes()
    {
        var wav = SondeClassifier.BuildWav([new Complex32(0.5f, -0.25f), new Complex32(1, -1)], 48_000);

        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(path, wav);
        try
        {
            using var reader = WavIqReader.Open(path);
            var samples = new Complex32[4];

            Assert.Equal(48_000, reader.SampleRate);
            Assert.Equal(2, reader.ReadSamples(samples));
            Assert.Equal(new Complex32(0.5f, -0.25f), samples[0]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("RS41: 0.9750", SondeType.Rs41, 0.975)]
    [InlineData("M10: -0.8812 , +12.3Hz", SondeType.M10, -0.8812)]
    [InlineData("DFM9: 0.7012 , -40.0Hz", SondeType.Dfm09, 0.7012)]
    public void DetectionLines_WithAFrequencySuffix_AreParsed(string line, SondeType type, double score)
    {
        var detection = DftDetectAdapter.ParseDetection(line);

        Assert.NotNull(detection);
        Assert.Equal(type, detection!.Type);
        Assert.Equal(score, detection.Score, 4);
    }
}
