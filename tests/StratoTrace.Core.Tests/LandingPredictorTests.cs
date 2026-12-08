using StratoTrace.Core;

namespace StratoTrace.Core.Tests;

public class GeoMathTests
{
    [Fact]
    public void DensityRatioMatchesTheStandardAtmosphere()
    {
        Assert.Equal(1.0, GeoMath.DensityRatio(0), 3);

        // Published ISA density ratios (sigma) at these altitudes.
        Assert.Equal(0.8217, GeoMath.DensityRatio(2_000), 3);
        Assert.Equal(0.7812, GeoMath.DensityRatio(2_500), 3);
        Assert.Equal(0.3369, GeoMath.DensityRatio(10_000), 3);
        Assert.Equal(0.2971, GeoMath.DensityRatio(11_000), 3);

        // Density keeps falling above the tropopause.
        Assert.True(GeoMath.DensityRatio(20_000) < GeoMath.DensityRatio(11_000));
        Assert.True(GeoMath.DensityRatio(30_000) < GeoMath.DensityRatio(20_000));
    }

    [Fact]
    public void OffsetAndDistanceAreConsistent()
    {
        var (latitude, longitude) = GeoMath.Offset(52.0, 13.0, eastMeters: 10_000, northMeters: 0);

        var distance = GeoMath.DistanceMeters(52.0, 13.0, latitude, longitude);

        Assert.InRange(distance, 9_950, 10_050);
        Assert.Equal(52.0, latitude, 4);
        Assert.True(longitude > 13.0, "moving east must increase longitude");
    }

    [Fact]
    public void OffsetMetersRoundTrips()
    {
        var (east, north) = GeoMath.OffsetMeters(52.0, 13.0, 52.05, 13.05);
        var (latitude, longitude) = GeoMath.Offset(52.0, 13.0, east, north);

        Assert.Equal(52.05, latitude, 4);
        Assert.Equal(13.05, longitude, 4);
    }

    [Theory]
    [InlineData(0, 1, 0)]      // due north
    [InlineData(1, 0, 90)]     // due east
    [InlineData(0, -1, 180)]   // due south
    [InlineData(-1, 0, 270)]   // due west
    public void BearingFollowsCompassConvention(double eastKm, double northKm, double expected)
    {
        var (latitude, longitude) = GeoMath.Offset(52.0, 13.0, eastKm * 1000, northKm * 1000);

        var bearing = GeoMath.BearingDegrees(52.0, 13.0, latitude, longitude);

        Assert.Equal(expected, bearing, 0);
    }

    [Fact]
    public void OffsetWrapsLongitudeAcrossTheAntimeridian()
    {
        // 20 km east of 179.9 E at the equator is about 0.08 degrees past the antimeridian.
        var (latitude, longitude) = GeoMath.Offset(0, 179.9, eastMeters: 20_000, northMeters: 0);

        Assert.Equal(0, latitude, 6);
        Assert.InRange(longitude, -180, 180);
        Assert.Equal(-179.92, longitude, 2);

        // And westward from just west of it.
        var (_, west) = GeoMath.Offset(0, -179.9, eastMeters: -20_000, northMeters: 0);
        Assert.Equal(179.92, west, 2);
    }

    [Theory]
    [InlineData(180, -180)]
    [InlineData(-180, -180)]
    [InlineData(190, -170)]
    [InlineData(-190, 170)]
    [InlineData(540, -180)]
    [InlineData(13, 13)]
    public void LongitudeIsNormalisedToTheStandardRange(double input, double expected) =>
        Assert.Equal(expected, GeoMath.NormalizeLongitude(input), 9);

    [Fact]
    public void OffsetMetersAcrossTheAntimeridianIsTheShortWayRound()
    {
        var (east, north) = GeoMath.OffsetMeters(0, 179.95, 0, -179.95);

        // 0.1 degree of longitude at the equator, eastwards, not ~40,000 km westwards.
        Assert.InRange(east, 11_000, 11_300);
        Assert.Equal(0, north, 3);

        var (back, _) = GeoMath.OffsetMeters(0, -179.95, 0, 179.95);
        Assert.InRange(back, -11_300, -11_000);
    }

    [Fact]
    public void DistanceAndBearingAcrossTheAntimeridian()
    {
        var distance = GeoMath.DistanceMeters(10, 179.95, 10, -179.95);
        Assert.InRange(distance, 10_800, 11_200);

        Assert.Equal(90, GeoMath.BearingDegrees(10, 179.95, 10, -179.95), 0);
        Assert.Equal(270, GeoMath.BearingDegrees(10, -179.95, 10, 179.95), 0);
    }

