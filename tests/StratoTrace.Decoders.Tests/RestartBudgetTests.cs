namespace StratoTrace.Decoders.Tests;

public class RestartBudgetTests
{
    private static readonly TimeSpan Stable = TimeSpan.FromMinutes(1);

    [Fact]
    public void QuickCrashLoop_ExhaustsTheBudget()
    {
        var budget = new RestartBudget(3, Stable);

        Assert.True(budget.TryConsume(TimeSpan.FromSeconds(1)));
        Assert.True(budget.TryConsume(TimeSpan.FromSeconds(1)));
        Assert.True(budget.TryConsume(TimeSpan.FromSeconds(1)));
        Assert.False(budget.TryConsume(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void CrashesSpreadOverStableRuns_NeverExhaustTheBudget()
    {
        var budget = new RestartBudget(3, Stable);

        // Hours apart: each run was healthy, so every crash is the first of a new sequence.
        for (var i = 0; i < 50; i++)
        {
            Assert.True(budget.TryConsume(TimeSpan.FromHours(2)));
            Assert.Equal(1, budget.ConsecutiveFailures);
        }
    }

    [Fact]
    public void StableRun_ResetsAPartlyUsedBudget()
    {
        var budget = new RestartBudget(2, Stable);

        Assert.True(budget.TryConsume(TimeSpan.FromSeconds(1)));
        Assert.True(budget.TryConsume(TimeSpan.FromSeconds(1)));
        Assert.True(budget.TryConsume(Stable));
        Assert.True(budget.TryConsume(TimeSpan.FromSeconds(1)));
        Assert.False(budget.TryConsume(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void ZeroBudget_NeverRestarts()
    {
        Assert.False(new RestartBudget(0, Stable).TryConsume(TimeSpan.FromHours(1)));
    }
}
