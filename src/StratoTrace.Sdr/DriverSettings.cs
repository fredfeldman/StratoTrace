namespace StratoTrace.Sdr;

/// <summary>
/// Driver-specific setting keys passed through <see cref="IRadioDevice.WriteDriverSetting"/>.
/// SoapySDR has no first-class API for these, and the accepted keys are defined by each
/// backend module rather than by SoapySDR itself.
/// </summary>
public static class DriverSettings
{
    public static class SdrPlay
    {
        /// <summary>"true"/"false". Powers the bias-T on the active antenna port.</summary>
        public const string BiasTee = "biasT_ctrl";

        /// <summary>"true"/"false". Broadcast FM/MW notch filter.</summary>
        public const string RfNotch = "rfnotch_ctrl";

        /// <summary>"true"/"false". DAB notch filter.</summary>
        public const string DabNotch = "dabnotch_ctrl";

        /// <summary>IF mode, e.g. "Zero-IF" or "Low-IF".</summary>
        public const string IfMode = "if_mode";

        /// <summary>"true"/"false". Automatic DC offset correction.</summary>
        public const string DcCorrection = "iqcorr_ctrl";

        /// <summary>RSPdx-specific HDR mode for reception below 2 MHz.</summary>
        public const string HdrMode = "hdr_ctrl";
    }

    public static class HackRf
    {
        /// <summary>"true"/"false". Front-end RF amplifier (+14 dB).</summary>
        public const string AmpEnable = "amp";

        /// <summary>"true"/"false". Antenna port bias voltage.</summary>
        public const string BiasTee = "bias_tx";
    }

    public static class RtlSdr
    {
        /// <summary>"true"/"false". Bias-T on RTL-SDR Blog V3 and later dongles.</summary>
        public const string BiasTee = "biastee";
    }

    public static class BladeRf
    {
        /// <summary>"true"/"false". Bias-T on the receive port (bladeRF 2.0 micro).</summary>
        public const string BiasTee = "biastee_rx";

        /// <summary>Transverter/expansion board selection, e.g. "XB200".</summary>
        public const string ExpansionBoard = "xb200";

        /// <summary>"true"/"false". 2x oversampling on supported firmware.</summary>
        public const string Oversample = "oversample";
    }

    public static class Airspy
    {
        /// <summary>"true"/"false". Bias-T power on the antenna port.</summary>
        public const string BiasTee = "biastee";
    }

    /// <summary>
    /// The setting that switches the bias-T for a SoapySDR driver, or null when StratoTrace knows
    /// of none (the radio may have no bias-T, as on the Airspy HF+).
    /// </summary>
    public static string? BiasTeeKeyFor(string driver) => driver.ToLowerInvariant() switch
    {
        "sdrplay" => SdrPlay.BiasTee,
        "hackrf" => HackRf.BiasTee,
        "airspy" => Airspy.BiasTee,
        "rtlsdr" => RtlSdr.BiasTee,
        "bladerf" => BladeRf.BiasTee,
        _ => null,
    };
}
