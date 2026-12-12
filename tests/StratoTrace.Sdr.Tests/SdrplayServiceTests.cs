namespace StratoTrace.Sdr.Tests;

public class SdrplayServiceTests
{
    [Theory]
    [InlineData("sdrplay", true)]
    [InlineData("SDRplay", true)]
    [InlineData("hackrf", false)]
    [InlineData(null, false)]
    public void RecognisesTheSdrplayDriver(string? driver, bool expected) =>
        Assert.Equal(expected, SdrplayService.IsSdrplayDriver(driver));

    [Fact]
    public void AStoppedServiceSaysHowToRestartIt()
    {
        var problem = SdrplayService.Problem(SdrplayServiceState.Stopped);

        Assert.NotNull(problem);
        Assert.Contains("Restart-Service SDRplayAPIService", problem);
    }

    [Theory]
    [InlineData(SdrplayServiceState.Running)]
    [InlineData(SdrplayServiceState.NotInstalled)]
    [InlineData(SdrplayServiceState.Unknown)]
    public void NothingIsReportedUnlessTheServiceIsDown(SdrplayServiceState state) =>
        Assert.Null(SdrplayService.Problem(state));

    [Fact]
    public void OtherRadiosNeverGetTheSdrplayMessage() =>
        Assert.Null(SdrplayService.ProblemFor("hackrf"));

    [Fact]
    public void AMissingServiceIsNotInstalled() =>
        Assert.Equal(SdrplayServiceState.NotInstalled, SdrplayService.Query("StratoTraceNoSuchService"));

    [SkippableFact]
    public void ARunningServiceIsReportedAsRunning()
    {
        Skip.IfNot(OperatingSystem.IsWindows());

        // The Windows event log service is always running.
        Assert.Equal(SdrplayServiceState.Running, SdrplayService.Query("EventLog"));
    }
}
