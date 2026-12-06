using CommunityToolkit.Mvvm.ComponentModel;
using StratoTrace.Core;

namespace StratoTrace.App.Services;

/// <summary>
/// The unit system and receiving-station position every view formats against. One shared
/// instance, reachable from XAML through <see cref="Current"/> so grid column headers (which have
/// no DataContext) can bind to it too. <see cref="Revision"/> changes on any edit, so a
/// MultiBinding that includes it re-formats when the user switches units or moves the station.
/// </summary>
public sealed partial class DisplayPreferences : ObservableObject
{
    public static DisplayPreferences Current { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Revision))]
    [NotifyPropertyChangedFor(nameof(AltitudeUnit))]
    [NotifyPropertyChangedFor(nameof(DistanceUnit))]
    [NotifyPropertyChangedFor(nameof(SpeedUnit))]
    [NotifyPropertyChangedFor(nameof(ClimbUnit))]
    [NotifyPropertyChangedFor(nameof(TemperatureUnit))]
    private UnitSystem _unitSystem = UnitSystem.Metric;

    private double _stationLatitude;
    private double _stationLongitude;
    private double _stationAltitudeMeters;
    private int _revision;

    /// <summary>Changes whenever anything that affects formatting changes.</summary>
    public int Revision => _revision;

    public double StationLatitude => _stationLatitude;

    public double StationLongitude => _stationLongitude;

    public double StationAltitudeMeters => _stationAltitudeMeters;

    /// <summary>0, 0 means the user has not set a station position, so there is nothing to measure from.</summary>
    public bool HasStation => _stationLatitude != 0 || _stationLongitude != 0;

    public string AltitudeUnit => Units.Label(Quantity.Altitude, UnitSystem);

    public string DistanceUnit => Units.Label(Quantity.Distance, UnitSystem);

    public string SpeedUnit => Units.Label(Quantity.GroundSpeed, UnitSystem);

    public string ClimbUnit => Units.Label(Quantity.ClimbRate, UnitSystem);

    public string TemperatureUnit => Units.Label(Quantity.Temperature, UnitSystem);

    public void SetStation(double latitude, double longitude, double altitudeMeters)
    {
        if (latitude == _stationLatitude && longitude == _stationLongitude && altitudeMeters == _stationAltitudeMeters)
        {
            return;
        }

        _stationLatitude = latitude;
        _stationLongitude = longitude;
        _stationAltitudeMeters = altitudeMeters;
        OnPropertyChanged(nameof(StationLatitude));
        OnPropertyChanged(nameof(StationLongitude));
        OnPropertyChanged(nameof(StationAltitudeMeters));
        OnPropertyChanged(nameof(HasStation));
        BumpRevision();
    }

    /// <summary>Look angles from the station to a position, or null when no station is set.</summary>
    public LookAngles? LookAnglesTo(double latitude, double longitude, double altitudeMeters) =>
        HasStation
            ? GeoMath.GetLookAngles(
                _stationLatitude, _stationLongitude, _stationAltitudeMeters,
                latitude, longitude, altitudeMeters)
            : null;

    public string Format(Quantity quantity, double value, bool withUnit = true) =>
        Units.Format(quantity, value, UnitSystem, withUnit);

    partial void OnUnitSystemChanged(UnitSystem value) => _revision++;

    private void BumpRevision()
    {
        _revision++;
        OnPropertyChanged(nameof(Revision));
    }
}
