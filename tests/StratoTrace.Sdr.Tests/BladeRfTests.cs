using StratoTrace.Sdr.BladeRf;

namespace StratoTrace.Sdr.Tests;

public class BladeRfTests
{
    [Theory]
    [InlineData("bladerf1", "bladeRF x40/x115")]
    [InlineData("bladerf2", "bladeRF 2.0 micro")]
    [InlineData("", "bladeRF")]
    public void Board_names_become_model_names(string board, string model) =>
        Assert.Equal(model, BladeRfApi.ModelName(board));

    [Fact]
    public void A_radio_is_described_by_product_and_short_serial()
    {
        var info = BladeRfRadioDeviceFactory.Describe("bladeRF 2.0", "f12ce1037830a1b27f3ceeba1f521413");

        Assert.Equal("bladerf", info.Driver);
        Assert.Equal("bladeRF 2.0 f12ce103", info.Label);
        Assert.Equal("f12ce1037830a1b27f3ceeba1f521413", info.Serial);
        Assert.Equal("driver=bladerf,serial=f12ce1037830a1b27f3ceeba1f521413", info.DeviceString);
    }

    [Fact]
    public void A_radio_without_serial_or_product_still_has_a_label()
    {
        var info = BladeRfRadioDeviceFactory.Describe(" ", string.Empty);

        Assert.Equal("bladeRF", info.Label);
        Assert.Null(info.Serial);
        Assert.Equal("driver=bladerf", info.DeviceString);
    }

    [Theory]
    [InlineData("bladeRF 2.0", new[] { "RX1", "RX2" })]
    [InlineData("bladeRF", new[] { "RX" })]
    public void Antennas_are_known_before_the_radio_is_opened(string product, string[] antennas) =>
        Assert.Equal(antennas, BladeRfRadioDeviceFactory.Describe(product, "f12ce103").Antennas);

    [Theory]
    [InlineData("rtlsdr", new[] { "RX" })]
    [InlineData("hackrf", new[] { "TX/RX" })]
    [InlineData("airspy", new[] { "RX" })]
    [InlineData("airspyhf", new[] { "RX" })]
    [InlineData("lime", new string[0])]
    public void Soapy_radios_with_one_fixed_port_list_it_before_opening(string driver, string[] antennas) =>
        Assert.Equal(antennas, SoapyRadioDeviceFactory.AntennasOf(driver));
}
