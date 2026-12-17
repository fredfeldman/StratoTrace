namespace StratoTrace.Dsp;

/// <summary>
/// Steers the receive gain from the IQ peak, measured a few times a second: as much gain as the
/// converter takes without clipping, so a weak sonde rises out of the converter's own noise while a
/// strong signal nearby still has headroom. After each change it waits for the radio to settle and
/// for a fresh peak before deciding again.
/// </summary>
public sealed class AutoGain
{
    /// <summary>Above this the converter is close to clipping: come down fast.</summary>
    public const double NearClippingDbfs = -3;

    /// <summary>The top of the band aimed for: above it, come down a little.</summary>
    public const double HighDbfs = -10;

    /// <summary>The bottom of the band aimed for: below it, go up.</summary>
    public const double LowDbfs = -25;

    /// <summary>Far below the band: go up faster.</summary>
    public const double VeryLowDbfs = -40;

    private readonly int _settleReadings;
    private int _wait;

    /// <param name="settleReadings">Peak readings to skip after a change, while the radio settles.</param>
    public AutoGain(int settleReadings = 2)
    {
        _settleReadings = settleReadings;
    }

    /// <summary>
    /// The gain to use after a reading of <paramref name="peakDbfs"/> at <paramref name="gainDb"/>,
    /// within <paramref name="minimumDb"/>..<paramref name="maximumDb"/>; the same gain when it is right,
    /// at a limit, or still settling from the last change.
    /// </summary>
    public double Next(double peakDbfs, double gainDb, double minimumDb, double maximumDb)
    {
        if (_wait > 0)
        {
            _wait--;
            return gainDb;
        }

        var step = peakDbfs switch
        {
            >= NearClippingDbfs => -6,
            > HighDbfs => -2,
            < VeryLowDbfs => 6,
            < LowDbfs => 3,
            _ => 0,
        };

        var next = Math.Clamp(gainDb + step, minimumDb, maximumDb);
        if (Math.Abs(next - gainDb) < 0.5)
        {
            return gainDb;
        }

        _wait = _settleReadings;
        return next;
    }

    /// <summary>Forget any wait: the radio was restarted, retuned or its gain set by hand.</summary>
    public void Reset() => _wait = 0;
}

/// <summary>How usable the signal at the tuning frequency is, for the indicator on the Radio tab.</summary>
public enum SignalQuality
{
    /// <summary>No radio running, or no measurement yet.</summary>
    Unknown,

    /// <summary>The converter is clipping: everything is distorted until the gain comes down.</summary>
    Overload,

    /// <summary>Nothing clear of the noise at the tuning frequency.</summary>
    Weak,

    /// <summary>A signal is there, but decoding may drop frames.</summary>
    Fair,

    /// <summary>Strong enough to decode reliably.</summary>
    Good,
}

public static class SignalQualityRating
{
    /// <summary>SNR at or above this decodes reliably.</summary>
    public const double GoodSnrDb = 15;

    /// <summary>SNR at or above this is a usable signal, below it barely there.</summary>
    public const double FairSnrDb = 8;

    /// <summary>
    /// Rates the signal from the IQ peak and the SNR at the tuning frequency (null when it is
    /// outside the window or not measured yet).
    /// </summary>
    public static SignalQuality Rate(double peakDbfs, double? snrDb) =>
        peakDbfs >= SignalMeter.ClippingDbfs ? SignalQuality.Overload
        : snrDb is not { } snr ? SignalQuality.Unknown
        : snr >= GoodSnrDb ? SignalQuality.Good
        : snr >= FairSnrDb ? SignalQuality.Fair
        : SignalQuality.Weak;
}
