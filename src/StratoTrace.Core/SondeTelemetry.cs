namespace StratoTrace.Core;

public enum SondeType
{
    Unknown = 0,
    Rs41,
    Rs92,
    Dfm09,
    Dfm17,
    M10,
    M20,
    Imet4,
    Imet54,
    MeiseiIms100,
    MeiseiRs11g,
    Lms6,
    Mrz,
    Windsond,
}

/// <summary>One decoded telemetry frame, normalised across all sonde types.</summary>
public sealed record SondeTelemetry
{
    public required SondeType Type { get; init; }

    /// <summary>Manufacturer serial, e.g. "V1234567" for an RS41.</summary>
    public required string SerialNumber { get; init; }

    public required int FrameNumber { get; init; }

    /// <summary>Timestamp reported by the sonde's GPS receiver.</summary>
    public required DateTimeOffset Timestamp { get; init; }

    public required double Latitude { get; init; }

    public required double Longitude { get; init; }

    /// <summary>Altitude in metres above the GPS ellipsoid.</summary>
    public required double AltitudeMeters { get; init; }

    /// <summary>Horizontal speed in m/s.</summary>
    public double HorizontalVelocity { get; init; }

    /// <summary>Vertical speed in m/s; negative after burst.</summary>
    public double VerticalVelocity { get; init; }

    /// <summary>Course over ground in degrees.</summary>
    public double Heading { get; init; }

    public int SatelliteCount { get; init; }

    public double? TemperatureCelsius { get; init; }

    public double? RelativeHumidity { get; init; }

    public double? PressureHpa { get; init; }

    public double? BatteryVolts { get; init; }

    /// <summary>Burst-kill timer in seconds, when the sonde reports one.</summary>
    public int? BurstKillSeconds { get; init; }

    /// <summary>Sub-model, e.g. "RS41-SG" or "RS41-SGM".</summary>
    public string? Subtype { get; init; }

    public bool IsEncrypted { get; init; }

    /// <summary>Transmit frequency in kHz, when the decoder reports it.</summary>
    public int? FrequencyKhz { get; init; }

    /// <summary>
    /// Transmit frequency in MHz as decoded from the sonde's own telemetry (rs1729 "tx_frequency"),
    /// or null when the sonde did not report it. Unlike <see cref="FrequencyKhz"/> this never falls
    /// back to the receiver's tuned channel.
    /// </summary>
    public double? TransmitFrequencyMhz { get; init; }

    /// <summary>Auxiliary payload data (ozone sonde, XDATA).</summary>
    public string? AuxiliaryData { get; init; }

    /// <summary>
    /// Decoded from a recording being replayed rather than heard live. Such frames are shown
    /// but never saved to the flight history or the sonde catalogue, nor uploaded.
    /// </summary>
    public bool IsReplayed { get; init; }

    /// <summary>When this frame was received, as opposed to the sonde's own GPS time.</summary>
    public DateTimeOffset ReceivedAt { get; init; } = DateTimeOffset.UtcNow;

    public bool HasValidPosition =>
        Latitude is >= -90 and <= 90 &&
        Longitude is >= -180 and <= 180 &&
        (Latitude != 0 || Longitude != 0);
}
