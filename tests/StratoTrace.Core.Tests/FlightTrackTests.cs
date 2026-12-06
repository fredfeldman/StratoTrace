using StratoTrace.Core;

namespace StratoTrace.Core.Tests;

public class FlightTrackTests
{
    private static SondeTelemetry Frame(
        double altitude,
        double climb,
        int secondsFromStart,
        double latitude = 52.0,
        double longitude = 13.0) => new()
        {
            Type = SondeType.Rs41,
            SerialNumber = "V1234567",
            FrameNumber = secondsFromStart,
            Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(secondsFromStart),
            Latitude = latitude,
            Longitude = longitude,
            AltitudeMeters = altitude,
            VerticalVelocity = climb,
        };

    private static FlightTrack Track() => new("V1234567", SondeType.Rs41);

    [Fact]
    public void FramesWithoutAPositionAreRejected()
    {
        var track = Track();

        var accepted = track.Add(Frame(1000, 5, 1) with { Latitude = 0, Longitude = 0 });

        Assert.False(accepted);
        Assert.Equal(0, track.PointCount);
    }

    [Fact]
    public void RepeatedOrOutOfOrderFramesAreRejected()
    {
        var track = Track();

        Assert.True(track.Add(Frame(1000, 5, 10)));
        Assert.False(track.Add(Frame(1010, 5, 10)));
        Assert.False(track.Add(Frame(990, 5, 9)));
        Assert.True(track.Add(Frame(1020, 5, 11)));

        Assert.Equal(2, track.PointCount);
    }

    [Fact]
    public void SustainedClimbIsReportedAsAscent()
    {
        var track = Track();

        for (var i = 1; i <= 5; i++)
        {
            track.Add(Frame(1000 + (i * 50), 5, i));
        }

        Assert.Equal(FlightPhase.Ascent, track.Phase);
        Assert.Null(track.BurstAltitudeMeters);
    }

    [Fact]
    public void ASingleNoisyFrameDoesNotTriggerBurst()
    {
        var track = Track();

        for (var i = 1; i <= 5; i++)
        {
            track.Add(Frame(1000 + (i * 50), 5, i));
        }

        // One spurious negative reading must not be mistaken for a burst.
        track.Add(Frame(1260, -6, 6));

        Assert.Equal(FlightPhase.Ascent, track.Phase);
        Assert.Null(track.BurstAltitudeMeters);
    }

    [Fact]
    public void SustainedDescentAfterAscentIsReportedAsBurstThenDescent()
    {
        var track = Track();
        var second = 0;

        for (var i = 1; i <= 5; i++)
        {
            track.Add(Frame(10_000 + (i * 100), 5, ++second));
        }

        var peak = track.MaxAltitudeMeters;

        // Burst is a transition, not a lasting state: it is reported once the descent is
        // confirmed, and the phase then becomes Descent while the burst altitude is retained.
        for (var i = 1; i <= 3; i++)
        {
            track.Add(Frame(10_500 - (i * 200), -12, ++second));
        }

        Assert.Equal(FlightPhase.Burst, track.Phase);
        Assert.Equal(peak, track.BurstAltitudeMeters);

        track.Add(Frame(9_700, -14, ++second));

        Assert.Equal(FlightPhase.Descent, track.Phase);
        Assert.Equal(peak, track.BurstAltitudeMeters);
    }

    [Fact]
    public void StoppingAfterDescentIsReportedAsLanded_EvenOnHighGround()
    {
        var track = Track();
        var second = 0;

        for (var i = 1; i <= 4; i++)
        {
            track.Add(Frame(20_000 + (i * 100), 5, ++second));
        }

        for (var i = 1; i <= 4; i++)
        {
            track.Add(Frame(20_400 - (i * 6_000), -8, ++second));
        }

        Assert.Equal(FlightPhase.Descent, track.Phase);

        // Down on a 1,200 m plateau: no vertical motion for several frames.
        for (var i = 0; i < 3; i++)
        {
            track.Add(Frame(1_200, 0.2, ++second));
        }

        Assert.Equal(FlightPhase.Landed, track.Phase);

        var prediction = new LandingPredictor().Predict(track);
        Assert.NotNull(prediction);
        Assert.Equal(TimeSpan.Zero, prediction!.TimeRemaining);
        Assert.Equal(0, prediction.DistanceFromCurrentMeters);
    }

