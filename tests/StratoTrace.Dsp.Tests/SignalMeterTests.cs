using StratoTrace.Core;

namespace StratoTrace.Dsp.Tests;

public class SignalMeterTests
{
    [Fact]
    public void PeakIsTheLargestIOrQ()
    {
        Complex32[] samples = [new(0.1f, -0.2f), new(-0.5f, 0.3f), new(0.05f, 0.05f)];

        Assert.Equal(0.5f, SignalMeter.PeakMagnitude(samples));
    }

    [Theory]
    [InlineData(1.0, 0)]
    [InlineData(0.1, -20)]
    [InlineData(0.0, -180)]
    public void ConvertsToDbfs(double magnitude, double expected) =>
        Assert.Equal(expected, SignalMeter.ToDbfs(magnitude), 6);

    [Theory]
    [InlineData(-0.5, true, "clipping")]
    [InlineData(-20, false, null)]
    [InlineData(-60, true, "raise the gain")]
    public void AdvisesOnlyWhenTheLevelIsWrong(double dbfs, bool warn, string? advice)
    {
        Assert.Equal(warn, SignalMeter.NeedsGainChange(dbfs));
        var text = SignalMeter.DescribePeak(dbfs);
        Assert.StartsWith("IQ peak", text);
        if (advice is not null)
        {
            Assert.Contains(advice, text);
        }
    }

    [Fact]
    public void SnrIsThePeakNearTheSondeAboveTheFloor()
    {
        // 1024 bins over 1.024 MHz: 1 kHz per bin, centre bin 512 at 400 MHz.
        var spectrum = Enumerable.Repeat(-100f, 1024).ToArray();
        spectrum[512 + 20] = -82f; // sonde at 400.020 MHz
        spectrum[512 + 300] = -40f; // strong signal elsewhere must not count

        var snr = SignalMeter.SignalToNoiseDb(spectrum, 400e6, 1.024e6, 400.020e6);

        Assert.Equal(18, snr!.Value, 3);
    }

    [Fact]
    public void SnrIsNullOutsideTheSpectrum()
    {
        var spectrum = Enumerable.Repeat(-100f, 1024).ToArray();

        Assert.Null(SignalMeter.SignalToNoiseDb(spectrum, 400e6, 1.024e6, 401e6));
    }

    [Fact]
    public void ASondeNearTheEdgeOfANarrowWindowStillHasAnSnr()
    {
        // 32 bins over 32 kHz: the sonde 2 kHz inside the top edge, closer than the search half-width.
        var spectrum = Enumerable.Repeat(-100f, 32).ToArray();
        spectrum[30] = -80f;

        var snr = SignalMeter.SignalToNoiseDb(spectrum, 400e6, 32e3, 400.014e6);

        Assert.Equal(20, snr!.Value, 3);
    }
}
