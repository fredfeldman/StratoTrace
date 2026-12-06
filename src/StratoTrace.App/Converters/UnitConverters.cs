using System.Globalization;
using System.Windows.Data;
using StratoTrace.App.Services;
using StratoTrace.Core;

namespace StratoTrace.App.Converters;

/// <summary>
/// Formats an SI value in the user's units. Bind it as a MultiBinding of the value and
/// <see cref="DisplayPreferences.Revision"/>, so it re-formats when the units change. The
/// parameter names the <see cref="Quantity"/>; add ":bare" to leave the unit off (grid cells,
/// whose headers carry it).
/// </summary>
public sealed class UnitValueConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var (name, bare) = ParseParameter(parameter as string);
        if (values.Length == 0 || ToDouble(values[0]) is not { } value
            || !Enum.TryParse<Quantity>(name, ignoreCase: true, out var quantity))
        {
            return "—";
        }

        return DisplayPreferences.Current.Format(quantity, value, withUnit: !bare);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    internal static (string Name, bool Bare) ParseParameter(string? parameter)
    {
        var text = parameter ?? string.Empty;
        var colon = text.IndexOf(':');
        return colon < 0
            ? (text, false)
            : (text[..colon], text[(colon + 1)..].Equals("bare", StringComparison.OrdinalIgnoreCase));
    }

    internal static double? ToDouble(object? value) => value switch
    {
        double d when double.IsFinite(d) => d,
        float f when float.IsFinite(f) => f,
        int i => i,
        long l => l,
        _ => null,
    };
}

/// <summary>
/// Azimuth, elevation and distance from the receiving station to a position. Bind as a
/// MultiBinding of latitude, longitude, altitude (m) and <see cref="DisplayPreferences.Revision"/>.
/// Parameter: "az", "el", "dist" (ground distance, no unit), "azel", "distance" (ground and slant,
/// with units), or empty for all three on one line.
/// </summary>
public sealed class LookAnglesConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 3
            || UnitValueConverter.ToDouble(values[0]) is not { } latitude
            || UnitValueConverter.ToDouble(values[1]) is not { } longitude
            || (latitude == 0 && longitude == 0))
        {
            return "—";
        }

        var altitude = UnitValueConverter.ToDouble(values[2]) ?? 0;
        var preferences = DisplayPreferences.Current;
        if (preferences.LookAnglesTo(latitude, longitude, altitude) is not { } look)
        {
            return (parameter as string) is null or "" or "azel" ? "Set the station position in Settings" : "—";
        }

        var azimuth = look.AzimuthDegrees.ToString("F0", culture) + "°";
        var elevation = look.ElevationDegrees.ToString("F1", culture) + "°";

        return (parameter as string)?.ToLowerInvariant() switch
        {
            "az" => azimuth,
            "el" => elevation,
            "dist" => preferences.Format(Quantity.Distance, look.GroundDistanceMeters, withUnit: false),
            "azel" => $"{azimuth} / {elevation}",
            "distance" => $"{preferences.Format(Quantity.Distance, look.GroundDistanceMeters)} " +
                          $"(slant {preferences.Format(Quantity.Distance, look.SlantRangeMeters)})",
            _ => $"Az {azimuth}  El {elevation}  {preferences.Format(Quantity.Distance, look.GroundDistanceMeters)}",
        };
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
