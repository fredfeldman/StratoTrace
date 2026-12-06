using StratoTrace.Rotator;
using Xunit;

namespace StratoTrace.Rotator.Tests;

public sealed class EasycommRotatorClientTests
{
    [Fact]
    public async Task DefaultLimits_AreTheFullRange_NotAllZeros()
    {
        // The port is never opened; the constructor only configures it.
        await using var client = new EasycommRotatorClient("COM250");

        Assert.Equal(RotatorLimits.FullRange, client.Limits);
        Assert.Equal(
            "AZ123.5 EL45.0\r\n",
            EasycommProtocol.BuildPositionCommand(new RotatorPosition(123.456, 45), client.Limits));
    }
}
