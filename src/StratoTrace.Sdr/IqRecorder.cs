using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Core;

namespace StratoTrace.Sdr;

/// <summary>
/// Parameters a capture was recorded with, written next to the <c>.cf32</c> file so it can be
/// replayed later without having to remember them.
/// </summary>
public sealed record IqCaptureMetadata
{
    [JsonPropertyName("sampleRate")]
    public required double SampleRate { get; init; }

    [JsonPropertyName("centerFrequency")]
    public required double CenterFrequency { get; init; }

    [JsonPropertyName("format")]
    public string Format { get; init; } = nameof(IqSampleFormat.ComplexFloat32);

    [JsonPropertyName("startedUtc")]
    public required DateTimeOffset StartedUtc { get; init; }

    [JsonPropertyName("device")]
    public string? Device { get; init; }

    [JsonPropertyName("antenna")]
    public string? Antenna { get; init; }

    [JsonPropertyName("sampleCount")]
    public long SampleCount { get; init; }

    [JsonPropertyName("note")]
    public string? Note { get; init; }

    public static string SidecarPathFor(string capturePath) =>
        Path.ChangeExtension(capturePath, ".json");

    public async Task SaveAsync(string capturePath, CancellationToken cancellationToken = default)
    {
        await using var stream = File.Create(SidecarPathFor(capturePath));
        await JsonSerializer.SerializeAsync(
            stream, this, new JsonSerializerOptions { WriteIndented = true }, cancellationToken)
            .ConfigureAwait(false);
    }

    public static IqCaptureMetadata? TryLoad(string capturePath)
    {
        var sidecar = SidecarPathFor(capturePath);
        if (!File.Exists(sidecar))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<IqCaptureMetadata>(File.ReadAllText(sidecar));
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Writes an IQ stream to disk as interleaved float32 (<c>.cf32</c>), the same layout
/// <see cref="IqReplayRadioDevice"/> reads back. Intended to be attached to an
/// <see cref="IqDistributor"/> so recording never competes with the display or a decoder.
/// </summary>
public sealed class IqRecorder : IAsyncDisposable
{
    private readonly ILogger _logger;
    private readonly Lock _gate = new();

    private FileStream? _stream;
    private CancellationTokenSource? _cts;
    private Task? _writeTask;
    private Action? _releaseSource;
    private bool _sessionOpen;
    private Exception? _lastError;
    private long _sampleCount;
    private double _sampleRate;
    private double _centerFrequency;
    private DateTimeOffset _startedUtc;
    private int _disposed;

    public IqRecorder(ILogger<IqRecorder>? logger = null) =>
        _logger = logger ?? NullLogger<IqRecorder>.Instance;

    /// <summary>
    /// Raised (on the writer thread) when writing the capture fails. Recording has already stopped,
    /// the file has been closed and an owned subscription released; call <see cref="StopAsync"/>
    /// to write the sidecar for the samples that did reach disk.
    /// </summary>
    public event EventHandler<Exception>? RecordingFailed;

    public bool IsRecording => _writeTask is { IsCompleted: false };

    /// <summary>The error that ended the most recent recording, or null. Cleared by <c>Start</c>.</summary>
    public Exception? LastError => Volatile.Read(ref _lastError);

    public string? CapturePath { get; private set; }

    public long SampleCount => Interlocked.Read(ref _sampleCount);

    public long BytesWritten => SampleCount * 8;

    public TimeSpan Duration =>
        _sampleRate > 0 ? TimeSpan.FromSeconds(SampleCount / _sampleRate) : TimeSpan.Zero;

    public string? Device { get; set; }

    public string? Antenna { get; set; }

    public string? Note { get; set; }

    /// <summary>Builds a timestamped file name that encodes the tuning, e.g. <c>20260818-142530_403.200MHz_2048ksps.cf32</c>.</summary>
    public static string BuildFileName(double centerFrequencyHz, double sampleRate, DateTimeOffset? timestamp = null)
    {
        var moment = (timestamp ?? DateTimeOffset.Now).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var megahertz = (centerFrequencyHz / 1e6).ToString("0.000", CultureInfo.InvariantCulture);
        var kilosamples = (sampleRate / 1e3).ToString("0", CultureInfo.InvariantCulture);
        return $"{moment}_{megahertz}MHz_{kilosamples}ksps.cf32";
    }

    public static string DefaultDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "StratoTrace",
            "captures");

    /// <summary>
    /// Records from <paramref name="source"/>. The caller owns the subscription and must release it
    /// (also when this throws). Prefer the overload taking subscribe/unsubscribe delegates, which
    /// releases the subscription itself on every path.
    /// </summary>
    public void Start(ChannelReader<IqBlock> source, string capturePath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        StartCore(() => (source, null), capturePath, cancellationToken);
    }

    /// <summary>
    /// Subscribes via <paramref name="subscribe"/> only once the capture file is open, and calls
    /// <paramref name="unsubscribe"/> when recording stops, fails, or cannot be started, so a failed
    /// start never leaves a consumer attached to the distributor.
    /// </summary>
    public void Start(
        Func<ChannelReader<IqBlock>> subscribe,
        Action<ChannelReader<IqBlock>> unsubscribe,
        string capturePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscribe);
        ArgumentNullException.ThrowIfNull(unsubscribe);

        StartCore(
            () =>
            {
                var reader = subscribe();
                return (reader, () => unsubscribe(reader));
            },
            capturePath,
            cancellationToken);
    }

