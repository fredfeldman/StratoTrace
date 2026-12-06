using StratoTrace.Core;

namespace StratoTrace.App.Services;

public sealed class TuneRequestedEventArgs(double frequencyMhz, SondeType sondeType) : EventArgs
{
    public double FrequencyMhz { get; } = frequencyMhz;

    public SondeType SondeType { get; } = sondeType;
}

/// <summary>
/// Carries a "tune to this" request from the Sondes tab to the Radio and Decode tabs, so the
/// catalogue does not need to know about either of them.
/// </summary>
public sealed class SondeTuningService
{
    public event EventHandler<TuneRequestedEventArgs>? TuneRequested;

    public void RequestTune(double frequencyMhz, SondeType sondeType) =>
        TuneRequested?.Invoke(this, new TuneRequestedEventArgs(frequencyMhz, sondeType));
}
