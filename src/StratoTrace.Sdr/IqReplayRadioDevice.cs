using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Core;

namespace StratoTrace.Sdr;

public enum IqSampleFormat
{
    /// <summary>Interleaved 32-bit float I/Q, the SoapySDR CF32 layout.</summary>
    ComplexFloat32,

    /// <summary>Interleaved signed 16-bit I/Q, as produced by most capture tools.</summary>
    ComplexInt16,

    /// <summary>Interleaved unsigned 8-bit I/Q, the rtl_sdr capture format.</summary>
    ComplexUInt8,
}

public sealed record IqReplayOptions
{
    public required string Path { get; init; }

    public required double SampleRate { get; init; }

    public required double CenterFrequency { get; init; }

    public IqSampleFormat Format { get; init; } = IqSampleFormat.ComplexFloat32;

    public bool Loop { get; init; } = true;

    /// <summary>Pace playback to wall-clock time. Disable to decode a capture as fast as possible.</summary>
    public bool RealTime { get; init; } = true;

    public int BlockSize { get; init; } = 16384;
}

/// <summary>
/// Replays a recorded IQ capture through the <see cref="IRadioDevice"/> interface so the rest of
/// the pipeline can be developed and tested with no hardware attached.
/// </summary>
public sealed class IqReplayRadioDevice : IRadioDevice
{
    private readonly IqReplayOptions _options;
    private readonly bool _isWav;
    private readonly ILogger _logger;
    private readonly Channel<IqBlock> _samples;
    private readonly Dictionary<string, string> _settings = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _cts;
    private Task? _replayTask;
    private long _sampleIndex;
    private int _disposed;

    public IqReplayRadioDevice(IqReplayOptions options, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!File.Exists(options.Path))
        {
            throw new FileNotFoundException("IQ capture not found.", options.Path);
        }

        _options = options;
        _isWav = System.IO.Path.GetExtension(options.Path)
            .Equals(".wav", StringComparison.OrdinalIgnoreCase);
        _logger = logger ?? NullLogger.Instance;
        CenterFrequency = options.CenterFrequency;
        SampleRate = options.SampleRate;

        Info = new RadioDeviceInfo
        {
            Driver = "iqreplay",
            Label = $"IQ replay: {System.IO.Path.GetFileName(options.Path)}",
            DeviceString = $"driver=iqreplay,path={options.Path}",
        };

        Capabilities = new RadioDeviceCapabilities
        {
            HardwareKey = "IQ replay",
            FrequencyRange = new ValueRange(options.CenterFrequency, options.CenterFrequency),
            SampleRates = [options.SampleRate],
            Antennas = ["File"],
            OverallGainRange = new ValueRange(0, 0),
            SupportsAutomaticGain = false,
            SupportsDcOffsetCorrection = true,
        };

