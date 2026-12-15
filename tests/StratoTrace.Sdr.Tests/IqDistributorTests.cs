using System.Threading.Channels;
using StratoTrace.Core;

namespace StratoTrace.Sdr.Tests;

public class IqDistributorTests
{
    private static IqBlock Block(int value, int length = 64)
    {
        var block = IqBlock.Rent(length, value, 2_048_000, 403_000_000);
        block.WritableSpan.Fill(new Complex32(value, -value));
        return block;
    }

    [Fact]
    public async Task EverySubscriberReceivesEveryBlock()
    {
        await using var distributor = new IqDistributor();
        var source = Channel.CreateUnbounded<IqBlock>();

        var first = distributor.Subscribe();
        var second = distributor.Subscribe();
        distributor.Start(source.Reader);

        for (var i = 1; i <= 5; i++)
        {
            await source.Writer.WriteAsync(Block(i));
        }

        var firstValues = await ReadAsync(first, 5);
        var secondValues = await ReadAsync(second, 5);

        // Without fan-out these two would split the blocks between them.
        Assert.Equal([1, 2, 3, 4, 5], firstValues);
        Assert.Equal([1, 2, 3, 4, 5], secondValues);
    }

    [Fact]
    public async Task SubscribersGetIndependentBlocksTheyCanDisposeSafely()
    {
        await using var distributor = new IqDistributor();
        var source = Channel.CreateUnbounded<IqBlock>();

        var first = distributor.Subscribe();
        var second = distributor.Subscribe();
        distributor.Start(source.Reader);

        await source.Writer.WriteAsync(Block(7));

        Assert.True(await first.WaitToReadAsync(Timeout()));
        Assert.True(first.TryRead(out var a));
        Assert.True(await second.WaitToReadAsync(Timeout()));
        Assert.True(second.TryRead(out var b));

        Assert.NotSame(a, b);
        Assert.Equal(new Complex32(7, -7), a!.Span[0]);

        // Disposing one must not invalidate the other's buffer.
        a.Dispose();
        Assert.Equal(new Complex32(7, -7), b!.Span[0]);
        b.Dispose();
    }

    [Fact]
    public async Task BlockMetadataSurvivesDistribution()
    {
        await using var distributor = new IqDistributor();
        var source = Channel.CreateUnbounded<IqBlock>();
        var reader = distributor.Subscribe();
        distributor.Start(source.Reader);

        await source.Writer.WriteAsync(IqBlock.Rent(32, 12345, 2_400_000, 404_500_000));

        Assert.True(await reader.WaitToReadAsync(Timeout()));
        Assert.True(reader.TryRead(out var block));

        using (block)
        {
            Assert.Equal(12345, block!.SampleIndex);
            Assert.Equal(2_400_000, block.SampleRate);
            Assert.Equal(404_500_000, block.CenterFrequency);
            Assert.Equal(32, block.Length);
        }
    }

    [Fact]
    public async Task ASlowSubscriberDropsItsOwnBlocksWithoutStallingOthers()
    {
        await using var distributor = new IqDistributor();
        var source = Channel.CreateUnbounded<IqBlock>();

        var slow = distributor.Subscribe(capacity: 2);
        var fast = distributor.Subscribe(capacity: 64);
        distributor.Start(source.Reader);

        for (var i = 1; i <= 30; i++)
        {
            await source.Writer.WriteAsync(Block(i));
        }

        var fastValues = await ReadAsync(fast, 30);

        Assert.Equal(30, fastValues.Count);

        // The slow subscriber kept only its most recent blocks.
        var drained = new List<int>();
        while (slow.TryRead(out var block))
        {
            using (block)
            {
                drained.Add((int)block.SampleIndex);
            }
        }

        Assert.True(drained.Count <= 2, $"expected at most 2 retained blocks, got {drained.Count}");
        Assert.All(drained, value => Assert.True(value > 2, "oldest blocks should have been dropped"));

        // Every block the slow subscriber lost is counted; the fast one lost none.
        Assert.Equal(new IqSubscriberStatistics(30, 30 - drained.Count), distributor.Statistics(slow));
        Assert.Equal(new IqSubscriberStatistics(30, 0), distributor.Statistics(fast));
    }

    [Fact]
    public async Task UnsubscribedReadersStopReceiving()
    {
        await using var distributor = new IqDistributor();
        var source = Channel.CreateUnbounded<IqBlock>();

        var reader = distributor.Subscribe();
        distributor.Start(source.Reader);
        Assert.Equal(1, distributor.SubscriberCount);

        distributor.Unsubscribe(reader);
        Assert.Equal(0, distributor.SubscriberCount);

        await source.Writer.WriteAsync(Block(1));
        await Task.Delay(100);

        Assert.False(reader.TryRead(out _));
    }

    [Fact]
    public async Task ASourceFailureEndsEverySubscriberWithTheError()
    {
        await using var distributor = new IqDistributor();
        var source = Channel.CreateUnbounded<IqBlock>();

        var first = distributor.Subscribe();
        var second = distributor.Subscribe();
        distributor.Start(source.Reader);

        // A radio unplugged mid-stream completes its sample channel with the driver's error.
        source.Writer.Complete(new InvalidOperationException("device removed"));

        foreach (var reader in new[] { first, second })
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await reader.Completion.WaitAsync(Timeout()));
            Assert.Equal("device removed", error.Message);
        }

        Assert.False(distributor.IsRunning);
    }

    [Fact]
    public async Task ASourceThatEndsCompletesEverySubscriber()
    {
        await using var distributor = new IqDistributor();
        var source = Channel.CreateUnbounded<IqBlock>();

        var reader = distributor.Subscribe();
        distributor.Start(source.Reader);
        source.Writer.Complete();

        await reader.Completion.WaitAsync(Timeout());
        Assert.Equal(0, distributor.SubscriberCount);
    }

    [Fact]
    public async Task StoppingKeepsSubscribersOpenForTheNextStart()
    {
        await using var distributor = new IqDistributor();
        var reader = distributor.Subscribe();

        distributor.Start(Channel.CreateUnbounded<IqBlock>().Reader);
        await distributor.StopAsync();

        Assert.False(reader.Completion.IsCompleted);
        Assert.Equal(1, distributor.SubscriberCount);
    }

    [Fact]
    public async Task DisposeDrainsPendingBlocks()
    {
        var distributor = new IqDistributor();
        var source = Channel.CreateUnbounded<IqBlock>();
        var reader = distributor.Subscribe();
        distributor.Start(source.Reader);

        await source.Writer.WriteAsync(Block(1));
        await Task.Delay(100);

        await distributor.DisposeAsync();

        Assert.Equal(0, distributor.SubscriberCount);
    }

    private static CancellationToken Timeout() =>
        new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token;

    private static async Task<List<int>> ReadAsync(ChannelReader<IqBlock> reader, int count)
    {
        var values = new List<int>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        try
        {
            while (values.Count < count && await reader.WaitToReadAsync(timeout.Token))
            {
                while (values.Count < count && reader.TryRead(out var block))
                {
                    using (block)
                    {
                        values.Add((int)block.SampleIndex);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }

        return values;
    }
}