    [Fact]
    public void DistanceIsNeverNaNEvenForAntipodalPoints()
    {
        var distance = GeoMath.DistanceMeters(0, 0, 0, 180);

        Assert.False(double.IsNaN(distance));
        Assert.Equal(Math.PI * GeoMath.EarthRadiusMeters, distance, 0);

        Assert.False(double.IsNaN(GeoMath.DistanceMeters(89.9999999, 0, -89.9999999, 180)));
    }

    [Fact]
    public void WindMeasuredAcrossTheAntimeridianIsNotAbsurd()
    {
        var start = DateTimeOffset.UnixEpoch;
        var points = new List<TrackPoint>();
        double latitude = -45, longitude = 179.997, altitude = 1_000;

        // 10 m/s east for a minute, crossing 180 degrees part-way.
        for (var t = 0; t < 60; t++)
        {
            points.Add(new TrackPoint(latitude, longitude, altitude, 5, start.AddSeconds(t)));
            (latitude, longitude) = GeoMath.Offset(latitude, longitude, 10, 0);
            altitude += 5;
        }

        Assert.True(points[^1].Longitude < 0, "the test track must actually cross the antimeridian");

        var sample = WindProfile.FromTrack(points).At(1_100);

        Assert.Equal(10, sample.EastMs, 1);
        Assert.Equal(0, sample.NorthMs, 1);
    }
}

public class WindProfileTests
{
    private static List<TrackPoint> BuildAscent(
        double eastMs, double northMs, double climbMs = 5, int seconds = 600)
    {
        var points = new List<TrackPoint>();
        double latitude = 52.0, longitude = 13.0, altitude = 0;
        var start = DateTimeOffset.UnixEpoch;

        for (var t = 0; t < seconds; t++)
        {
            points.Add(new TrackPoint(latitude, longitude, altitude, climbMs, start.AddSeconds(t)));

            (latitude, longitude) = GeoMath.Offset(latitude, longitude, eastMs, northMs);
            altitude += climbMs;
        }

        return points;
    }

    [Fact]
    public void ConstantWindIsRecoveredFromTheTrack()
    {
        var points = BuildAscent(eastMs: 12, northMs: -5);

        var profile = WindProfile.FromTrack(points);

        Assert.False(profile.IsEmpty);

        var sample = profile.At(1_000);
        Assert.Equal(12, sample.EastMs, 1);
        Assert.Equal(-5, sample.NorthMs, 1);
        Assert.Equal(13.0, sample.SpeedMs, 1);
    }

    [Fact]
    public void WindIsClampedOutsideTheMeasuredAltitudeRange()
    {
        var points = BuildAscent(eastMs: 10, northMs: 0, seconds: 200);

        var profile = WindProfile.FromTrack(points);

        // Far above and below anything measured, the nearest sample is used.
        Assert.Equal(10, profile.At(-5_000).EastMs, 1);
        Assert.Equal(10, profile.At(50_000).EastMs, 1);
    }

    [Fact]
    public void EmptyTrackGivesCalmWindRatherThanThrowing()
    {
        var profile = WindProfile.FromTrack([]);

        Assert.True(profile.IsEmpty);
        Assert.Equal(0, profile.At(10_000).SpeedMs);
    }

    [Fact]
    public void LargeTimeGapsAreIgnored()
    {
        var start = DateTimeOffset.UnixEpoch;
        var points = new List<TrackPoint>
        {
            new(52.0, 13.0, 1_000, 5, start),

            // A five minute gap would imply an absurd wind if it were used.
            new(52.5, 13.5, 1_100, 5, start.AddMinutes(5)),
        };

        var profile = WindProfile.FromTrack(points);

        Assert.True(profile.IsEmpty);
    }

    [Theory]
    [InlineData(0, 10, 0)]     // blowing north
    [InlineData(10, 0, 90)]    // blowing east
    [InlineData(0, -10, 180)]  // blowing south
    [InlineData(-10, 0, 270)]  // blowing west
    public void BearingIsTheDirectionTheWindBlowsTowards(double east, double north, double expected)
    {
        var sample = new WindSample(5_000, east, north);

        Assert.Equal(expected, sample.BearingDegrees, 0);
    }
}