    [Fact]
    public void StationaryOnTheLaunchPadIsNotLanded()
    {
        var track = Track();

        for (var i = 1; i <= 5; i++)
        {
            track.Add(Frame(150, 0, i));
        }

        Assert.Equal(FlightPhase.Unknown, track.Phase);
    }

    [Fact]
    public void FirstHeardWhileDescending_IsDescentWithUnknownBurstAltitude()
    {
        var track = Track();

        for (var i = 1; i <= 3; i++)
        {
            track.Add(Frame(12_000 - (i * 100), -15, i));
        }

        Assert.Equal(FlightPhase.Descent, track.Phase);
        Assert.Null(track.BurstAltitudeMeters);
    }

    [Fact]
    public void MaxAltitudeTracksThePeakNotTheLatestFrame()
    {
        var track = Track();

        track.Add(Frame(5_000, 5, 1));
        track.Add(Frame(30_000, 5, 2));
        track.Add(Frame(12_000, -20, 3));

        Assert.Equal(30_000, track.MaxAltitudeMeters);
    }

    [Fact]
    public void SnapshotReturnsAStableCopy()
    {
        var track = Track();
        track.Add(Frame(1000, 5, 1));

        var snapshot = track.Snapshot();
        track.Add(Frame(1050, 5, 2));

        Assert.Single(snapshot);
        Assert.Equal(2, track.PointCount);
    }

    [Fact]
    public void LatestExposesTheMostRecentFrame()
    {
        var track = Track();

        track.Add(Frame(1000, 5, 1));
        track.Add(Frame(2000, 6, 2));

        Assert.Equal(2000, track.Latest!.AltitudeMeters);
    }

    [Fact]
    public void FirstAndLastSeen_ComeFromTheFramesReceptionTimes()
    {
        // A flight reloaded from a log must keep the times it was really heard.
        var track = Track();
        var first = Frame(1000, 5, 1) with { ReceivedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero) };
        var last = Frame(1005, 5, 2) with { ReceivedAt = new DateTimeOffset(2026, 1, 2, 3, 4, 6, TimeSpan.Zero) };

        track.Add(first);
        track.Add(last);

        Assert.Equal(first.ReceivedAt, track.FirstSeen);
        Assert.Equal(last.ReceivedAt, track.LastSeen);
    }

    [Fact]
    public void AReplayedFlight_IsMarked_UntilALiveFrameArrives()
    {
        var track = Track();

        track.Add(Frame(1000, 5, 1) with { IsReplayed = true });
        Assert.True(track.IsReplay);

        track.Add(Frame(1005, 5, 2) with { IsReplayed = true });
        Assert.True(track.IsReplay);

        track.Add(Frame(1010, 5, 3));
        Assert.False(track.IsReplay);
    }
}

public class SondeTelemetryTests
{
    [Theory]
    [InlineData(52.0, 13.0, true)]
    [InlineData(0.0, 0.0, false)]
    [InlineData(91.0, 13.0, false)]
    [InlineData(52.0, 181.0, false)]
    [InlineData(-89.9, -179.9, true)]
    public void PositionValidityRejectsImpossibleAndNullIslandCoordinates(
        double latitude, double longitude, bool expected)
    {
        var telemetry = new SondeTelemetry
        {
            Type = SondeType.Rs41,
            SerialNumber = "V1",
            FrameNumber = 1,
            Timestamp = DateTimeOffset.UnixEpoch,
            Latitude = latitude,
            Longitude = longitude,
            AltitudeMeters = 1000,
        };

        Assert.Equal(expected, telemetry.HasValidPosition);
    }
}
