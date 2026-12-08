namespace StratoTrace.Core;

public sealed record LandingPrediction
{
    public required double Latitude { get; init; }

    public required double Longitude { get; init; }

    public required DateTimeOffset EstimatedLandingTime { get; init; }

    public required TimeSpan TimeRemaining { get; init; }

    /// <summary>Straight-line distance from the sonde's current position, in metres.</summary>
    public required double DistanceFromCurrentMeters { get; init; }

    public required double BearingFromCurrentDegrees { get; init; }

    /// <summary>The simulated descent path, for drawing on a map.</summary>
    public required IReadOnlyList<TrackPoint> Path { get; init; }

    /// <summary>False when the balloon has not burst, so the descent is still hypothetical.</summary>
    public required bool IsDescending { get; init; }
}

public sealed record LandingPredictorOptions
{
    /// <summary>
    /// Descent rate at sea level in m/s. Used only until the sonde's own descent is observed,
    /// after which the rate is derived from measurement.
    /// </summary>
    public double SeaLevelDescentRateMs { get; init; } = 5.5;

    /// <summary>Ground elevation to land on, in metres.</summary>
    public double GroundAltitudeMeters { get; init; }

    /// <summary>Integration step. Smaller is more accurate but slower.</summary>
    public double StepSeconds { get; init; } = 5;

    /// <summary>
    /// Assumed burst altitude when predicting before the balloon has burst. The prediction
    /// continues the ascent up to this altitude before starting the descent.
    /// </summary>
    public double AssumedBurstAltitudeMeters { get; init; } = 32_000;

    /// <summary>
    /// Ascent rate in m/s used for the remaining climb when the sonde's own climb rate cannot be
    /// measured from the track.
    /// </summary>
    public double DefaultAscentRateMs { get; init; } = 5;

    public double AltitudeBandMeters { get; init; } = 500;

    /// <summary>
    /// Fewest positions to predict from. Two would do arithmetically, but a climb rate and a
    /// wind estimate from a few seconds of flight swing wildly from one frame to the next.
    /// </summary>
    public int MinimumPoints { get; init; } = 10;

    /// <summary>Shortest stretch of flight, in seconds, to predict from.</summary>
    public double MinimumTrackSeconds { get; init; } = 30;
}

/// <summary>
/// Predicts where a sonde will land by integrating its descent through the wind profile the
/// balloon itself measured on the way up. This needs no external forecast, which matters when
/// chasing in the field without connectivity.
/// </summary>
public sealed class LandingPredictor
{
    // Bound the integration so a pathological rate cannot spin forever. A full ascent and descent
    // takes roughly three hours, so this leaves plenty of headroom.
    private const double MaxSimulatedSeconds = 12 * 60 * 60;

    // Climb rate is averaged over this much of the most recent track.
    private const double AscentRateWindowSeconds = 120;

    private readonly LandingPredictorOptions _options;

