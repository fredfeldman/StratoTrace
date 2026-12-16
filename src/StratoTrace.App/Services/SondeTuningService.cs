using StratoTrace.Core;

namespace StratoTrace.App.Services;

public sealed class TuneRequestedEventArgs(double frequencyMhz, SondeType sondeType) : EventArgs
{
    public double FrequencyMhz { get; } = frequencyMhz;

    public SondeType SondeType { get; } = sondeType;
}

/// <summary>
/// The tuning frequency, shared by the Radio and Decode tabs and by Listen: the signal of interest,
/// which the radio's centre is kept off to one side of, clear of its DC spike. Also carries "tune
/// to this sonde" requests from the Sondes tab, so the catalogue needn't know about the others.
/// </summary>
public sealed class SondeTuningService
{
    public event EventHandler<TuneRequestedEventArgs>? TuneRequested;

    /// <summary>Raised on every <see cref="SetTuning"/>, even to the same frequency, so the radio can recentre.</summary>
    public event EventHandler<double>? TuningChanged;

    /// <summary>The tuning frequency in MHz.</summary>
    public double TuningMhz { get; private set; } = 405.810;

    public void SetTuning(double frequencyMhz)
    {
        TuningMhz = Math.Round(frequencyMhz, 6);
        TuningChanged?.Invoke(this, TuningMhz);
    }

    public void RequestTune(double frequencyMhz, SondeType sondeType)
    {
        SetTuning(frequencyMhz);
        TuneRequested?.Invoke(this, new TuneRequestedEventArgs(frequencyMhz, sondeType));
    }
}
