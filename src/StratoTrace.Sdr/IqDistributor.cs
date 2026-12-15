using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Core;

namespace StratoTrace.Sdr;

/// <summary>
/// Fans one IQ stream out to several independent consumers. A <see cref="Channel{T}"/> hands each
/// item to exactly one reader, so the spectrum display and any number of decoders would otherwise
/// steal samples from each other. Every subscriber receives its own <see cref="IqBlock"/> and is
/// responsible for disposing it.
/// </summary>
public sealed class IqDistributor : IAsyncDisposable
{
    private readonly ILogger _logger;
    private readonly List<Channel<IqBlock>> _subscribers = [];
    private readonly Dictionary<ChannelReader<IqBlock>, Counters> _counters = [];
    private readonly Lock _gate = new();

    private CancellationTokenSource? _cts;
    private Task? _pumpTask;
    private int _disposed;

    public IqDistributor(ILogger<IqDistributor>? logger = null) =>
        _logger = logger ?? NullLogger<IqDistributor>.Instance;

    public int SubscriberCount
    {
        get
        {
            lock (_gate)
            {
                return _subscribers.Count;
            }
        }
    }

    public bool IsRunning => _pumpTask is { IsCompleted: false };

    /// <summary>
    /// Adds a consumer. A slow consumer drops its own oldest blocks rather than stalling the
    /// others, which matters because the decoder must never be starved by the UI.
    /// </summary>
    public ChannelReader<IqBlock> Subscribe(int capacity = 8)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var counters = new Counters();
        var channel = Channel.CreateBounded<IqBlock>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = false,
                SingleWriter = true,
            },
            block =>
            {
                block.Dispose();
                Interlocked.Increment(ref counters.Dropped);
            });

        lock (_gate)
        {
            _subscribers.Add(channel);
            _counters[channel.Reader] = counters;
        }

        return channel.Reader;
    }

    /// <summary>
    /// How many blocks this subscriber has been offered, and how many of those it lost by falling
    /// behind. A decoder that loses blocks sees gaps in its signal and misses frames.
    /// </summary>
    public IqSubscriberStatistics Statistics(ChannelReader<IqBlock> reader)
    {
        lock (_gate)
        {
            return _counters.TryGetValue(reader, out var counters)
                ? new IqSubscriberStatistics(Interlocked.Read(ref counters.Offered), Interlocked.Read(ref counters.Dropped))
                : default;
        }
    }

    private sealed class Counters
    {
        public long Offered;
        public long Dropped;
    }

    public void Unsubscribe(ChannelReader<IqBlock> reader)
    {
        Channel<IqBlock>? match = null;

        lock (_gate)
        {
            match = _subscribers.FirstOrDefault(channel => ReferenceEquals(channel.Reader, reader));
            if (match is not null)
            {
                _subscribers.Remove(match);
            }

            _counters.Remove(reader);
        }

        if (match is null)
        {
            return;
        }

        match.Writer.TryComplete();
        while (match.Reader.TryRead(out var block))
        {
            block.Dispose();
        }
    }

    public void Start(ChannelReader<IqBlock> source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        if (IsRunning)
        {
            return;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Capture the token first: a concurrent StopAsync nulls _cts.
        var token = _cts.Token;
        _pumpTask = Task.Run(() => PumpAsync(source, token), CancellationToken.None);
    }

    public async Task StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
            cts.Dispose();
        }

        var pump = Interlocked.Exchange(ref _pumpTask, null);
        if (pump is not null)
        {
            try
            {
                await pump.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);

        List<Channel<IqBlock>> subscribers;
        lock (_gate)
        {
            subscribers = [.. _subscribers];
            _subscribers.Clear();
            _counters.Clear();
        }

        foreach (var channel in subscribers)
        {
            channel.Writer.TryComplete();
            while (channel.Reader.TryRead(out var block))
            {
                block.Dispose();
            }
        }
    }

    private async Task PumpAsync(ChannelReader<IqBlock> source, CancellationToken cancellationToken)
    {
        Exception? failure = null;
        try
        {
            await foreach (var block in source.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                using (block)
                {
                    (Channel<IqBlock> Channel, Counters? Counters)[] targets;
                    lock (_gate)
                    {
                        targets = [.. _subscribers.Select(channel =>
                            (channel, _counters.GetValueOrDefault(channel.Reader)))];
                    }

                    foreach (var (target, counters) in targets)
                    {
                        if (counters is not null)
                        {
                            Interlocked.Increment(ref counters.Offered);
                        }

                        var copy = IqBlock.Rent(
                            block.Length, block.SampleIndex, block.SampleRate, block.CenterFrequency);
                        block.Span.CopyTo(copy.WritableSpan);

                        if (!target.Writer.TryWrite(copy))
                        {
                            copy.Dispose();
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped on purpose: the subscribers stay open for the next start.
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "IQ distribution failed");
            failure = ex;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        // The source ended or failed on its own (radio unplugged, driver error, a replay that
        // does not loop). Pass that on, so every consumer sees its stream end instead of waiting
        // for samples that will never come.
        List<Channel<IqBlock>> subscribers;
        lock (_gate)
        {
            subscribers = [.. _subscribers];
            _subscribers.Clear();
        }

        foreach (var channel in subscribers)
        {
            channel.Writer.TryComplete(failure);
        }
    }
}

/// <summary>Blocks offered to one subscriber of an <see cref="IqDistributor"/>, and how many it lost.</summary>
public readonly record struct IqSubscriberStatistics(long Offered, long Dropped);
