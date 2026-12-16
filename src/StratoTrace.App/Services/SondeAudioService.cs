using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using StratoTrace.Core;
using StratoTrace.Dsp;

namespace StratoTrace.App.Services;

/// <summary>
/// Lets you hear a sonde: the classic radiosonde buzz. Its channel is taken from the radio's IQ,
/// FM-demodulated, brought to 48 kHz and played on the default sound device. It reads the radio
/// on a subscription of its own, so listening never slows a decoder down; when the computer can't
/// keep up, it is the sound that loses samples, not the decoders.
/// </summary>
public sealed class SondeAudioService : IAsyncDisposable
{
    // Sonde FSK deviates a few kHz; scaling to 5 kHz leaves headroom.
    private const double DeviationHz = 5_000;

    private readonly RadioSession _session;
    private readonly ILogger<SondeAudioService> _logger;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile float _volume = 0.5f;
    private double _frequencyHz;
    private volatile bool _muted;

    public SondeAudioService(RadioSession session, ILogger<SondeAudioService> logger)
    {
        _session = session;
        _logger = logger;
    }

    /// <summary>Listening ended without being asked to: the radio stopped, or the sound device failed.</summary>
    public event EventHandler<string>? Ended;

    /// <summary>The frequency being listened to, in MHz, or null.</summary>
    public double? FrequencyMhz { get; private set; }

    /// <summary>Moves what is heard to <paramref name="frequencyMhz"/> without reopening the sound device.</summary>
    public void SetFrequency(double frequencyMhz)
    {
        if (FrequencyMhz is null)
        {
            return;
        }

        FrequencyMhz = frequencyMhz;
        Volatile.Write(ref _frequencyHz, frequencyMhz * 1e6);
    }

    /// <summary>0 (silent) to 1 (full).</summary>
    public double Volume
    {
        get => _volume;
        set => _volume = (float)Math.Clamp(value, 0, 1);
    }

    public bool IsMuted
    {
        get => _muted;
        set => _muted = value;
    }

    /// <summary>Listens to the sonde at <paramref name="frequencyMhz"/>, instead of any heard before.</summary>
    public async Task ListenAsync(double frequencyMhz)
    {
        await StopAsync().ConfigureAwait(false);
        if (!_session.IsStreaming)
        {
            throw new InvalidOperationException("The radio isn't receiving.");
        }

        // Open the sound device here, so a failure is reported to whoever asked to listen.
        var player = new WaveOutPlayer();
        var feed = _session.Subscribe(capacity: 32);
        var cts = new CancellationTokenSource();
        _cts = cts;
        FrequencyMhz = frequencyMhz;
        Volatile.Write(ref _frequencyHz, frequencyMhz * 1e6);
        _logger.LogInformation("Listening to {Frequency:F4} MHz", frequencyMhz);
        _loop = Task.Run(() => RunAsync(feed, player, cts.Token), CancellationToken.None);
    }

    public async Task StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        var loop = Interlocked.Exchange(ref _loop, null);
        FrequencyMhz = null;
        if (cts is null)
        {
            return;
        }

        await cts.CancelAsync().ConfigureAwait(false);
        if (loop is not null)
        {
            await loop.ConfigureAwait(false);
        }

        cts.Dispose();
    }

    private async Task RunAsync(ChannelReader<IqBlock> feed, WaveOutPlayer player, CancellationToken cancellationToken)
    {
        ChannelExtractor? extractor = null;
        FmDemodulator? demodulator = null;
        LinearResampler? resampler = null;
        double extractorCenter = double.NaN;
        double extractorRate = double.NaN;
        double extractorFrequency = double.NaN;
        Complex32[] channel = [];
        float[] audio = [];
        float[] output = [];
        float dcAverage = 0;
        string? endReason = null;

        try
        {
            await foreach (var block in feed.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                using (block)
                {
                    var frequencyHz = Volatile.Read(ref _frequencyHz);
                    var offset = frequencyHz - block.CenterFrequency;
                    if (Math.Abs(offset) > block.SampleRate / 2)
                    {
                        // Retuned away from the sonde: nothing to hear until it is back in the window.
                        continue;
                    }

                    if (extractor is null || block.CenterFrequency != extractorCenter
                        || block.SampleRate != extractorRate || frequencyHz != extractorFrequency)
                    {
                        extractor = new ChannelExtractor(block.SampleRate, offset, Math.Min(WaveOutPlayer.SampleRate, block.SampleRate));
                        demodulator = new FmDemodulator(extractor.OutputSampleRate, DeviationHz);
                        resampler = new LinearResampler(extractor.OutputSampleRate, WaveOutPlayer.SampleRate);
                        extractorCenter = block.CenterFrequency;
                        extractorRate = block.SampleRate;
                        extractorFrequency = frequencyHz;
                    }

                    var needed = extractor.MaxOutputFor(block.Length);
                    if (channel.Length < needed)
                    {
                        channel = new Complex32[needed];
                        audio = new float[needed];
                        output = new float[resampler!.MaxOutputFor(needed)];
                    }

                    var count = extractor.Process(block.Span, channel);
                    demodulator!.Process(channel.AsSpan(0, count), audio);

                    // Take out the DC a sonde off its nominal frequency leaves, then set the level.
                    var gain = _muted ? 0f : _volume * _volume; // Squared: closer to how loudness is heard.
                    for (var i = 0; i < count; i++)
                    {
                        dcAverage += 0.001f * (audio[i] - dcAverage);
                        audio[i] = (audio[i] - dcAverage) * gain;
                    }

                    var written = resampler!.Process(audio.AsSpan(0, count), output);
                    player.Write(output.AsSpan(0, written));
                }
            }

            endReason = "The radio stopped, so listening stopped.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Listening failed");
            endReason = $"Listening stopped: {ex.Message}";
        }
        finally
        {
            _session.Unsubscribe(feed);
            player.Dispose();
        }

        if (endReason is not null && !cancellationToken.IsCancellationRequested)
        {
            FrequencyMhz = null;
            Ended?.Invoke(this, endReason);
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
