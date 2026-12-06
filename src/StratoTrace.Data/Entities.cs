using System.ComponentModel.DataAnnotations;
using StratoTrace.Core;

namespace StratoTrace.Data;

/// <summary>A radiosonde that has been heard, or is expected on a known frequency.</summary>
public class Sonde
{
    public int Id { get; set; }

    [MaxLength(32)]
    public required string SerialNumber { get; set; }

    public SondeType Type { get; set; }

    /// <summary>Transmit frequency in kHz, e.g. 405800.</summary>
    public int FrequencyKhz { get; set; }

    public DateTimeOffset FirstHeard { get; set; }

    public DateTimeOffset LastHeard { get; set; }

    public int FrameCount { get; set; }

    public double? LastLatitude { get; set; }

    public double? LastLongitude { get; set; }

    public double? LastAltitudeMeters { get; set; }

    public double? MaxAltitudeMeters { get; set; }

    public double? BurstAltitudeMeters { get; set; }

    [MaxLength(32)]
    public string? Subtype { get; set; }

    public int? LaunchSiteId { get; set; }

    public LaunchSite? LaunchSite { get; set; }

    [MaxLength(256)]
    public string? Notes { get; set; }

    public double FrequencyMhz => FrequencyKhz / 1000.0;
}

/// <summary>A station that releases sondes, used to predict where to look and to group flights.</summary>
public class LaunchSite
{
    public int Id { get; set; }

    [MaxLength(128)]
    public required string Name { get; set; }

    /// <summary>WMO station identifier, when the site has one.</summary>
    [MaxLength(16)]
    public string? StationId { get; set; }

    public double Latitude { get; set; }

    public double Longitude { get; set; }

    public double AltitudeMeters { get; set; }

    [MaxLength(64)]
    public string? Country { get; set; }

    /// <summary>Sonde type usually flown from this site, when known.</summary>
    public SondeType? UsualType { get; set; }

    public ICollection<Sonde> Sondes { get; set; } = [];
}

/// <summary>
/// A frequency worth listening on. Radiosondes are assigned channels regionally, so this both
/// seeds the scanner and gives the user a pick-list of sensible frequencies.
/// </summary>
public class FrequencyPlanEntry
{
    public int Id { get; set; }

    [MaxLength(64)]
    public required string Region { get; set; }

    public int FrequencyKhz { get; set; }

    public SondeType? ExpectedType { get; set; }

    public bool IsEnabled { get; set; } = true;

    [MaxLength(128)]
    public string? Notes { get; set; }

    public double FrequencyMhz => FrequencyKhz / 1000.0;
}
