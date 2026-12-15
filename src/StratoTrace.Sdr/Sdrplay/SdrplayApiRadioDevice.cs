using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Core;

namespace StratoTrace.Sdr.Sdrplay;

/// <summary>
/// An SDRplay RSP (RSP1, 1A, 1B, 2, duo in single-tuner mode, dx, dx-R2) through the SDRplay API v3,
/// ported from HackRFTools. Zero IF, 2-10 MS/s, 1 kHz-2 GHz. Gains: the LNA state and the IF gain
/// (see <see cref="SdrplayGain"/>), or the API's IF AGC. Receive only.
/// </summary>
internal sealed unsafe class SdrplayApiRadioDevice : IRadioDevice
{
    public const double MaxHz = 2e9;

    // The API delivers small packets (about 1000 samples); they are gathered into blocks.
    private const int BlockSamples = 16_384;

    // An unplugged radio is reported by an event, but a radio the service has lost just goes quiet.
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(5);

    private static readonly double[] Rates = [2e6, 3e6, 4e6, 5e6, 6e6, 8e6, 10e6];

    private readonly ILogger _logger;
    private readonly Channel<IqBlock> _samples;
    private readonly SdrplayApi.DeviceT* _dev;
    private readonly SdrplayApi.CallbackFnsT* _callbacks;
    private readonly SdrplayApi.DeviceParamsT* _params;
    private readonly Lock _updateLock = new();
    private readonly Timer _watchdog;
    private GCHandle _self;
    private volatile bool _streaming;
    private int _disposed;
    private bool _agc;
    private int _lnaWanted;
    private int _ifGain = 20;
    private bool _biasTee;

    // Written only on the API's stream thread.
    private IqBlock? _block;
    private int _fill;
    private long _sampleIndex;
    private long _lastSampleTicks;

