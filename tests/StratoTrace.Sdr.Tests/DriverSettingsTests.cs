namespace StratoTrace.Sdr.Tests;

public class DriverSettingsTests
{
    [Theory]
    [InlineData("sdrplay", "biasT_ctrl")]
    [InlineData("hackrf", "bias_tx")]
    [InlineData("airspy", "biastee")]
    [InlineData("rtlsdr", "biastee")]
    [InlineData("bladerf", "biastee_rx")]
    [InlineData("RTLSDR", "biastee")]
    public void BiasTeeKeyIsKnownForRadiosThatHaveOne(string driver, string expected) =>
        Assert.Equal(expected, DriverSettings.BiasTeeKeyFor(driver));

    [Theory]
    [InlineData("airspyhf")]
    [InlineData("replay")]
    [InlineData("")]
    public void BiasTeeKeyIsNullWhenNoneIsKnown(string driver) =>
        Assert.Null(DriverSettings.BiasTeeKeyFor(driver));
}
