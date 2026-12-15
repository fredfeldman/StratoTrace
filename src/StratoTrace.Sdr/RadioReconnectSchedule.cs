namespace StratoTrace.Sdr;

/// <summary>
/// How long to wait before each try at reopening a radio whose stream died. Quick at first,
/// because most dropouts are a USB hiccup or a driver reset that is over in a second or two,
/// then settling at a steady interval so an unplugged radio is picked up again when it returns
/// without the app hammering the driver meanwhile.
/// </summary>
public static class RadioReconnectSchedule
{
    private static readonly TimeSpan[] Opening =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(20),
    ];

    /// <summary>The wait between tries once the quick ones are used up.</summary>
    public static TimeSpan Steady { get; } = TimeSpan.FromSeconds(30);

    /// <summary>The wait before try number <paramref name="attempt"/>, counted from 1.</summary>
    public static TimeSpan DelayBefore(int attempt)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        return attempt <= Opening.Length ? Opening[attempt - 1] : Steady;
    }
}
