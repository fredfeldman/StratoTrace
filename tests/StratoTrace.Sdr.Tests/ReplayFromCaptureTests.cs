using StratoTrace.Core;
using Xunit.Abstractions;

namespace StratoTrace.Sdr.Tests;

/// <summary>
/// Replaying a recorded capture is how the whole application can be exercised without hardware,
/// so the parameters must come back from the file itself rather than being typed in.
/// </summary>
public class ReplayFromCaptureTests
{
    private static readonly string CapturePath =
        ReferenceCapture.Path;

    private readonly ITestOutputHelper _output;

    public ReplayFromCaptureTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public void OptionsForWavFile_RecoverTuningFromTheHeader()
    {
        Skip.IfNot(File.Exists(CapturePath), $"Capture not found at {CapturePath}");

        var options = IqReplayRadioDevice.OptionsForFile(CapturePath);

        _output.WriteLine($"rate   : {options.SampleRate:N0} S/s");
        _output.WriteLine($"centre : {options.CenterFrequency:N0} Hz");

        Assert.Equal(31_250, options.SampleRate);
        Assert.Equal(405_800_240, options.CenterFrequency);
    }

    [SkippableFact]
    public async Task ReplayingAWavCapture_ProducesCorrectlyTaggedBlocks()
    {
        Skip.IfNot(File.Exists(CapturePath), $"Capture not found at {CapturePath}");

        var options = IqReplayRadioDevice.OptionsForFile(CapturePath, loop: false) with
        {
            RealTime = false,
            BlockSize = 8192,
        };

        await using var device = new IqReplayRadioDevice(options);
        await device.StartAsync();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var total = 0L;
        var blocks = 0;
        var nonZero = false;

        try
        {
            while (blocks < 200 && await device.Samples.WaitToReadAsync(timeout.Token))
            {
                while (blocks < 200 && device.Samples.TryRead(out var block))
                {
                    using (block)
                    {
                        Assert.Equal(31_250, block.SampleRate);
                        Assert.Equal(405_800_240, block.CenterFrequency);
                        Assert.Equal(total, block.SampleIndex);

                        foreach (var sample in block.Span)
                        {
                            if (sample.Real != 0 || sample.Imaginary != 0)
                            {
                                nonZero = true;
                                break;
                            }
                        }

                        total += block.Length;
                        blocks++;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }

        await device.StopAsync();

        _output.WriteLine($"replayed {blocks} blocks, {total:N0} samples");

        Assert.True(blocks > 0, "no blocks were replayed");
        Assert.True(nonZero, "replayed samples were all zero");
    }

    [Fact]
    public void RawCaptureWithoutSidecar_FailsWithAClearMessage()
    {
        var path = Path.Combine(Path.GetTempPath(), $"stratotrace-{Guid.NewGuid():N}.cf32");
        File.WriteAllBytes(path, new byte[64]);

        try
        {
            var exception = Assert.Throws<InvalidDataException>(
                () => IqReplayRadioDevice.OptionsForFile(path));

            Assert.Contains("sidecar", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