    /// <summary>Records a private subscription of <paramref name="distributor"/>, released when recording ends.</summary>
    public void Start(
        IqDistributor distributor, string capturePath, int capacity = 64, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(distributor);
        Start(() => distributor.Subscribe(capacity), distributor.Unsubscribe, capturePath, cancellationToken);
    }

    private void StartCore(
        Func<(ChannelReader<IqBlock> Reader, Action? Release)> acquire,
        string capturePath,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capturePath);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        lock (_gate)
        {
            if (IsRecording)
            {
                throw new InvalidOperationException("A recording is already in progress.");
            }

            if (_sessionOpen)
            {
                // A previous recording ended (failure or end of stream) without StopAsync.
                // Its file is already closed or about to be; drop it so it cannot leak.
                CloseStreamNoThrow(Interlocked.Exchange(ref _stream, null));
                _cts?.Dispose();
                _cts = null;
                _writeTask = null;
                ReleaseSource();
            }

            var directory = Path.GetDirectoryName(capturePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // Large buffer: at 2.048 MS/s a capture is ~16 MB/s and small writes would thrash.
            var stream = new FileStream(
                capturePath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20, useAsync: true);

            CancellationTokenSource? cts = null;
            Action? release = null;
            try
            {
                cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                (var source, release) = acquire();
                ArgumentNullException.ThrowIfNull(source);

                CapturePath = capturePath;
                _sampleCount = 0;
                _sampleRate = 0;
                _centerFrequency = 0;
                _startedUtc = DateTimeOffset.UtcNow;
                Volatile.Write(ref _lastError, null);
                _stream = stream;
                _cts = cts;
                _releaseSource = release;
                _sessionOpen = true;

                // Capture the token before starting the task; a concurrent StopAsync nulls _cts,
                // and reading it inside the lambda would then throw.
                var token = cts.Token;
                _writeTask = Task.Run(() => WriteAsync(source, stream, token), CancellationToken.None);
            }
            catch
            {
                _stream = null;
                _cts = null;
                _releaseSource = null;
                _sessionOpen = false;
                release?.Invoke();
                cts?.Dispose();
                stream.Dispose();
                throw;
            }
        }

        _logger.LogInformation("Recording IQ to {Path}", capturePath);
    }

    /// <summary>
    /// Stops recording, closes the file, releases an owned subscription and writes the sidecar
    /// metadata. Returns the capture path, or null when no recording was started since the last stop.
    /// A write failure is not rethrown here; it is reported via <see cref="LastError"/> and
    /// <see cref="RecordingFailed"/>.
    /// </summary>
    public async Task<string?> StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        var writeTask = Interlocked.Exchange(ref _writeTask, null);
        if (writeTask is not null)
        {
            try
            {
                await writeTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        cts?.Dispose();

        FileStream? stream;
        bool sessionOpen;
        lock (_gate)
        {
            stream = _stream;
            _stream = null;
            sessionOpen = _sessionOpen;
            _sessionOpen = false;
        }

        try
        {
            if (stream is not null)
            {
                try
                {
                    await stream.FlushAsync().ConfigureAwait(false);
                }
                finally
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            ReleaseSource();
        }

        var path = CapturePath;
        if (path is null || !sessionOpen)
        {
            return null;
        }

        var metadata = new IqCaptureMetadata
        {
            SampleRate = _sampleRate,
            CenterFrequency = _centerFrequency,
            StartedUtc = _startedUtc,
            SampleCount = SampleCount,
            Device = Device,
            Antenna = Antenna,
            Note = Note,
        };

        await metadata.SaveAsync(path).ConfigureAwait(false);

        _logger.LogInformation(
            "Recorded {Samples:N0} samples ({Duration:g}) to {Path}", SampleCount, Duration, path);

        return path;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
    }

    private void ReleaseSource()
    {
        var release = Interlocked.Exchange(ref _releaseSource, null);
        if (release is null)
        {
            return;
        }

        try
        {
            release();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Releasing the recording subscription failed");
        }
    }

    private void CloseStreamNoThrow(FileStream? stream)
    {
        if (stream is null)
        {
            return;
        }

        try
        {
            stream.Dispose();
        }
        catch (Exception ex)
        {
            // Dispose flushes; on a full or vanished disk that fails too. The handle is still released.
            _logger.LogWarning(ex, "Closing the capture file failed");
        }
    }

    private async Task WriteAsync(ChannelReader<IqBlock> source, FileStream stream, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var block in source.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                using (block)
                {
                    // The first block establishes the tuning recorded in the sidecar.
                    if (_sampleCount == 0)
                    {
                        _sampleRate = block.SampleRate;
                        _centerFrequency = block.CenterFrequency;
                    }

                    var bytes = MemoryMarshal.AsBytes(block.Span);
                    await stream.WriteAsync(bytes.ToArray(), cancellationToken).ConfigureAwait(false);
                    Interlocked.Add(ref _sampleCount, block.Length);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "IQ recording to {Path} failed; recording stopped", CapturePath);
            Volatile.Write(ref _lastError, ex);

            // Stop consuming and release the file handle now rather than waiting for StopAsync.
            // Only this session's stream is closed: a newer Start cannot have replaced it while
            // this task is still running, because Start refuses while IsRecording.
            lock (_gate)
            {
                if (ReferenceEquals(_stream, stream))
                {
                    _stream = null;
                }
            }

            CloseStreamNoThrow(stream);
            ReleaseSource();

            try
            {
                RecordingFailed?.Invoke(this, ex);
            }
            catch (Exception handlerError)
            {
                _logger.LogWarning(handlerError, "RecordingFailed handler threw");
            }
        }
    }
}
