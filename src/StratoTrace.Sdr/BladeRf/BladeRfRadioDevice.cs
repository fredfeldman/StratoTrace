using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Core;

namespace StratoTrace.Sdr.BladeRf;

/// <summary>
/// A bladeRF (x40/x115 or 2.0 micro) through libbladeRF's synchronous interface, ported from
/// HackRFTools. A reader thread pulls 16-bit samples (12 bits used, ±2048 full scale). Gain is the
/// library's overall RX gain in dB; automatic gain is the board's own (the FPGA AGC on the
/// x40/x115, the AD9361's on the 2.0 micro). Receive only, on RX1, or RX2 on the 2.0 micro.
/// </summary>
internal sealed unsafe class BladeRfRadioDevice : IRadioDevice
{
    private const uint BlockSamples = 16_384;

    // Each read waits up to 1 s, so five timeouts in a row is five seconds without samples.
    private const int TimeoutsBeforeFailing = 5;
    private const int ErrorsBeforeFailing = 3;

    private static readonly double[] Rates = [2e6, 3e6, 4e6, 5e6, 6e6, 8e6, 10e6];

    private readonly ILogger _logger;
    private readonly Channel<IqBlock> _samples;
    private readonly Lock _lock = new();
    private IntPtr _device;
    private Thread? _reader;
    private volatile bool _run;
    private double _frequency = 403e6;
    private double _rate = 2e6;
    private int _gain = 30;
    private bool _agc;
    private bool _biasTee;

    // BLADERF_CHANNEL_RX(0) for RX1, BLADERF_CHANNEL_RX(1) for RX2.
    private int _channel = BladeRfApi.Rx0;
    private long _sampleIndex;

    public BladeRfRadioDevice(RadioDeviceInfo info, string serial, ILogger? logger)
    {
        Info = info;
        _logger = logger ?? NullLogger.Instance;
        _samples = Channel.CreateBounded<IqBlock>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        BladeRfApi.Load();
        IntPtr device;
        var identifier = Encoding.ASCII.GetBytes(serial.Length > 0 ? $"*:serial={serial}\0" : "\0");
        int result;
        fixed (byte* id = identifier)
        {
            result = BladeRfApi.Open(&device, serial.Length > 0 ? id : null);
        }

        if (result < 0)
        {
            throw new SoapyException(result == BladeRfApi.ErrNoDev
                ? "No bladeRF found. Check its USB cable, that Nuand's bladeRF driver is installed, and that no " +
                  "other program (bladeRF-cli, SDR#, GNU Radio) has it open."
                : $"The bladeRF could not be opened: {BladeRfApi.Error(result)} ({result}). A bladeRF x40/x115 " +
                  "loads its FPGA from Nuand's install folder; reinstall the bladeRF software if the image is missing.");
        }

        _device = device;
        Board = Marshal.PtrToStringUTF8((IntPtr)BladeRfApi.GetBoardName(_device)) ?? string.Empty;
        var micro = Board == "bladerf2";
        var frequencies = BladeRfApi.GetRange(BladeRfApi.GetFrequencyRange, _device, micro ? 47e6 : 237.5e6, micro ? 6e9 : 3.8e9);
        var gains = BladeRfApi.GetRange(BladeRfApi.GetGainRange, _device, 0, 60);
        BladeRfApi.SetGainMode(_device, _channel, BladeRfApi.GainManual);

        Capabilities = new RadioDeviceCapabilities
        {
            HardwareKey = BladeRfApi.ModelName(Board),
            FrequencyRange = frequencies,
            SampleRates = Rates,
            GainElements = [new GainElement("RX", new ValueRange(gains.Minimum, gains.Maximum, 1))],
            OverallGainRange = new ValueRange(gains.Minimum, gains.Maximum, 1),
            SupportsAutomaticGain = true,

            // RX1 and RX2 on the 2.0 micro, one RX port on the x40/x115.
            Antennas = micro ? ["RX1", "RX2"] : ["RX"],
        };
    }

    /// <summary>"bladerf1" (x40/x115) or "bladerf2" (2.0 micro).</summary>
    public string Board { get; }

