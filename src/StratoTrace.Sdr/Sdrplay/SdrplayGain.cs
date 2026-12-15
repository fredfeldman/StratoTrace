namespace StratoTrace.Sdr.Sdrplay;

/// <summary>
/// Maps StratoTrace's single gain slider onto an SDRplay's two controls. The LNA state is a step of
/// RF attenuation (0 = most gain) whose size depends on the model and band; the IF gain is 0-39 dB
/// (an IF gain reduction of 59-20 dB). The slider first takes the LNA from its most attenuation to
/// none, one step per dB of slider, then raises the IF gain: RF gain before IF gain gives the best
/// noise figure, which is what a weak sonde needs.
/// </summary>
public static class SdrplayGain
{
    public const int MaxIfGain = 39;

    /// <summary>Top of the slider: every LNA step, plus the IF gain when it can be set by hand.</summary>
    public static int Maximum(int maxLnaState, bool hasIfGain) => maxLnaState + (hasIfGain ? MaxIfGain : 0);

    /// <summary>The LNA state and IF gain for a slider value.</summary>
    public static (int LnaState, int IfGainDb) FromSlider(double gain, int maxLnaState, bool hasIfGain)
    {
        var steps = (int)Math.Round(Math.Clamp(gain, 0, Maximum(maxLnaState, hasIfGain)));
        var lnaState = Math.Max(0, maxLnaState - steps);
        var ifGain = hasIfGain ? Math.Clamp(steps - maxLnaState, 0, MaxIfGain) : 0;
        return (lnaState, ifGain);
    }
}
