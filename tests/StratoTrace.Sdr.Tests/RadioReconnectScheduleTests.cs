using StratoTrace.Sdr;

namespace StratoTrace.Sdr.Tests;

public class RadioReconnectScheduleTests
{
    [Fact]
    public void Retries_quickly_at_first_then_settles()
    {
        var delays = Enumerable.Range(1, 7).Select(RadioReconnectSchedule.DelayBefore).ToArray();

        Assert.Equal(TimeSpan.FromSeconds(2), delays[0]);
        Assert.All(delays.Zip(delays.Skip(1)), pair => Assert.True(pair.Second >= pair.First));
        Assert.Equal(RadioReconnectSchedule.Steady, delays[^1]);
        Assert.Equal(RadioReconnectSchedule.Steady, RadioReconnectSchedule.DelayBefore(1000));
    }

    [Fact]
    public void Attempts_count_from_one()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RadioReconnectSchedule.DelayBefore(0));
    }
}