public class LandingPredictorTests
{
    private static FlightTrack BuildFlight(
        double windEastMs,
        double windNorthMs,
        double peakAltitude,
        bool descending,
        double descentRateMs = 20)
    {
        var track = new FlightTrack("V1234567", SondeType.Rs41);
        double latitude = 52.0, longitude = 13.0, altitude = 0;
        var start = DateTimeOffset.UnixEpoch;
        var second = 0;

        void Add(double climb)
        {
            track.Add(new SondeTelemetry
            {
                Type = SondeType.Rs41,
                SerialNumber = "V1234567",
                FrameNumber = second,
                Timestamp = start.AddSeconds(second),
                Latitude = latitude,
                Longitude = longitude,
                AltitudeMeters = altitude,
                VerticalVelocity = climb,
            });

            (latitude, longitude) = GeoMath.Offset(latitude, longitude, windEastMs, windNorthMs);
            altitude += climb;
            second++;
        }

        while (altitude < peakAltitude)
        {
            Add(5);
        }

        if (descending)
        {
            for (var i = 0; i < 10; i++)
            {
                Add(-descentRateMs);
            }
        }

        return track;
    }

    [Fact]
    public void DescentRateIncreasesWithAltitudeAsAirThins()
    {
        const double seaLevel = 5.5;

        var atSeaLevel = LandingPredictor.DescentRateAt(0, seaLevel);
        var atTenKm = LandingPredictor.DescentRateAt(10_000, seaLevel);
        var atThirtyKm = LandingPredictor.DescentRateAt(30_000, seaLevel);

        Assert.Equal(seaLevel, atSeaLevel, 2);
        Assert.True(atTenKm > atSeaLevel);
        Assert.True(atThirtyKm > atTenKm);

        // Near 30 km a parachute falls several times faster than at the surface.
        Assert.InRange(atThirtyKm / atSeaLevel, 3, 10);
    }

    [Fact]
    public void ObservedDescentRateConvertsBackToItsSeaLevelEquivalent()
    {
        const double seaLevel = 5.5;
        var observedAt20Km = LandingPredictor.DescentRateAt(20_000, seaLevel);

        var recovered = LandingPredictor.SeaLevelRateFromObserved(-observedAt20Km, 20_000);

        Assert.Equal(seaLevel, recovered, 3);
    }

    [Fact]
    public void PredictionNeedsAtLeastTwoPoints()
    {
        var track = new FlightTrack("V1", SondeType.Rs41);

        Assert.Null(new LandingPredictor().Predict(track));
    }

    [Fact]
    public void AFewSecondsOfFlightAreNotEnoughToPredict()
    {
        // Five frames a second apart: a climb rate and wind from these would swing wildly.
        var track = new FlightTrack("V1", SondeType.Rs41);
        for (var second = 0; second < 5; second++)
        {
            track.Add(new SondeTelemetry
            {
                Type = SondeType.Rs41,
                SerialNumber = "V1",
                FrameNumber = second,
                Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(second),
                Latitude = 52.0,
                Longitude = 13.0 + second * 0.0001,
                AltitudeMeters = 1_000 + second * 5,
                VerticalVelocity = 5,
            });
        }

        Assert.Null(new LandingPredictor().Predict(track));
    }

    [Fact]
    public void ADescendingSondeIsPredictedDownwind()
    {
        // Wind blowing due east.
        var track = BuildFlight(windEastMs: 15, windNorthMs: 0, peakAltitude: 20_000, descending: true);

        var prediction = new LandingPredictor().Predict(track);

        Assert.NotNull(prediction);
        Assert.True(prediction.IsDescending);

        // It must land east of where it currently is.
        Assert.Equal(90, prediction.BearingFromCurrentDegrees, 0);
        Assert.True(
            prediction.DistanceFromCurrentMeters > 1_000,
            $"expected meaningful drift, got {prediction.DistanceFromCurrentMeters:N0} m");
    }

    [Fact]
    public void PredictedPathEndsAtGroundLevel()
    {
        var track = BuildFlight(10, 0, 20_000, descending: true);

        var options = new LandingPredictorOptions { GroundAltitudeMeters = 150 };
        var prediction = new LandingPredictor(options).Predict(track);

        Assert.NotNull(prediction);
        Assert.Equal(150, prediction.Path[^1].AltitudeMeters, 0);
        Assert.True(prediction.TimeRemaining > TimeSpan.Zero);
    }

