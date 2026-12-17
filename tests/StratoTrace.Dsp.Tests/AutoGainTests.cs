namespace StratoTrace.Dsp.Tests;

public class AutoGainTests
{
    [Theory]
    [InlineData(-0.5, 30, 24)] // clipping: down fast
    [InlineData(-6, 30, 28)]   // above the band: down a little
    [InlineData(-18, 30, 30)]  // in the band: leave it
    [InlineData(-30, 30, 33)]  // below the band: up
    [InlineData(-55, 30, 36)]  // far below: up faster
    public void Steps_the_gain_towards_the_band(double peakDbfs, double gain, double expected) =>
        Assert.Equal(expected, new AutoGain().Next(peakDbfs, gain, 0, 60));

    [Fact]
    public void Stays_within_the_radios_range()
    {
        Assert.Equal(60, new AutoGain().Next(-70, 58, 0, 60));
        Assert.Equal(0, new AutoGain().Next(0, 2, 0, 60));
    }

    [Fact]
    public void At_a_limit_it_does_not_wait_for_a_change_that_did_not_happen()
    {
        var auto = new AutoGain(settleReadings: 2);

        Assert.Equal(60, auto.Next(-70, 60, 0, 60));
        Assert.Equal(54, auto.Next(0, 60, 0, 60));
    }

    [Fact]
    public void Waits_for_the_radio_to_settle_after_a_change()
    {
        var auto = new AutoGain(settleReadings: 2);

        Assert.Equal(36, auto.Next(-55, 30, 0, 60));
        Assert.Equal(36, auto.Next(-55, 36, 0, 60));
        Assert.Equal(36, auto.Next(-55, 36, 0, 60));
        Assert.Equal(42, auto.Next(-55, 36, 0, 60));
    }

    [Fact]
    public void Reset_ends_the_wait()
    {
        var auto = new AutoGain(settleReadings: 2);
        auto.Next(-55, 30, 0, 60);

        auto.Reset();

        Assert.Equal(42, auto.Next(-55, 36, 0, 60));
    }

    [Theory]
    [InlineData(-0.5, 30.0, SignalQuality.Overload)]
    [InlineData(-20, 20.0, SignalQuality.Good)]
    [InlineData(-20, 10.0, SignalQuality.Fair)]
    [InlineData(-20, 3.0, SignalQuality.Weak)]
    [InlineData(-20, null, SignalQuality.Unknown)]
    public void Rates_the_signal(double peakDbfs, double? snrDb, SignalQuality expected) =>
        Assert.Equal(expected, SignalQualityRating.Rate(peakDbfs, snrDb));
}