        _samples = Channel.CreateBounded<IqBlock>(
            new BoundedChannelOptions(16)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                SingleWriter = true,
            });
    }

    public RadioDeviceInfo Info { get; }

    /// <summary>
    /// Builds replay options from a capture on disk, taking the sample rate and centre frequency
    /// from a WAV header (including the SDR# <c>auxi</c> chunk) or from the recorder's sidecar.
    /// </summary>
    public static IqReplayOptions OptionsForFile(string path, bool loop = true, bool realTime = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (System.IO.Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase))
        {
            using var reader = WavIqReader.Open(path);
            return new IqReplayOptions
            {
                Path = path,
                SampleRate = reader.SampleRate,
                CenterFrequency = reader.CenterFrequency ?? 0,
                Loop = loop,
                RealTime = realTime,
            };
        }

        var metadata = IqCaptureMetadata.TryLoad(path)
            ?? throw new InvalidDataException(
                $"'{path}' has no sidecar metadata; sample rate and centre frequency are unknown.");

        return new IqReplayOptions
        {
            Path = path,
            SampleRate = metadata.SampleRate,
            CenterFrequency = metadata.CenterFrequency,
            Loop = loop,
            RealTime = realTime,
        };
    }

    public RadioDeviceCapabilities Capabilities { get; }

    public bool IsStreaming => _replayTask is { IsCompleted: false };

    public double CenterFrequency { get; }

    public double SampleRate { get; }

    public ChannelReader<IqBlock> Samples => _samples.Reader;

    /// <summary>A capture is recorded at a fixed frequency; retuning is only valid to that frequency.</summary>
    public void SetCenterFrequency(double hertz)
    {
        if (Math.Abs(hertz - CenterFrequency) > 1)
        {
            throw new NotSupportedException(
                $"Capture was recorded at {CenterFrequency:N0} Hz and cannot be retuned.");
        }
    }

    public void SetSampleRate(double samplesPerSecond)
    {
        if (Math.Abs(samplesPerSecond - SampleRate) > 1)
        {
            throw new NotSupportedException(
                $"Capture was recorded at {SampleRate:N0} S/s and cannot be resampled.");
        }
    }

    public void SetAntenna(string antenna)
    {
    }

    public void SetGain(double decibels)
    {
    }

    public void SetGain(string element, double decibels)
    {
    }

    public void SetAutomaticGain(bool enabled)
    {
    }

    public void SetFrequencyCorrection(double partsPerMillion)
    {
    }

    public void WriteDriverSetting(string key, string value) => _settings[key] = value;

    public string? ReadDriverSetting(string key) => _settings.GetValueOrDefault(key);

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        if (IsStreaming)
        {
            return Task.CompletedTask;
        }

        _sampleIndex = 0;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Capture the token first: a concurrent StopAsync nulls _cts.
        var token = _cts.Token;
        _replayTask = Task.Run(() => ReplayAsync(token), CancellationToken.None);

        _logger.LogInformation(
            "Replaying {Path} at {SampleRate:N0} S/s ({Format})",
            _options.Path, SampleRate, _options.Format);

        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        var task = Interlocked.Exchange(ref _replayTask, null);

        if (cts is null)
        {
            return;
        }

        await cts.CancelAsync().ConfigureAwait(false);

        if (task is not null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        cts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        _samples.Writer.TryComplete();

        while (_samples.Reader.TryRead(out var block))
        {
            block.Dispose();
        }
    }

    private async Task ReplayAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_isWav)
            {
                await ReplayWavAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await ReplayRawAsync(cancellationToken).ConfigureAwait(false);
            }

            // The loops can also return normally when cancelled between passes; that is a stop.
            cancellationToken.ThrowIfCancellationRequested();

            // Natural end of a non-looping capture: there will be no more samples.
            _samples.Writer.TryComplete();
        }
        catch (OperationCanceledException)
        {
            // Stopped, not finished. Leave the channel open so StartAsync can resume replay,
            // matching SoapyRadioDevice, where Stop then Start streams again.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "IQ replay failed");
            _samples.Writer.TryComplete(ex);
        }
    }

    private async Task ReplayWavAsync(CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var samples = new Complex32[_options.BlockSize];

        do
        {
            using var reader = WavIqReader.Open(_options.Path);

            int read;
            while ((read = reader.ReadSamples(samples)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var block = IqBlock.Rent(read, _sampleIndex, SampleRate, CenterFrequency);
                samples.AsSpan(0, read).CopyTo(block.WritableSpan);
                _sampleIndex += read;

                if (_options.RealTime)
                {
                    await PaceAsync(clock, cancellationToken).ConfigureAwait(false);
                }

                await _samples.Writer.WriteAsync(block, cancellationToken).ConfigureAwait(false);
            }
        }
        while (_options.Loop && !cancellationToken.IsCancellationRequested);
    }

    private async Task ReplayRawAsync(CancellationToken cancellationToken)
    {
        var bytesPerSample = _options.Format switch
        {
            IqSampleFormat.ComplexFloat32 => 8,
            IqSampleFormat.ComplexInt16 => 4,
            IqSampleFormat.ComplexUInt8 => 2,
            _ => throw new NotSupportedException($"Unsupported format {_options.Format}."),
        };

        var raw = new byte[_options.BlockSize * bytesPerSample];
        var clock = Stopwatch.StartNew();

        do
        {
            await using var stream = new FileStream(
                _options.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);

            int read;
            while ((read = await stream.ReadAsync(raw, cancellationToken).ConfigureAwait(false)) > 0)
            {
                var count = read / bytesPerSample;
                if (count == 0)
                {
                    break;
                }

                var block = IqBlock.Rent(count, _sampleIndex, SampleRate, CenterFrequency);
                Convert(raw.AsSpan(0, count * bytesPerSample), block.WritableSpan, _options.Format);
                _sampleIndex += count;

                if (_options.RealTime)
                {
                    await PaceAsync(clock, cancellationToken).ConfigureAwait(false);
                }

                await _samples.Writer.WriteAsync(block, cancellationToken).ConfigureAwait(false);
            }
        }
        while (_options.Loop && !cancellationToken.IsCancellationRequested);
    }

    private async Task PaceAsync(Stopwatch clock, CancellationToken cancellationToken)
    {
        var expected = TimeSpan.FromSeconds(_sampleIndex / SampleRate);
        var drift = expected - clock.Elapsed;
        if (drift > TimeSpan.FromMilliseconds(1))
        {
            await Task.Delay(drift, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static void Convert(ReadOnlySpan<byte> source, Span<Complex32> destination, IqSampleFormat format)
    {
        switch (format)
        {
            case IqSampleFormat.ComplexFloat32:
                // CF32 on disk is already the in-memory layout of Complex32.
                MemoryMarshal.Cast<byte, Complex32>(source).CopyTo(destination);
                break;

            case IqSampleFormat.ComplexInt16:
                for (var i = 0; i < destination.Length; i++)
                {
                    var offset = i * 4;
                    destination[i] = new Complex32(
                        BinaryPrimitives.ReadInt16LittleEndian(source[offset..]) / 32768f,
                        BinaryPrimitives.ReadInt16LittleEndian(source[(offset + 2)..]) / 32768f);
                }

                break;

            case IqSampleFormat.ComplexUInt8:
                for (var i = 0; i < destination.Length; i++)
                {
                    var offset = i * 2;
                    destination[i] = new Complex32(
                        (source[offset] - 127.5f) / 127.5f,
                        (source[offset + 1] - 127.5f) / 127.5f);
                }

                break;

            default:
                throw new NotSupportedException($"Unsupported format {format}.");
        }
    }
}