    public SdrplayApiRadioDevice(RadioDeviceInfo info, string serial, ILogger? logger)
    {
        Info = info;
        _logger = logger ?? NullLogger.Instance;
        _samples = Channel.CreateBounded<IqBlock>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        SdrplayApi.OpenApi();
        _dev = (SdrplayApi.DeviceT*)NativeMemory.AllocZeroed((nuint)sizeof(SdrplayApi.DeviceT));
        var selected = false;
        try
        {
            var devices = stackalloc SdrplayApi.DeviceT[16];
            uint count = 0;
            SdrplayApi.LockDeviceApi();
            try
            {
                SdrplayApi.Check(SdrplayApi.GetDevices(devices, &count, 16), "sdrplay_api_GetDevices");
                var index = -1;
                for (var i = 0; i < count; i++)
                {
                    if (serial.Length == 0 || SdrplayApi.Serial(&devices[i]) == serial)
                    {
                        index = i;
                        break;
                    }
                }

                if (index < 0)
                {
                    throw new SoapyException(
                        $"The SDRplay {serial} isn't free: check its USB cable, and close any other program using " +
                        "it (SDRconnect, SDRuno, ...). The API only offers radios that are free.");
                }

                *_dev = devices[index];
                if (_dev->HwVer == SdrplayApi.RspDuo)
                {
                    _dev->Tuner = SdrplayApi.TunerA;
                    _dev->RspDuoMode = SdrplayApi.RspDuoSingleTuner;
                }

                SdrplayApi.Check(SdrplayApi.SelectDevice(_dev), "sdrplay_api_SelectDevice");
                selected = true;
            }
            finally
            {
                SdrplayApi.UnlockDeviceApi();
            }

            SdrplayApi.DeviceParamsT* deviceParams;
            SdrplayApi.Check(SdrplayApi.GetDeviceParams(_dev->Dev, &deviceParams), "sdrplay_api_GetDeviceParams");
            if (deviceParams == null || deviceParams->DevParams == null || deviceParams->RxA == null)
            {
                throw new SoapyException("The SDRplay API returned no device parameters.");
            }

            _params = deviceParams;
            HwVer = _dev->HwVer;

            // Zero IF, no decimation, DC and IQ correction on, manual gain.
            var rx = _params->RxA;
            _params->DevParams->FsFreq.FsHz = 2e6;
            rx->Tuner.IfType = 0;
            rx->Tuner.BwType = 1536;
            rx->Tuner.LoMode = 1;
            rx->Tuner.Gain.MinGr = 20;
            rx->Tuner.Gain.GRdB = 59 - _ifGain;
            rx->Tuner.Gain.LnaState = 0;
            rx->Tuner.RfFreq.RfHz = 403e6;
            rx->Ctrl.Decimation.Enable = 0;
            rx->Ctrl.DcOffset.DcEnable = 1;
            rx->Ctrl.DcOffset.IqEnable = 1;
            rx->Ctrl.Agc.Enable = 0;
            rx->Ctrl.Agc.SetPointDbfs = -30;

            _callbacks = (SdrplayApi.CallbackFnsT*)NativeMemory.AllocZeroed((nuint)sizeof(SdrplayApi.CallbackFnsT));
            _callbacks->StreamA = &OnStream;
            _callbacks->StreamB = &OnStream;
            _callbacks->Event = &OnEvent;
            _self = GCHandle.Alloc(this);
        }
        catch
        {
            if (selected)
            {
                SdrplayApi.ReleaseDevice(_dev);
            }

            NativeMemory.Free(_dev);
            SdrplayApi.Close();
            throw;
        }

        var maxLna = SdrplayApi.MaxLnaStateAny(HwVer);
        Capabilities = new RadioDeviceCapabilities
        {
            HardwareKey = $"SDRplay {SdrplayApi.ModelName(HwVer)} (SDRplay API)",
            FrequencyRange = new ValueRange(1_000, MaxHz),
            SampleRates = Rates,
            Antennas = SdrplayApi.Antennas(HwVer),
            GainElements =
            [
                new GainElement("LNA", new ValueRange(0, maxLna, 1)),
                new GainElement("IF", new ValueRange(0, SdrplayGain.MaxIfGain, 1)),
            ],
            OverallGainRange = new ValueRange(0, SdrplayGain.Maximum(maxLna, hasIfGain: true), 1),
            SupportsAutomaticGain = true,
            SupportsDcOffsetCorrection = true,
        };

        _watchdog = new Timer(_ => CheckForStall(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    public byte HwVer { get; }

    public RadioDeviceInfo Info { get; }

    public RadioDeviceCapabilities Capabilities { get; }

    public bool IsStreaming => _streaming;

    public double CenterFrequency => _params->RxA->Tuner.RfFreq.RfHz;

    public double SampleRate => _params->DevParams->FsFreq.FsHz;

    public ChannelReader<IqBlock> Samples => _samples.Reader;

    public void SetCenterFrequency(double hertz)
    {
        if (hertz is < 1_000 or > MaxHz)
        {
            throw new SoapyException($"The SDRplay tunes 1 kHz to 2 GHz; {hertz / 1e6:0.###} MHz is out of its range.");
        }

        // The number of LNA states depends on the band, and the API refuses a frequency whose band
        // lacks the current state, so the frequency and the (limited) state go in one update.
        _params->RxA->Tuner.RfFreq.RfHz = hertz;
        UpdateGain(SdrplayApi.UpdateTunerFrf, "Set frequency");
    }

    public void SetSampleRate(double samplesPerSecond)
    {
        var rate = Math.Clamp(samplesPerSecond, 2e6, 10e6);
        var bandwidth = rate >= 8e6 ? 8000 : rate >= 7e6 ? 7000 : rate >= 6e6 ? 6000 : rate >= 5e6 ? 5000 : 1536;
        _params->DevParams->FsFreq.FsHz = rate;
        _params->RxA->Tuner.BwType = bandwidth;
        if (_streaming)
        {
            // A new rate and IF bandwidth are most reliably applied by restarting the stream.
            StopStream();
            StartStream();
        }
    }

    public void SetAntenna(string antenna)
    {
        var index = Array.IndexOf(SdrplayApi.Antennas(HwVer), antenna);
        if (index < 0)
        {
            return;
        }

        if (HwVer is SdrplayApi.RspDx or SdrplayApi.RspDxR2)
        {
            _params->DevParams->RspDx.AntennaSel = index;
            Apply(0, SdrplayApi.UpdateExt1RspDxAntenna, "Select antenna");
        }
        else if (HwVer == SdrplayApi.Rsp2)
        {
            _params->RxA->Rsp2.AntennaSel = index == 1 ? 6 : 5; // B : A
            _params->RxA->Rsp2.AmPortSel = index == 2 ? 1 : 0;  // AMPORT_1 = Hi-Z
            Apply(SdrplayApi.UpdateRsp2Antenna | SdrplayApi.UpdateRsp2AmPort, 0, "Select antenna");
        }
    }

    public void SetGain(double decibels)
    {
        var (lna, ifGain) = SdrplayGain.FromSlider(decibels, SdrplayApi.MaxLnaStateAny(HwVer), hasIfGain: true);
        _lnaWanted = lna;
        _ifGain = ifGain;
        if (!_agc)
        {
            _params->RxA->Tuner.Gain.GRdB = 59 - _ifGain;
        }

        UpdateGain(_agc ? 0 : SdrplayApi.UpdateTunerGr, "Set gain");
    }

    public void SetGain(string element, double decibels)
    {
        if (string.Equals(element, "LNA", StringComparison.OrdinalIgnoreCase))
        {
            _lnaWanted = (int)Math.Round(Math.Max(0, decibels));
            UpdateGain(0, "Set LNA state");
        }
        else if (string.Equals(element, "IF", StringComparison.OrdinalIgnoreCase))
        {
            _ifGain = (int)Math.Clamp(Math.Round(decibels), 0, SdrplayGain.MaxIfGain);
            if (!_agc)
            {
                _params->RxA->Tuner.Gain.GRdB = 59 - _ifGain;
                Apply(SdrplayApi.UpdateTunerGr, 0, "Set IF gain");
            }
        }
    }

    /// <summary>The API's IF AGC: 50 Hz loop, -30 dBFS set point, which it accepts at every sample rate.</summary>
    public void SetAutomaticGain(bool enabled)
    {
        _agc = enabled;
        _params->RxA->Ctrl.Agc.Enable = enabled ? 2 : 0;
        _params->RxA->Ctrl.Agc.SetPointDbfs = -30;
        Apply(SdrplayApi.UpdateCtrlAgc, 0, "Set AGC");
        if (!enabled)
        {
            _params->RxA->Tuner.Gain.GRdB = 59 - _ifGain;
            Apply(SdrplayApi.UpdateTunerGr, 0, "Set IF gain");
        }
    }

    public void SetFrequencyCorrection(double partsPerMillion)
    {
        _params->DevParams->Ppm = partsPerMillion;
        Apply(SdrplayApi.UpdateDevPpm, 0, "Set frequency correction");
    }

    public void WriteDriverSetting(string key, string value)
    {
        if (key != DriverSettings.SdrPlay.BiasTee)
        {
            _logger.LogDebug("SDRplay: setting {Key} is not supported through the API", key);
            return;
        }

        _biasTee = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        var on = (byte)(_biasTee ? 1 : 0);
        switch (HwVer)
        {
            case SdrplayApi.RspDx or SdrplayApi.RspDxR2:
                _params->DevParams->RspDx.BiasTEnable = on;
                Apply(0, SdrplayApi.UpdateExt1RspDxBiasT, "Set bias-T");
                break;
            case SdrplayApi.Rsp1a or SdrplayApi.Rsp1b:
                _params->RxA->Rsp1a.BiasTEnable = on;
                Apply(SdrplayApi.UpdateRsp1aBiasT, 0, "Set bias-T");
                break;
            case SdrplayApi.Rsp2:
                _params->RxA->Rsp2.BiasTEnable = on;
                Apply(SdrplayApi.UpdateRsp2BiasT, 0, "Set bias-T");
                break;
            case SdrplayApi.RspDuo:
                _params->RxA->RspDuo.BiasTEnable = on;
                Apply(SdrplayApi.UpdateRspDuoBiasT, 0, "Set bias-T");
                break;
            default:
                _biasTee = false; // The RSP1 has none.
                break;
        }
    }

    public string? ReadDriverSetting(string key) =>
        key == DriverSettings.SdrPlay.BiasTee ? (_biasTee ? "true" : "false") : null;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        StartStream();
        _logger.LogInformation(
            "Streaming from {Device} at {Frequency:N0} Hz / {SampleRate:N0} S/s",
            Info.Label, CenterFrequency, SampleRate);
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        StopStream();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        _watchdog.Dispose();
        StopStream();

        // Plain error codes, unlike SoapySDR's module: safe even when the radio has been unplugged.
        var released = SdrplayApi.ReleaseDevice(_dev);
        if (released != SdrplayApi.Success)
        {
            _logger.LogDebug("sdrplay_api_ReleaseDevice: {Error}", SdrplayApi.ErrorText(released));
        }

        SdrplayApi.Close();
        if (_self.IsAllocated)
        {
            _self.Free();
        }

        NativeMemory.Free(_callbacks);
        NativeMemory.Free(_dev);

        _samples.Writer.TryComplete();
        while (_samples.Reader.TryRead(out var block))
        {
            block.Dispose();
        }

        _block?.Dispose();
        _block = null;
        return ValueTask.CompletedTask;
    }

    private void StartStream()
    {
        if (_streaming)
        {
            return;
        }

        _fill = 0;
        Volatile.Write(ref _lastSampleTicks, Stopwatch.GetTimestamp());

        // The first Init after the device was opened, or soon after another stream ended (the
        // service is still letting go of it), often returns a bare sdrplay_api_Fail. Retry for about
        // 2.5 s before reporting it.
        var error = SdrplayApi.Fail;
        foreach (var wait in (int[])[0, 300, 700, 1500])
        {
            if (wait > 0)
            {
                SdrplayApi.Uninit(_dev->Dev);
                Thread.Sleep(wait);
            }

            error = SdrplayApi.Init(_dev->Dev, _callbacks, (void*)GCHandle.ToIntPtr(_self));
            if (error != SdrplayApi.Fail)
            {
                break;
            }
        }

        if (error != SdrplayApi.Success && SdrplayApi.LastError(_dev) is { } detail)
        {
            throw new SoapyException($"sdrplay_api_Init: {SdrplayApi.ErrorText(error)} ({detail})");
        }

        SdrplayApi.Check(error, "sdrplay_api_Init");
        _streaming = true;
    }

    private void StopStream()
    {
        if (!_streaming)
        {
            return;
        }

        _streaming = false;
        SdrplayApi.Uninit(_dev->Dev);
    }

    private void Apply(int reason, int ext1, string what)
    {
        if (!_streaming)
        {
            return;
        }

        lock (_updateLock)
        {
            SdrplayApi.Check(SdrplayApi.Update(_dev->Dev, SdrplayApi.TunerA, reason, ext1), what);
        }
    }

    /// <summary>
    /// Sets the wanted LNA state, limited to the model's table for the current band, and sends it with
    /// <paramref name="reason"/>. Should the API still find the state out of range, it is lowered until accepted.
    /// </summary>
    private void UpdateGain(int reason, string what)
    {
        lock (_updateLock)
        {
            var gain = &_params->RxA->Tuner.Gain;
            var old = gain->LnaState;
            gain->LnaState = (byte)Math.Min(_lnaWanted, SdrplayApi.MaxLnaState(HwVer, _params->RxA->Tuner.RfFreq.RfHz));
            if (!_streaming)
            {
                return;
            }

            if (reason == 0 || gain->LnaState != old)
            {
                reason |= SdrplayApi.UpdateTunerGr;
            }

            while (true)
            {
                var error = SdrplayApi.Update(_dev->Dev, SdrplayApi.TunerA, reason, 0);
                if (error == SdrplayApi.Success)
                {
                    return;
                }

                if (error != SdrplayApi.OutOfRange || gain->LnaState == 0)
                {
                    SdrplayApi.Check(error, what);
                }

                gain->LnaState--;
                reason |= SdrplayApi.UpdateTunerGr;
            }
        }
    }

    private void CheckForStall()
    {
        if (!_streaming || _disposed != 0)
        {
            return;
        }

        var quiet = Stopwatch.GetElapsedTime(Volatile.Read(ref _lastSampleTicks));
        if (quiet >= StallTimeout)
        {
            var detail = SdrplayApi.LastError(_dev) is { } error ? $" ({error})" : string.Empty;
            Fail($"No samples from the SDRplay for {StallTimeout.TotalSeconds:0} s: it was unplugged, or the " +
                 $"SDRplay API service lost it{detail}");
        }
    }

    private void Fail(string message)
    {
        _logger.LogError("{Message}", message);
        _streaming = false;
        _samples.Writer.TryComplete(new SoapyException(message));
    }

    private void OnSamples(short* xi, short* xq, uint count, bool reset)
    {
        Volatile.Write(ref _lastSampleTicks, Stopwatch.GetTimestamp());
        if (reset)
        {
            // The stream restarted (new rate): drop the partial block.
            _fill = 0;
        }

        const float scale = 1f / 32768f;
        var rate = SampleRate;
        var center = CenterFrequency;
        for (var i = 0; i < count; i++)
        {
            _block ??= IqBlock.Rent(BlockSamples, _sampleIndex, rate, center);
            _block.WritableSpan[_fill] = new Complex32(xi[i] * scale, xq[i] * scale);
            if (++_fill == BlockSamples)
            {
                var full = _block;
                _block = null;
                _fill = 0;
                _sampleIndex += BlockSamples;
                if (!_samples.Writer.TryWrite(full))
                {
                    full.Dispose();
                }
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnStream(short* xi, short* xq, void* streamParams, uint count, uint reset, void* context)
    {
        try
        {
            if (count > 0 && GCHandle.FromIntPtr((IntPtr)context).Target is SdrplayApiRadioDevice device && device._streaming)
            {
                device.OnSamples(xi, xq, count, reset != 0);
            }
        }
        catch
        {
            // Never let an exception cross into native code.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnEvent(int eventId, int tuner, void* eventParams, void* context)
    {
        try
        {
            if (GCHandle.FromIntPtr((IntPtr)context).Target is not SdrplayApiRadioDevice device)
            {
                return;
            }

            switch (eventId)
            {
                case SdrplayApi.EventPowerOverload:
                    // Must be acknowledged, or no further reports come.
                    if (*(int*)eventParams == 0)
                    {
                        device._logger.LogDebug("SDRplay ADC overload");
                    }

                    SdrplayApi.Update(device._dev->Dev, tuner, SdrplayApi.UpdateCtrlOverloadAck, 0);
                    break;
                case SdrplayApi.EventDeviceRemoved:
                    device.Fail("The SDRplay was unplugged");
                    break;
                case SdrplayApi.EventDeviceFailure:
                    var detail = SdrplayApi.LastError(device._dev) is { } error ? $": {error}" : string.Empty;
                    device.Fail($"The SDRplay failed{detail}");
                    break;
            }
        }
        catch
        {
            // Never let an exception cross into native code.
        }
    }
}
