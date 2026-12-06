namespace StratoTrace.Decoders;

/// <summary>
/// Limits restarts to a run of consecutive quick failures. A process that stayed up for at
/// least the stable run time is considered healthy, so its exit starts a fresh budget.
/// </summary>
internal sealed class RestartBudget
{
    private readonly int _maxConsecutive;
    private readonly TimeSpan _stableRunTime;

    public RestartBudget(int maxConsecutive, TimeSpan stableRunTime)
    {
        _maxConsecutive = maxConsecutive;
        _stableRunTime = stableRunTime;
    }

    public int ConsecutiveFailures { get; private set; }

    /// <summary>Records an exit after <paramref name="uptime"/>; returns whether to restart.</summary>
    public bool TryConsume(TimeSpan uptime)
    {
        if (uptime >= _stableRunTime)
        {
            ConsecutiveFailures = 0;
        }

        if (ConsecutiveFailures >= _maxConsecutive)
        {
            return false;
        }

        ConsecutiveFailures++;
        return true;
    }
}
