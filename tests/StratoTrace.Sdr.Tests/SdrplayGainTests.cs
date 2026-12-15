using StratoTrace.Sdr.Sdrplay;

namespace StratoTrace.Sdr.Tests;

public class SdrplayGainTests
{
    [Fact]
    public void Slider_takes_the_lna_out_before_raising_the_if_gain()
    {
        // RSPdx: 27 LNA states, then 39 dB of IF gain.
        Assert.Equal((27, 0), SdrplayGain.FromSlider(0, 27, hasIfGain: true));
        Assert.Equal((17, 0), SdrplayGain.FromSlider(10, 27, hasIfGain: true));
        Assert.Equal((0, 0), SdrplayGain.FromSlider(27, 27, hasIfGain: true));
        Assert.Equal((0, 20), SdrplayGain.FromSlider(47, 27, hasIfGain: true));
        Assert.Equal((0, 39), SdrplayGain.FromSlider(66, 27, hasIfGain: true));
        Assert.Equal(66, SdrplayGain.Maximum(27, hasIfGain: true));
    }

    [Fact]
    public void Slider_is_limited_to_its_range()
    {
        Assert.Equal((27, 0), SdrplayGain.FromSlider(-5, 27, hasIfGain: true));
        Assert.Equal((0, 39), SdrplayGain.FromSlider(500, 27, hasIfGain: true));
    }

    [Fact]
    public void Without_if_gain_control_the_slider_only_moves_the_lna()
    {
        // SDRconnect sets the IF gain itself.
        Assert.Equal(9, SdrplayGain.Maximum(9, hasIfGain: false));
        Assert.Equal((4, 0), SdrplayGain.FromSlider(5, 9, hasIfGain: false));
        Assert.Equal((0, 0), SdrplayGain.FromSlider(40, 9, hasIfGain: false));
    }

    [Theory]
    [InlineData("RSPdxR2", SdrplayApi.RspDxR2)]
    [InlineData("RSPdx-R2", SdrplayApi.RspDxR2)]
    [InlineData("RSPdx", SdrplayApi.RspDx)]
    [InlineData("RSP1A", SdrplayApi.Rsp1a)]
    [InlineData("RSPduo", SdrplayApi.RspDuo)]
    [InlineData("RSP2pro", SdrplayApi.Rsp2)]
    public void Sdrconnect_names_map_to_models(string name, byte hwVer)
    {
        Assert.Equal(hwVer, SdrplayApi.ModelOf(name));
        Assert.StartsWith("RSP", SdrplayApi.ModelName(hwVer));
    }

    [Fact]
    public void Lna_states_follow_the_band()
    {
        // The RSPdx has 27 states around 403 MHz, fewer above 420 MHz.
        Assert.Equal(27, SdrplayApi.MaxLnaState(SdrplayApi.RspDxR2, 403e6));
        Assert.Equal(20, SdrplayApi.MaxLnaState(SdrplayApi.RspDxR2, 433e6));
        Assert.Equal(9, SdrplayApi.MaxLnaState(SdrplayApi.Rsp1a, 403e6));
    }
}
