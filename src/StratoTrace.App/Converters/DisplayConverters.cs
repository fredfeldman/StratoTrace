using System.Globalization;
using System.Windows.Data;

namespace StratoTrace.App.Converters;

/// <summary>Shows a sample rate in hertz as, for example, "2.048 MS/s".</summary>
public sealed class SampleRateConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double hertz
            ? hertz >= 1e6
                ? string.Format(culture, "{0:0.###} MS/s", hertz / 1e6)
                : string.Format(culture, "{0:0.#} kS/s", hertz / 1e3)
            : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>
/// Shows a timestamp in the PC's own time zone. Times are stored in UTC; on screen they are
/// always local, so they match the clock. The parameter is the format, "T" when none is given.
/// </summary>
public sealed class LocalTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var format = parameter as string ?? "T";
        return value switch
        {
            DateTimeOffset time when time != default => time.ToLocalTime().ToString(format, culture),
            DateTime time when time != default => (time.Kind == DateTimeKind.Utc ? time.ToLocalTime() : time).ToString(format, culture),
            _ => string.Empty,
        };
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
