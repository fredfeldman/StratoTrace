using StratoTrace.Dsp;

namespace StratoTrace.Dsp.Tests;

public class SondeWatchPlannerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    private static CarrierCandidate Signal(double mhz, double snr = 20, bool pair = true) => new()
    {
        FrequencyHz = mhz * 1e6,
        SnrDb = snr,
        ToneSpacingHz = pair ? 4_800 : null,
    };

    [Fact]
    public void SignalsAlreadyDecodedAreNotNew()
    {
        var planner = new SondeWatchPlanner();

        var fresh = planner.NewSignals(
            [Signal(402.500), Signal(403.0012), Signal(404.100)],
            decodingHz: [403.000e6],
            Start);

        Assert.Equal([402.500e6, 404.100e6], fresh.Select(s => s.FrequencyHz).Order());
    }

    [Fact]
    public void SondeLikeSignalsComeFirstThenStrongest()
    {
        var planner = new SondeWatchPlanner();

        var fresh = planner.NewSignals(
            [Signal(401.0, snr: 30, pair: false), Signal(402.0, snr: 10), Signal(403.0, snr: 25)],
            decodingHz: [],
            Start);

        Assert.Equal([403.0e6, 402.0e6, 401.0e6], fresh.Select(s => s.FrequencyHz));
    }

    [Fact]
    public void TwoReportsOfOneSignalGiveOneCandidate()
    {
        var planner = new SondeWatchPlanner();

        var fresh = planner.NewSignals([Signal(402.500, snr: 12), Signal(402.5021, snr: 18)], [], Start);

        Assert.Equal(402.5021e6, Assert.Single(fresh).FrequencyHz);
    }

    [Fact]
    public void AnUnrecognisedSignalIsLeftAloneForAWhile()
    {
        var planner = new SondeWatchPlanner();
        planner.Unrecognised(402.500e6, Start);

        Assert.Empty(planner.NewSignals([Signal(402.501)], [], Start.AddMinutes(4)));
        Assert.Single(planner.NewSignals([Signal(402.501)], [], Start.AddMinutes(5)));
    }

    [Fact]
    public void ARetiredSignalIsLeftAloneLonger()
    {
        var planner = new SondeWatchPlanner();
        planner.Retired(402.500e6, Start);

        Assert.Empty(planner.NewSignals([Signal(402.500)], [], Start.AddMinutes(9)));
        Assert.Single(planner.NewSignals([Signal(402.500)], [], Start.AddMinutes(10)));
    }

    [Fact]
    public void ResetForgetsHolds()
    {
        var planner = new SondeWatchPlanner();
        planner.Retired(402.500e6, Start);
        planner.Reset();

        Assert.Single(planner.NewSignals([Signal(402.500)], [], Start));
    }

    [Fact]
    public void ADecoderThatNeverDecodesIsRetired()
    {
        var planner = new SondeWatchPlanner();

        Assert.Null(planner.RetireReason(Start, lastFrameAt: null, Start.AddMinutes(2)));
        Assert.Equal("no frame decoded in 3 min", planner.RetireReason(Start, null, Start.AddMinutes(3)));
    }

    [Fact]
    public void ADecoderWhoseSondeFallsSilentIsRetired()
    {
        var planner = new SondeWatchPlanner();
        var lastFrame = Start.AddHours(2);

        Assert.Null(planner.RetireReason(Start, lastFrame, lastFrame.AddMinutes(14)));
        Assert.Equal("no frame for 15 min", planner.RetireReason(Start, lastFrame, lastFrame.AddMinutes(15)));
    }
}