    public RadioDeviceInfo Info { get; }

    public RadioDeviceCapabilities Capabilities { get; }

    public bool IsStreaming => _run;

    public double CenterFrequency => _frequency;

    public double SampleRate => _rate;

    public ChannelReader<IqBlock> Samples => _samples.Reader;

    private IntPtr Device => _device != IntPtr.Zero ? _device : throw new ObjectDisposedException(Info.Label);

    public void SetCenterFrequency(double hertz)
    {
        var range = Capabilities.FrequencyRange;
        if (hertz < range.Minimum || hertz > range.Maximum)
        {
            throw new SoapyException(
                $"The {BladeRfApi.ModelName(Board)} tunes {range.Minimum / 1e6:0.#} to {range.Maximum / 1e6:0} MHz.");
        }

        BladeRfApi.Check(BladeRfApi.SetFrequency(Device, _channel, (ulong)Math.Round(hertz)), "bladerf_set_frequency");
        _frequency = hertz;
    }

    public void SetSampleRate(double samplesPerSecond)
    {
        uint actual;
        BladeRfApi.Check(
            BladeRfApi.SetSampleRate(Device, _channel, (uint)Math.Round(samplesPerSecond), &actual),
            "bladerf_set_sample_rate");
        _rate = actual;

        // The analogue filter a little narrower than the rate; the library rounds to what the board has.
        var range = BladeRfApi.GetRange(BladeRfApi.GetBandwidthRange, Device, 1.5e6, 28e6);
        var bandwidth = (uint)Math.Clamp(actual * 0.8, range.Minimum, range.Maximum);
        uint set;
        BladeRfApi.Check(BladeRfApi.SetBandwidth(Device, _channel, bandwidth, &set), "bladerf_set_bandwidth");
    }

    /// <summary>
    /// Receive from RX1 or RX2 (2.0 micro). The stream moves to the other channel: it stops, the
    /// rate, frequency, gain, AGC and bias-T are set on the new channel, and receiving carries on.
    /// </summary>
    public void SetAntenna(string antenna)
    {
        var channel = antenna == "RX2" && Board == "bladerf2" ? BladeRfApi.Rx1 : BladeRfApi.Rx0;
        if (channel == _channel)
        {
            return;
        }

        lock (_lock)
        {
            var streaming = _run;
            StopAsync();
            var biasTee = _biasTee;
            if (biasTee)
            {
                WriteDriverSetting(DriverSettings.BladeRf.BiasTee, "false");
            }

            _channel = channel;
            SetSampleRate(_rate);
            SetCenterFrequency(_frequency);
            SetAutomaticGain(_agc);
            if (biasTee)
            {
                WriteDriverSetting(DriverSettings.BladeRf.BiasTee, "true");
            }

            if (streaming)
            {
                StartAsync();
            }
        }

        _logger.LogInformation("{Device} now receiving on {Antenna}", Info.Label, antenna);
    }

    public void SetGain(double decibels)
    {
        var range = Capabilities.OverallGainRange;
        _gain = (int)Math.Round(Math.Clamp(decibels, range.Minimum, range.Maximum));
        if (!_agc)
        {
            BladeRfApi.Check(BladeRfApi.SetGain(Device, _channel, _gain), "bladerf_set_gain");
        }
    }

    public void SetGain(string element, double decibels) => SetGain(decibels);

    public void SetAutomaticGain(bool enabled)
    {
        _agc = enabled;
        BladeRfApi.Check(
            BladeRfApi.SetGainMode(Device, _channel, enabled ? BladeRfApi.GainDefault : BladeRfApi.GainManual),
            "bladerf_set_gain_mode");
        if (!enabled)
        {
            BladeRfApi.Check(BladeRfApi.SetGain(Device, _channel, _gain), "bladerf_set_gain");
        }
    }

    public void SetFrequencyCorrection(double partsPerMillion)
    {
        // The bladeRF trims its VCTCXO with a DAC, factory-calibrated; there is no ppm setting.
        if (partsPerMillion != 0)
        {
            _logger.LogWarning("The bladeRF has no frequency correction setting; PPM {Ppm} is not applied", partsPerMillion);
        }
    }