    public LandingPredictor(LandingPredictorOptions? options = null)
    {
        _options = options ?? new LandingPredictorOptions();

        if (!double.IsFinite(_options.StepSeconds) || _options.StepSeconds <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), _options.StepSeconds, "StepSeconds must be a positive, finite number.");
        }

        if (!double.IsFinite(_options.DefaultAscentRateMs) || _options.DefaultAscentRateMs <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), _options.DefaultAscentRateMs, "DefaultAscentRateMs must be a positive, finite number.");
        }

        if (!double.IsFinite(_options.SeaLevelDescentRateMs) || _options.SeaLevelDescentRateMs <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), _options.SeaLevelDescentRateMs, "SeaLevelDescentRateMs must be a positive, finite number.");
        }
    }

    public LandingPredictorOptions Options => _options;

    /// <summary>
    /// Descent rate under a parachute grows with altitude as air thins, following
    /// v(h) = v_sea_level / sqrt(density_ratio(h)).
    /// </summary>
    public static double DescentRateAt(double altitudeMeters, double seaLevelRateMs) =>
        seaLevelRateMs / Math.Sqrt(GeoMath.DensityRatio(altitudeMeters));

    /// <summary>Converts an observed descent rate at altitude back to its sea-level equivalent.</summary>
    public static double SeaLevelRateFromObserved(double observedRateMs, double altitudeMeters) =>
        Math.Abs(observedRateMs) * Math.Sqrt(GeoMath.DensityRatio(altitudeMeters));

    public LandingPrediction? Predict(FlightTrack track)
    {
        ArgumentNullException.ThrowIfNull(track);

        var points = track.Snapshot();
        if (points.Count < 2 || track.Latest is null)
        {
            return null;
        }

        var current = points[^1];

        // Already down: the landing point is where it is, not another simulated descent from
        // the assumed burst altitude.
        if (track.Phase == FlightPhase.Landed)
        {
            return new LandingPrediction
            {
                Latitude = current.Latitude,
                Longitude = current.Longitude,
                EstimatedLandingTime = current.Timestamp,
                TimeRemaining = TimeSpan.Zero,
                DistanceFromCurrentMeters = 0,
                BearingFromCurrentDegrees = 0,
                Path = [current],
                IsDescending = true,
            };
        }

        if (points.Count < _options.MinimumPoints
            || (current.Timestamp - points[0].Timestamp).TotalSeconds < _options.MinimumTrackSeconds)
        {
            return null;
        }

        // A track still in Unknown but clearly coming down (first heard during the descent, before
        // the phase is confirmed) is treated as descending rather than sent back up to burst.
        var isDescending = track.Phase is FlightPhase.Burst or FlightPhase.Descent ||
                           (track.Phase == FlightPhase.Unknown && current.VerticalVelocity < -1);

        // Prefer the sonde's measured descent rate; fall back to a typical value while ascending.
        var seaLevelRate = isDescending && Math.Abs(current.VerticalVelocity) > 0.5
            ? SeaLevelRateFromObserved(current.VerticalVelocity, current.AltitudeMeters)
            : _options.SeaLevelDescentRateMs;

        var wind = WindProfile.FromTrack(points, _options.AltitudeBandMeters);

        var latitude = current.Latitude;
        var longitude = current.Longitude;
        var altitude = current.AltitudeMeters;
        var elapsed = 0.0;
        var step = _options.StepSeconds;

        var path = new List<TrackPoint> { current };

        void Advance(double seconds, double newAltitude, double verticalVelocity)
        {
            var sample = wind.At(altitude);
            (latitude, longitude) = GeoMath.Offset(
                latitude,
                longitude,
                sample.EastMs * seconds,
                sample.NorthMs * seconds);

            altitude = newAltitude;
            elapsed += seconds;

            path.Add(new TrackPoint(
                latitude,
                longitude,
                altitude,
                verticalVelocity,
                current.Timestamp.AddSeconds(elapsed)));
        }

        // Before burst, the balloon keeps climbing (and drifting) up to the expected burst
        // altitude; the descent starts from there, not from wherever the sonde is now.
        if (!isDescending)
        {
            var burstAltitude = _options.AssumedBurstAltitudeMeters;
            var ascentRate = EstimateAscentRate(points);

            while (altitude < burstAltitude && elapsed < MaxSimulatedSeconds)
            {
                var climb = ascentRate * step;
                if (altitude + climb >= burstAltitude)
                {
                    // Partial final step, so the burst happens exactly at the assumed altitude.
                    Advance((burstAltitude - altitude) / ascentRate, burstAltitude, ascentRate);
                    break;
                }

                Advance(step, altitude + climb, ascentRate);
            }
        }

        var ground = _options.GroundAltitudeMeters;

        while (altitude > ground && elapsed < MaxSimulatedSeconds)
        {
            var rate = DescentRateAt(altitude, seaLevelRate);
            var drop = rate * step;

            if (altitude - drop <= ground)
            {
                // Interpolate the final step so the sonde lands at ground level, at the time and
                // place it actually reaches it, rather than overshooting by up to a whole step.
                Advance((altitude - ground) / rate, ground, -rate);
                break;
            }

            Advance(step, altitude - drop, -rate);
        }

        return new LandingPrediction
        {
            Latitude = latitude,
            Longitude = longitude,
            EstimatedLandingTime = current.Timestamp.AddSeconds(elapsed),
            TimeRemaining = TimeSpan.FromSeconds(elapsed),
            DistanceFromCurrentMeters = GeoMath.DistanceMeters(
                current.Latitude, current.Longitude, latitude, longitude),
            BearingFromCurrentDegrees = GeoMath.BearingDegrees(
                current.Latitude, current.Longitude, latitude, longitude),
            Path = path,
            IsDescending = isDescending,
        };
    }

    /// <summary>
    /// Climb rate measured over the most recent part of the track, falling back to the reported
    /// vertical velocity and then to <see cref="LandingPredictorOptions.DefaultAscentRateMs"/>.
    /// </summary>
    private double EstimateAscentRate(IReadOnlyList<TrackPoint> points)
    {
        var latest = points[^1];

        var first = latest;
        for (var i = points.Count - 2; i >= 0; i--)
        {
            if ((latest.Timestamp - points[i].Timestamp).TotalSeconds > AscentRateWindowSeconds)
            {
                break;
            }

            first = points[i];
        }

        var seconds = (latest.Timestamp - first.Timestamp).TotalSeconds;
        if (seconds > 0)
        {
            var measured = (latest.AltitudeMeters - first.AltitudeMeters) / seconds;
            if (measured > 0.5 && double.IsFinite(measured))
            {
                return measured;
            }
        }

        return latest.VerticalVelocity > 0.5 && double.IsFinite(latest.VerticalVelocity)
            ? latest.VerticalVelocity
            : _options.DefaultAscentRateMs;
    }
}
