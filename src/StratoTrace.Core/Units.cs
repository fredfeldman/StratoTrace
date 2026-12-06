using System.Globalization;

namespace StratoTrace.Core;

public enum UnitSystem
{
    Metric,
    Imperial,
}

/// <summary>A measurement the app displays, each held internally in SI units.</summary>
public enum Quantity
{
    /// <summary>Held in metres; shown as m or ft.</summary>
    Altitude,

    /// <summary>Held in metres; shown as km or mi (m or ft when close).</summary>
    Distance,

    /// <summary>Held in m/s; shown as km/h or mph.</summary>
    GroundSpeed,

    /// <summary>Held in m/s; shown as m/s or ft/min, the units balloon trackers and pilots use.</summary>
    ClimbRate,

    /// <summary>Held in °C; shown as °C or °F.</summary>
    Temperature,
}

/// <summary>Converts and formats measurements for display in the user's unit system.</summary>
public static class Units
{
    public const double FeetPerMeter = 3.280839895;
    public const double MetersPerMile = 1609.344;

    /// <summary>Below this a distance is shown in m or ft rather than km or mi.</summary>
    private const double ShortDistanceMeters = 1000;

    /// <summary>Converts an SI value to the display unit for <paramref name="system"/>.</summary>
    public static double Convert(Quantity quantity, double value, UnitSystem system) => (quantity, system) switch
    {
        (_, UnitSystem.Metric) => quantity switch
        {
            Quantity.Distance => value / 1000,
            Quantity.GroundSpeed => value * 3.6,
            _ => value,
        },
        (Quantity.Altitude, _) => value * FeetPerMeter,
        (Quantity.Distance, _) => value / MetersPerMile,
        (Quantity.GroundSpeed, _) => value * 3600 / MetersPerMile,
        (Quantity.ClimbRate, _) => value * FeetPerMeter * 60,
        (Quantity.Temperature, _) => (value * 9 / 5) + 32,
        _ => value,
    };

    /// <summary>Unit label, e.g. for a column header.</summary>
    public static string Label(Quantity quantity, UnitSystem system) => (quantity, system) switch
    {
        (Quantity.Altitude, UnitSystem.Metric) => "m",
        (Quantity.Altitude, _) => "ft",
        (Quantity.Distance, UnitSystem.Metric) => "km",
        (Quantity.Distance, _) => "mi",
        (Quantity.GroundSpeed, UnitSystem.Metric) => "km/h",
        (Quantity.GroundSpeed, _) => "mph",
        (Quantity.ClimbRate, UnitSystem.Metric) => "m/s",
        (Quantity.ClimbRate, _) => "ft/min",
        (Quantity.Temperature, UnitSystem.Metric) => "°C",
        (Quantity.Temperature, _) => "°F",
        _ => string.Empty,
    };

    /// <summary>
    /// Formats an SI value in the display unit. With <paramref name="withUnit"/> false the number
    /// alone is returned, for grids whose header carries the unit; distances then always stay in
    /// km or mi so the header holds.
    /// </summary>
    public static string Format(Quantity quantity, double value, UnitSystem system, bool withUnit = true)
    {
        var culture = CultureInfo.CurrentCulture;

        if (quantity == Quantity.Distance && withUnit && Math.Abs(value) < ShortDistanceMeters)
        {
            return system == UnitSystem.Metric
                ? $"{value.ToString("N0", culture)} m"
                : $"{(value * FeetPerMeter).ToString("N0", culture)} ft";
        }

        var converted = Convert(quantity, value, system);
        var number = quantity switch
        {
            Quantity.Altitude => converted.ToString("N0", culture),
            Quantity.Distance => converted.ToString("N1", culture),
            Quantity.GroundSpeed => converted.ToString("N0", culture),

            // ft/min values run to the thousands; m/s needs a decimal place.
            Quantity.ClimbRate when system == UnitSystem.Imperial => converted.ToString("+#,0;-#,0;0", culture),
            Quantity.ClimbRate => converted.ToString("+0.0;-0.0;0.0", culture),
            Quantity.Temperature => converted.ToString("F1", culture),
            _ => converted.ToString(culture),
        };

        if (!withUnit)
        {
            return number;
        }

        var label = Label(quantity, system);
        return quantity == Quantity.Temperature ? number + label : $"{number} {label}";
    }
}