    public void WriteDriverSetting(string key, string value)
    {
        if (key != DriverSettings.BladeRf.BiasTee)
        {
            _logger.LogDebug("bladeRF: setting {Key} is not supported", key);
            return;
        }

        var on = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        if (Board != "bladerf2" || BladeRfApi.SetBiasTee == null)
        {
            if (on)
            {
                _logger.LogWarning("Only the bladeRF 2.0 micro has a bias-T");
            }

            _biasTee = false;
            return;
        }

        BladeRfApi.Check(BladeRfApi.SetBiasTee(Device, _channel, (byte)(on ? 1 : 0)), "bladerf_set_bias_tee");
        _biasTee = on;
    }

    public string? ReadDriverSetting(string key) =>
        key == DriverSettings.BladeRf.BiasTee ? (_biasTee ? "true" : "false") : null;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_run)
            {
                return Task.CompletedTask;
            }

            BladeRfApi.Check(
                BladeRfApi.SyncConfig(Device, BladeRfApi.LayoutRxX1, BladeRfApi.FormatSc16Q11, 16, BlockSamples, 8, 3500),
                "bladerf_sync_config");
            BladeRfApi.Check(BladeRfApi.EnableModule(Device, _channel, 1), "bladerf_enable_module");
            _run = true;
            _reader = new Thread(ReadLoop)
            {
                IsBackground = true,
                Name = "bladeRF RX",
                Priority = ThreadPriority.AboveNormal,
            };
            _reader.Start();
        }

        _logger.LogInformation(
            "Streaming from {Device} at {Frequency:N0} Hz / {SampleRate:N0} S/s",
            Info.Label, CenterFrequency, SampleRate);
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        lock (_lock)
        {
            if (!_run && _reader is null)
            {
                return Task.CompletedTask;
            }

            _run = false;
            _reader?.Join(3000);
            _reader = null;
            if (_device != IntPtr.Zero)
            {
                BladeRfApi.EnableModule(_device, _channel, 0);
            }
        }

        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        StopAsync();
        lock (_lock)
        {
            if (_device != IntPtr.Zero)
            {
                // Error codes only: safe to call when the board has been unplugged.
                BladeRfApi.Close(_device);
                _device = IntPtr.Zero;
            }
        }

        _samples.Writer.TryComplete();
        while (_samples.Reader.TryRead(out var block))
        {
            block.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    private void ReadLoop()
    {
        const float scale = 1f / 2048f;
        var raw = new short[2 * BlockSamples];
        var timeouts = 0;
        var errors = 0;

        while (_run)
        {
            int result;
            fixed (short* buffer = raw)
            {
                result = BladeRfApi.SyncRx(_device, buffer, BlockSamples, null, 1000);
            }

            if (!_run)
            {
                break;
            }

            if (result < 0)
            {
                // A timeout now and then is survivable; a run of them, or of errors, means the board is gone.
                var timedOut = result == BladeRfApi.ErrTimeout;
                if (timedOut ? ++timeouts >= TimeoutsBeforeFailing : ++errors >= ErrorsBeforeFailing)
                {
                    Fail(timedOut
                        ? $"No samples from the bladeRF for {TimeoutsBeforeFailing} s: it was unplugged, or its driver stopped"
                        : $"The bladeRF stopped: {BladeRfApi.Error(result)} ({result})");
                    break;
                }

                continue;
            }

            timeouts = 0;
            errors = 0;
            var block = IqBlock.Rent((int)BlockSamples, _sampleIndex, _rate, _frequency);
            var span = block.WritableSpan;
            for (var i = 0; i < BlockSamples; i++)
            {
                span[i] = new Complex32(raw[2 * i] * scale, raw[(2 * i) + 1] * scale);
            }

            _sampleIndex += BlockSamples;
            if (!_samples.Writer.TryWrite(block))
            {
                block.Dispose();
            }
        }
    }

    private void Fail(string message)
    {
        _logger.LogError("{Message}", message);
        _run = false;
        _samples.Writer.TryComplete(new SoapyException(message));
    }
}
