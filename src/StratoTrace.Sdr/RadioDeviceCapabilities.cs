namespace StratoTrace.Sdr;

/// <summary>An inclusive numeric range advertised by a device, with an optional step.</summary>
public readonly record struct ValueRange(double Minimum, double Maximum, double Step = 0)
{
    public bool Contains(double value) => value >= Minimum && value <= Maximum;

    public double Clamp(double value) => Math.Clamp(value, Minimum, Maximum);

    public override string ToString() =>
        Step > 0 ? $"{Minimum}..{Maximum} step {Step}" : $"{Minimum}..{Maximum}";
}

/// <summary>A named gain stage, e.g. "LNA", "IFGR", "TUNER".</summary>
public sealed record GainElement(string Name, ValueRange Range);

/// <summary>Identifies a device before it is opened.</summary>
public sealed record RadioDeviceInfo
{
    public required string Driver { get; init; }

    public required string Label { get; init; }

    /// <summary>Serial number or other stable identity, when the driver reports one.</summary>
    public string? Serial { get; init; }

    /// <summary>Opaque args string passed back to the factory to open this exact device.</summary>
    public required string DeviceString { get; init; }

    public IReadOnlyDictionary<string, string> Arguments { get; init; } =
        new Dictionary<string, string>();

    public override string ToString() => Label;
}

/// <summary>What an opened device actually supports, probed once at open time.</summary>
public sealed record RadioDeviceCapabilities
{
    public required string HardwareKey { get; init; }

    public required ValueRange FrequencyRange { get; init; }

    /// <summary>Discrete sample rates, when the driver advertises a list.</summary>
    public IReadOnlyList<double> SampleRates { get; init; } = [];

    /// <summary>Continuous sample-rate ranges, when the driver advertises ranges instead.</summary>
    public IReadOnlyList<ValueRange> SampleRateRanges { get; init; } = [];

    public IReadOnlyList<string> Antennas { get; init; } = [];

    public IReadOnlyList<GainElement> GainElements { get; init; } = [];

    public required ValueRange OverallGainRange { get; init; }

    public bool SupportsAutomaticGain { get; init; }

    /// <summary>
    /// Whether the driver removes the DC offset at the centre frequency. Without it (HackRF) the
    /// centre carries a strong spike that swamps a weak signal tuned exactly onto it.
    /// </summary>
    public bool SupportsDcOffsetCorrection { get; init; }

    /// <summary>Largest sample rate that is safe to run continuously, used to bound wideband scanning.</summary>
    public double MaxSampleRate =>
        SampleRates.Count > 0
            ? SampleRates.Max()
            : SampleRateRanges.Count > 0
                ? SampleRateRanges.Max(r => r.Maximum)
                : 0;
}