    [Fact]
    public void AnAscendingSondeIsFlaggedAsNotYetDescending()
    {
        var track = BuildFlight(10, 0, 8_000, descending: false);

        var prediction = new LandingPredictor().Predict(track);

        Assert.NotNull(prediction);
        Assert.False(prediction.IsDescending);
    }

    [Fact]
    public void StrongerWindPushesTheLandingPointFurther()
    {
        var light = new LandingPredictor().Predict(BuildFlight(5, 0, 20_000, descending: true));
        var strong = new LandingPredictor().Predict(BuildFlight(25, 0, 20_000, descending: true));

        Assert.NotNull(light);
        Assert.NotNull(strong);
        Assert.True(
            strong.DistanceFromCurrentMeters > light.DistanceFromCurrentMeters,
            "stronger wind must produce a longer drift");
    }

    [Fact]
    public void HigherBurstMeansLongerDescent()
    {
        var low = new LandingPredictor().Predict(BuildFlight(10, 0, 12_000, descending: true));
        var high = new LandingPredictor().Predict(BuildFlight(10, 0, 28_000, descending: true));

        Assert.NotNull(low);
        Assert.NotNull(high);
        Assert.True(high.TimeRemaining > low.TimeRemaining);
    }

    [Fact]
    public void BeforeBurstThePredictionClimbsToTheBurstAltitudeFirst()
    {
        // Climbing at 5 m/s through a steady 10 m/s easterly, currently near 8 km.
        var track = BuildFlight(10, 0, 8_000, descending: false);
        var current = track.Snapshot()[^1];

        var options = new LandingPredictorOptions { AssumedBurstAltitudeMeters = 30_000 };
        var prediction = new LandingPredictor(options).Predict(track);

        Assert.NotNull(prediction);
        Assert.False(prediction.IsDescending);

        // The path starts where the sonde is now, rises to the assumed burst, then comes down.
        Assert.Equal(current.AltitudeMeters, prediction.Path[0].AltitudeMeters, 0);
        var peak = prediction.Path.MaxBy(point => point.AltitudeMeters);
        Assert.Equal(30_000, peak.AltitudeMeters, 0);
        Assert.True(peak.Timestamp > current.Timestamp);

        // The remaining 22 km of ascent at the observed 5 m/s takes 4,400 s, drifting ~44 km in
        // that time alone; a prediction that skipped the climb would land far short of this.
        var ascentSeconds = (30_000 - current.AltitudeMeters) / 5.0;
        Assert.Equal(ascentSeconds, (peak.Timestamp - current.Timestamp).TotalSeconds, 0);
        Assert.True(prediction.TimeRemaining.TotalSeconds > ascentSeconds);
        Assert.True(
            prediction.DistanceFromCurrentMeters > ascentSeconds * 10,
            $"expected the ascent drift to be included, got {prediction.DistanceFromCurrentMeters:N0} m");
        Assert.Equal(90, prediction.BearingFromCurrentDegrees, 0);
    }

    [Fact]
    public void TheFinalStepIsInterpolatedToGroundLevel()
    {
        var track = BuildFlight(10, 0, 20_000, descending: true);

        var coarse = new LandingPredictor(new LandingPredictorOptions { StepSeconds = 60 }).Predict(track);

        Assert.NotNull(coarse);

        var last = coarse.Path[^1];
        var previous = coarse.Path[^2];
        Assert.Equal(0, last.AltitudeMeters, 6);
        Assert.True(previous.AltitudeMeters > 0);

        // The last step lasts only as long as it takes to fall the remaining height at the
        // current rate, rather than a whole 60 s step that would overshoot the ground and carry
        // the landing point up to 600 m further downwind.
        var lastStepSeconds = (last.Timestamp - previous.Timestamp).TotalSeconds;
        var expectedSeconds = previous.AltitudeMeters / -last.VerticalVelocity;
        Assert.Equal(expectedSeconds, lastStepSeconds, 2);
        Assert.True(lastStepSeconds < 60);

        var lastStepDrift = GeoMath.DistanceMeters(
            previous.Latitude, previous.Longitude, last.Latitude, last.Longitude);
        Assert.InRange(lastStepDrift, (10 * lastStepSeconds * 0.98) - 1, (10 * lastStepSeconds * 1.02) + 1);
        Assert.Equal(last.Timestamp, coarse.EstimatedLandingTime);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(double.NaN)]
    public void NonPositiveStepIsRejected(double step) =>
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new LandingPredictor(new LandingPredictorOptions { StepSeconds = step }));
}
