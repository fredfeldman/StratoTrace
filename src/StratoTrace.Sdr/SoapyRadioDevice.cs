﻿using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Core;
using StratoTrace.Sdr.Interop;

namespace StratoTrace.Sdr;

public sealed class SoapyRadioDevice : IRadioDevice
{
    private const nuint RxChannel = 0;
    private const int ReadTimeoutMicroseconds = 1_000_000;
    private const int MaxConsecutiveTransientErrors = 50;
    private const int TransientErrorBackoffMilliseconds = 10;

    // Some drivers report an unplugged radio only as reads that time out, forever. No samples at
    // all for this long is treated as the stream having died.
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(5);

    private readonly ILogger _logger;
    private readonly Channel<IqBlock> _samples;
    private readonly Lock _configGate = new();

    private IntPtr _device;
    private IntPtr _stream;
    private CancellationTokenSource? _streamCts;
    private Task? _readTask;
    private long _sampleIndex;
    private int _disposed;

    internal SoapyRadioDevice(IntPtr device, RadioDeviceInfo info, ILogger? logger)
    {
        _device = device;
        _logger = logger ?? NullLogger.Instance;
        Info = info;

        try
        {
            Capabilities = ProbeCapabilities(device);
            CenterFrequency = SoapyNative.GetFrequency(device, SoapyDirection.Rx, RxChannel);
            SampleRate = SoapyNative.GetSampleRate(device, SoapyDirection.Rx, RxChannel);
        }
        catch
        {
            // The caller never receives this instance, so nobody else can release the handle.
            _device = IntPtr.Zero;
            SoapyNative.Unmake(device);
            throw;
        }

        // Drop the oldest block when the consumer stalls: for live SDR, fresh samples beat complete ones.
        _samples = Channel.CreateBounded<IqBlock>(
            new BoundedChannelOptions(16)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = false,
                SingleWriter = true,
            },
            static dropped => dropped.Dispose());
    }

    public RadioDeviceInfo Info { get; }

    private readonly DcBlocker _dcBlocker = new();

    public RadioDeviceCapabilities Capabilities { get; }

    public bool IsStreaming => _readTask is { IsCompleted: false };

    public double CenterFrequency { get; private set; }

    public double SampleRate { get; private set; }

    public ChannelReader<IqBlock> Samples => _samples.Reader;

    public void SetCenterFrequency(double hertz)
    {
        if (!Capabilities.FrequencyRange.Contains(hertz))
        {
            throw new ArgumentOutOfRangeException(
                nameof(hertz), hertz, $"Outside tunable range {Capabilities.FrequencyRange}.");
        }

        lock (_configGate)
        {
            ThrowIfDisposed();
            SoapyMarshal.ThrowIfError(
                SoapyNative.SetFrequency(_device, SoapyDirection.Rx, RxChannel, hertz, IntPtr.Zero),
                "setFrequency");
            CenterFrequency = SoapyNative.GetFrequency(_device, SoapyDirection.Rx, RxChannel);
        }

        _logger.LogInformation("Tuned to {Frequency:N0} Hz", CenterFrequency);
    }

    public void SetSampleRate(double samplesPerSecond)
    {
        lock (_configGate)
        {
            ThrowIfDisposed();
            SoapyMarshal.ThrowIfError(
                SoapyNative.SetSampleRate(_device, SoapyDirection.Rx, RxChannel, samplesPerSecond),
                "setSampleRate");
            SampleRate = SoapyNative.GetSampleRate(_device, SoapyDirection.Rx, RxChannel);

            // Most drivers do not track bandwidth automatically; without this the anti-alias filter stays wide.
            _ = SoapyNative.SetBandwidth(_device, SoapyDirection.Rx, RxChannel, SampleRate);
        }

        _logger.LogInformation("Sample rate set to {SampleRate:N0} S/s", SampleRate);
    }

    public void SetAntenna(string antenna)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(antenna);

        lock (_configGate)
        {
            ThrowIfDisposed();
            SoapyMarshal.ThrowIfError(
                SoapyNative.SetAntenna(_device, SoapyDirection.Rx, RxChannel, antenna),
                "setAntenna");
        }
    }

    public void SetGain(double decibels)
    {
        lock (_configGate)
        {
            ThrowIfDisposed();
            SoapyMarshal.ThrowIfError(
                SoapyNative.SetGain(_device, SoapyDirection.Rx, RxChannel, decibels),
                "setGain");
        }
    }

    public void SetGain(string element, double decibels)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(element);

        lock (_configGate)
        {
            ThrowIfDisposed();
            SoapyMarshal.ThrowIfError(
                SoapyNative.SetGainElement(_device, SoapyDirection.Rx, RxChannel, element, decibels),
                $"setGainElement({element})");
        }
    }

    public void SetAutomaticGain(bool enabled)
    {
        if (!Capabilities.SupportsAutomaticGain)
        {
            throw new NotSupportedException($"{Capabilities.HardwareKey} does not expose an AGC mode.");
        }

        lock (_configGate)
        {
            ThrowIfDisposed();
            SoapyMarshal.ThrowIfError(
                SoapyNative.SetGainMode(_device, SoapyDirection.Rx, RxChannel, enabled),
                "setGainMode");
        }
    }

    public void SetFrequencyCorrection(double partsPerMillion)
    {
        lock (_configGate)
        {
            ThrowIfDisposed();
            var code = SoapyNative.SetFrequencyCorrection(_device, SoapyDirection.Rx, RxChannel, partsPerMillion);
            if (code != 0)
            {
                _logger.LogWarning(
                    "Device does not support frequency correction: {Error}", SoapyMarshal.LastError());
            }
        }
    }

    public void WriteDriverSetting(string key, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        lock (_configGate)
        {
            ThrowIfDisposed();
            SoapyMarshal.ThrowIfError(
                SoapyNative.WriteSetting(_device, key, value), $"writeSetting({key})");
        }

        _logger.LogInformation("Driver setting {Key} = {Value}", key, value);
    }

    public string? ReadDriverSetting(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        lock (_configGate)
        {
            ThrowIfDisposed();
            return SoapyMarshal.ReadOwnedString(SoapyNative.ReadSetting(_device, key));
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (IsStreaming)
        {
            return;
        }

        // A previous stream can still be open when the read loop ended on its own (read error or
        // cancelled token) or a start failed part-way. Tear it down before setting up another:
        // many drivers refuse a second setupStream, and an active orphan keeps the USB busy.
        await StopAsync().ConfigureAwait(false);

        _stream = SoapyNative.SetupStream(
            _device, SoapyDirection.Rx, SoapyFormat.ComplexFloat32, null, 0, IntPtr.Zero);

        if (_stream == IntPtr.Zero)
        {
            throw new SoapyException($"setupStream failed: {SoapyMarshal.LastError()}");
        }

        try
        {
            SoapyMarshal.ThrowIfError(
                SoapyNative.ActivateStream(_device, _stream, 0, 0, 0), "activateStream");
        }
        catch
        {
            CloseStream();
            throw;
        }

        _sampleIndex = 0;
        _dcBlocker.Reset();
        _streamCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Capture the token first: a concurrent StopAsync nulls _streamCts.
        var token = _streamCts.Token;
        _readTask = Task.Factory.StartNew(
            () => ReadLoop(token),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        _logger.LogInformation(
            "Streaming from {Device} at {Frequency:N0} Hz / {SampleRate:N0} S/s",
            Info.Label, CenterFrequency, SampleRate);
    }

    public async Task StopAsync()
    {
        var cts = Interlocked.Exchange(ref _streamCts, null);
        var readTask = Interlocked.Exchange(ref _readTask, null);

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
        }

        if (readTask is not null)
        {
            try
            {
                await readTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on stop.
            }
        }

        cts?.Dispose();

        // Always close: the stream may be open with no CTS (activation failed) or after the
        // read loop already ended by itself.
        CloseStream();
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

        var device = Interlocked.Exchange(ref _device, IntPtr.Zero);
        if (device != IntPtr.Zero)
        {
            SoapyNative.Unmake(device);
        }
    }

    private void ReadLoop(CancellationToken cancellationToken)
    {
        var mtu = (int)SoapyNative.GetStreamMtu(_device, _stream);
        var blockSize = mtu > 0 ? mtu : 16384;
        var scratch = new Complex32[blockSize];
        var handle = GCHandle.Alloc(scratch, GCHandleType.Pinned);

        try
        {
            var buffers = new[] { handle.AddrOfPinnedObject() };
            var consecutiveErrors = 0;
            var sinceSamples = System.Diagnostics.Stopwatch.StartNew();

            while (!cancellationToken.IsCancellationRequested)
            {
                var flags = 0;
                var timeNs = 0L;

                var read = SoapyNative.ReadStream(
                    _device, _stream, buffers, (nuint)blockSize, ref flags, ref timeNs, new CLong(ReadTimeoutMicroseconds));

                if (read == SoapyErrorCode.Timeout)
                {
                    if (sinceSamples.Elapsed < StallTimeout)
                    {
                        continue;
                    }

                    var stalled = $"No samples from the radio for {StallTimeout.TotalSeconds:0} s: " +
                                  "it was unplugged, or its driver stopped";
                    _logger.LogError("{Message}", stalled);
                    _samples.Writer.TryComplete(new SoapyException(stalled));
                    break;
                }

                if (read == SoapyErrorCode.Overflow)
                {
                    _logger.LogWarning("Receive overflow; samples dropped by the driver");
                    sinceSamples.Restart();
                    continue;
                }

                if (read is SoapyErrorCode.StreamError or SoapyErrorCode.Corruption or SoapyErrorCode.TimeError)
                {
                    // Often transient (a USB hiccup, a late packet). Retry for a while before giving up.
                    if (++consecutiveErrors <= MaxConsecutiveTransientErrors)
                    {
                        _logger.LogWarning("readStream transient error ({Code}); retrying", read);
                        Thread.Sleep(TransientErrorBackoffMilliseconds);
                        continue;
                    }
                }

                if (read < 0)
                {
                    var message = $"readStream failed ({read}): {SoapyMarshal.LastError()}";
                    _logger.LogError("{Message}", message);

                    // Tell consumers the stream is dead instead of leaving them waiting forever. The
                    // distributor's pump then ends, so the session no longer reports streaming.
                    _samples.Writer.TryComplete(new SoapyException(message));
                    break;
                }

                consecutiveErrors = 0;
                sinceSamples.Restart();

                var block = IqBlock.Rent(read, _sampleIndex, SampleRate, CenterFrequency);
                scratch.AsSpan(0, read).CopyTo(block.WritableSpan);
                _sampleIndex += read;

                // No DC correction in the hardware or driver (HackRF): remove the centre carrier here.
                if (!Capabilities.SupportsDcOffsetCorrection)
                {
                    _dcBlocker.Process(block.WritableSpan, block.SampleRate);
                }

                if (!_samples.Writer.TryWrite(block))
                {
                    block.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "IQ read loop terminated unexpectedly");
        }
        finally
        {
            handle.Free();
        }
    }

    private void CloseStream()
    {
        var stream = Interlocked.Exchange(ref _stream, IntPtr.Zero);
        if (stream == IntPtr.Zero || _device == IntPtr.Zero)
        {
            return;
        }

        SoapyNative.DeactivateStream(_device, stream, 0, 0);
        SoapyNative.CloseStream(_device, stream);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed != 0, this);

    private static RadioDeviceCapabilities ProbeCapabilities(IntPtr device)
    {
        var hardwareKey = SoapyMarshal.ReadOwnedString(SoapyNative.GetHardwareKey(device)) ?? "unknown";

        var frequencyRanges = SoapyMarshal.ReadRangeList(
            SoapyNative.GetFrequencyRange(device, SoapyDirection.Rx, RxChannel, out var freqCount), freqCount);

        var sampleRates = SoapyMarshal.ReadDoubleList(
            SoapyNative.ListSampleRates(device, SoapyDirection.Rx, RxChannel, out var rateCount), rateCount);

        var sampleRateRanges = SoapyMarshal.ReadRangeList(
            SoapyNative.GetSampleRateRange(device, SoapyDirection.Rx, RxChannel, out var rangeCount), rangeCount);

        var antennas = SoapyMarshal.ReadStringList(
            SoapyNative.ListAntennas(device, SoapyDirection.Rx, RxChannel, out var antennaCount), antennaCount);

        var gainNames = SoapyMarshal.ReadStringList(
            SoapyNative.ListGains(device, SoapyDirection.Rx, RxChannel, out var gainCount), gainCount);

        var overallGain = SoapyNative.GetGainRange(device, SoapyDirection.Rx, RxChannel);

        return new RadioDeviceCapabilities
        {
            HardwareKey = hardwareKey,
            FrequencyRange = frequencyRanges.Length > 0
                ? new ValueRange(frequencyRanges.Min(r => r.Minimum), frequencyRanges.Max(r => r.Maximum))
                : new ValueRange(0, 0),
            SampleRates = sampleRates,
            SampleRateRanges = [.. sampleRateRanges.Select(r => new ValueRange(r.Minimum, r.Maximum, r.Step))],
            Antennas = antennas,
            GainElements = [.. gainNames.Select(name => new GainElement(name, new ValueRange(overallGain.Minimum, overallGain.Maximum, overallGain.Step)))],
            OverallGainRange = new ValueRange(overallGain.Minimum, overallGain.Maximum, overallGain.Step),
            SupportsAutomaticGain = SoapyNative.HasGainMode(device, SoapyDirection.Rx, RxChannel),
            SupportsDcOffsetCorrection = SoapyNative.HasDcOffsetMode(device, SoapyDirection.Rx, RxChannel),
            MinimumUsableSampleRate = RadioDeviceCapabilities.MinimumUsableSampleRateFor(hardwareKey),
        };
    }
}
