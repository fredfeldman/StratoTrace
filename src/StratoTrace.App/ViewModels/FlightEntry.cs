using System.Windows.Media;
using StratoTrace.Core;

namespace StratoTrace.App.ViewModels;

/// <summary>One flight in the map's list, with the colour its trace is drawn in.</summary>
public sealed class FlightEntry
{
    // Distinct on the OpenStreetMap palette; the first is the original single-track red.
    private static readonly Color[] Palette =
    [
        Color.FromRgb(220, 60, 30),
        Color.FromRgb(30, 100, 220),
        Color.FromRgb(150, 50, 200),
        Color.FromRgb(20, 140, 60),
        Color.FromRgb(235, 135, 0),
        Color.FromRgb(215, 30, 150),
        Color.FromRgb(0, 150, 160),
        Color.FromRgb(140, 80, 20),
        Color.FromRgb(25, 40, 120),
        Color.FromRgb(120, 130, 0),
    ];

    public FlightEntry(FlightTrack track, int colorIndex, bool isSaved)
    {
        Track = track;
        Color = Palette[colorIndex % Palette.Length];
        Swatch = new SolidColorBrush(Color);
        Swatch.Freeze();
        IsSaved = isSaved;
    }

    public FlightTrack Track { get; }

    public Color Color { get; }

    public SolidColorBrush Swatch { get; }

    /// <summary>Reloaded from an earlier session's log rather than heard in this one.</summary>
    public bool IsSaved { get; }

    public string Label => Track.IsReplay
        ? $"{Track.SerialNumber}  (replay, not saved)"
        : $"{Track.SerialNumber}  {Track.FirstSeen.LocalDateTime:yyyy-MM-dd HH:mm}";
}
