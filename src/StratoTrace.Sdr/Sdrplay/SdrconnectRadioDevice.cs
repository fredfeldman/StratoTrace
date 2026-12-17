using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Core;

namespace StratoTrace.Sdr.Sdrplay;

/// <summary>
/// An SDRplay RSP through SDRconnect, SDRplay's own program, instead of the SDRplay API service;
/// ported from HackRFTools. SDRconnect talks to the RSP over USB itself, which on some PCs is
/// steadier than the API service (that one can lose the radio after half a minute, with
/// "bridge_SetRegister(0x08) Error"). Its headless engine is started hidden on a free local port and
/// driven over its public WebSocket API (1.0.4): JSON messages set the frequency, sample rate, LNA
/// state and antenna, and binary messages of type 2 carry the IQ at the full sample rate as
/// interleaved little-endian 16-bit integers. The engine runs in a job object, so Windows ends it
/// with StratoTrace even after a crash, and it is ended when this device is disposed. That also
/// makes a dropout easy to recover from: a fresh engine starts with a clean slate.
/// </summary>
/// <remarks>SDRconnect sets the IF gain itself; its WebSocket API has no IF gain control.</remarks>
internal sealed class SdrconnectRadioDevice : IRadioDevice
{
    private const int BlockSamples = 16_384;
    private const int IqPrimary = 2;
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(5);
    private static readonly double[] Rates = [2e6, 3e6, 4e6, 5e6, 6e6, 8e6, 10e6];

    private readonly ILogger _logger;
    private readonly Channel<IqBlock> _samples;
    private readonly Process _engine;
    private readonly IntPtr _job;
    private readonly Thread _receiver;
    private readonly Lock _sendLock = new();
    private readonly Dictionary<string, string> _properties = [];
    private readonly ManualResetEventSlim _propertyChanged = new();
    private readonly Timer _watchdog;
    private ClientWebSocket _socket = new();
    private string[] _antennas = [];
    private volatile bool _streaming;
    private volatile bool _lost;
    private int _disposed;

    // SDRconnect ignores device settings while its stream is paused, so they are kept and sent again on Start.
    private double _frequency = 403e6;
    private double _rate = 2e6;
    private int _lnaWanted;
    private string? _antenna;

    // Written only on the receive thread.
    private IqBlock? _block;
    private int _fill;
    private long _sampleIndex;
    private long _lastSampleTicks;

    /// <summary>Where SDRconnect's headless engine is installed, or null.</summary>
    public static string? HeadlessExe
    {
        get
        {
            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"C:\Program Files" })
            {
                var path = Path.Combine(root, "SDRplay", "SDRconnect", "SDRconnect_headless.exe");
                if (File.Exists(path))
                {
                    return path;
                }
            }

            return null;
        }
    }

    public static bool IsInstalled => HeadlessExe is not null;

    /// <summary>Starts the engine, connects, and opens the RSP with <paramref name="serial"/> (or the first). Takes a few seconds.</summary>
    public SdrconnectRadioDevice(RadioDeviceInfo info, string serial, ILogger? logger)
    {
        Info = info;
        _logger = logger ?? NullLogger.Instance;
        _samples = Channel.CreateBounded<IqBlock>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

        var exe = HeadlessExe ?? throw new SoapyException("SDRconnect is not installed (SDRconnect_headless.exe not found).");
        var port = FreePort();
        _job = Job.KillOnClose();
        _engine = new Process
        {
            StartInfo = new ProcessStartInfo(exe, $"--websocket_port={port}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(exe)!,
            },
        };
        _engine.OutputDataReceived += (_, _) => { };
        _engine.ErrorDataReceived += (_, _) => { };

        try
        {
            _engine.Start();
            Job.Add(_job, _engine); // The engine goes with this program, even if it crashes.
            _engine.BeginOutputReadLine();
            _engine.BeginErrorReadLine();

            // The WebSocket server comes up a moment after the process starts.
            var clock = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    _socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), CancellationToken.None).GetAwaiter().GetResult();
                    break;
                }
                catch (WebSocketException) when (clock.ElapsedMilliseconds < 10_000 && !_engine.HasExited)
                {
                    Thread.Sleep(250);
                    _socket.Dispose();
                    _socket = new ClientWebSocket();
                }
            }

            _receiver = new Thread(ReceiveLoop) { IsBackground = true, Name = "SDRconnect receive", Priority = ThreadPriority.AboveNormal };
            _receiver.Start();

            // The device list starts as "Refreshing...".
            var devices = WaitFor("valid_devices", v => v.Length > 0 && !v.StartsWith("Refreshing", StringComparison.Ordinal), 8000, ask: true)
                ?? throw new SoapyException("SDRconnect did not list its devices.");
            var rsps = devices.Split(',').Select(d => d.Trim()).Where(d => d.StartsWith("RSP", StringComparison.OrdinalIgnoreCase)).ToArray();
            var device = rsps.FirstOrDefault(d => serial.Length > 0 && d.Contains(serial, StringComparison.OrdinalIgnoreCase))
                ?? rsps.FirstOrDefault()
                ?? throw new SoapyException(
                    "SDRconnect found no RSP. Check the USB cable, and close any other program using the RSP " +
                    "(SDRconnect, SDRuno, ...).");

            var open = device.LastIndexOf('(');
            var close = device.LastIndexOf(')');
            Serial = open >= 0 && close > open ? device[(open + 1)..close] : string.Empty;
            HwVer = SdrplayApi.ModelOf(open > 0 ? device[..open].Trim() : device);
            // Selecting the radio starts the engine's stream, and its audio with it: mute it first,
            // and again once the radio is open, so not even a moment of it plays.
            MuteEngineAudio();
            Send(Serial.Length > 0 ? "selected_device_serial" : "selected_device", string.Empty, Serial.Length > 0 ? Serial : "0");
            if (WaitFor("can_control", v => v == "true", 10_000) is null)
            {
                throw new SoapyException($"SDRconnect could not open the {SdrplayApi.ModelName(HwVer)}. Is another program using it?");
            }

            MuteEngineAudio();

            // It starts streaming on selection: hold it until Start.
            Send("device_stream_enable", string.Empty, "false");
            var antennas = WaitFor("valid_antennas", v => v.Length > 0, 2000, ask: true);
            _antennas = antennas is null
                ? SdrplayApi.Antennas(HwVer)
                : antennas.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        catch
        {
            Shutdown();
            throw;
        }

        var maxLna = SdrplayApi.MaxLnaStateAny(HwVer);
        Capabilities = new RadioDeviceCapabilities
        {
            HardwareKey = $"SDRplay {SdrplayApi.ModelName(HwVer)} (SDRconnect)",
            FrequencyRange = new ValueRange(1_000, SdrplayApiRadioDevice.MaxHz),
            SampleRates = Rates,
            Antennas = _antennas,
            GainElements = [new GainElement("LNA", new ValueRange(0, maxLna, 1))],
            OverallGainRange = new ValueRange(0, SdrplayGain.Maximum(maxLna, hasIfGain: false), 1),

            // The IF gain is always automatic: SDRconnect sets it itself.
            SupportsAutomaticGain = true,
            SupportsDcOffsetCorrection = true,
        };

        _watchdog = new Timer(_ => CheckForStall(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    public byte HwVer { get; }

    public string Serial { get; } = string.Empty;

    public RadioDeviceInfo Info { get; }

    public RadioDeviceCapabilities Capabilities { get; }

    public bool IsStreaming => _streaming;

    public double CenterFrequency => _frequency;

    public double SampleRate => _rate;

    public ChannelReader<IqBlock> Samples => _samples.Reader;

    public void SetCenterFrequency(double hertz)
    {
        if (hertz is < 1_000 or > SdrplayApiRadioDevice.MaxHz)
        {
            throw new SoapyException($"The SDRplay tunes 1 kHz to 2 GHz; {hertz / 1e6:0.###} MHz is out of its range.");
        }

        _frequency = Math.Round(hertz);
        Set("device_center_frequency", _frequency.ToString("0", CultureInfo.InvariantCulture));
        SendLna();
    }

    public void SetSampleRate(double samplesPerSecond)
    {
        _rate = Math.Clamp(samplesPerSecond, 2e6, 10e6);
        Set("device_sample_rate", _rate.ToString("0", CultureInfo.InvariantCulture));
    }

    public void SetAntenna(string antenna)
    {
        if (_antennas.Contains(antenna))
        {
            _antenna = antenna;
            Set("active_antenna", antenna);
        }
    }

    public void SetGain(double decibels)
    {
        _lnaWanted = SdrplayGain.FromSlider(decibels, SdrplayApi.MaxLnaStateAny(HwVer), hasIfGain: false).LnaState;
        SendLna();
    }

    public void SetGain(string element, double decibels)
    {
        if (string.Equals(element, "LNA", StringComparison.OrdinalIgnoreCase))
        {
            _lnaWanted = (int)Math.Round(Math.Max(0, decibels));
            SendLna();
        }
    }

    /// <summary>SDRconnect always sets the IF gain itself, so there is nothing to switch.</summary>
    public void SetAutomaticGain(bool enabled)
    {
    }

    public void SetFrequencyCorrection(double partsPerMillion)
    {
        if (partsPerMillion != 0)
        {
            _logger.LogWarning("SDRconnect's WebSocket API has no frequency correction; {Ppm} ppm is not applied", partsPerMillion);
        }
    }

    /// <summary>SDRconnect's WebSocket API offers none of the driver settings, the bias-T included.</summary>
    public void WriteDriverSetting(string key, string value) =>
        _logger.LogDebug("SDRconnect: setting {Key} is not available through its WebSocket API", key);

    public string? ReadDriverSetting(string key) => key == DriverSettings.SdrPlay.BiasTee ? "false" : null;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (_lost)
        {
            throw new SoapyException("SDRconnect is no longer running.");
        }

        return Task.Run(
            () =>
            {
                lock (_properties)
                {
                    _properties.Remove("started");
                }

                Volatile.Write(ref _lastSampleTicks, Stopwatch.GetTimestamp());
                MuteEngineAudio();
                Send("device_stream_enable", string.Empty, "true");
                WaitFor("started", v => v == "true", 3000);
                SilenceEngineAudio();
                Set("device_sample_rate", _rate.ToString("0", CultureInfo.InvariantCulture));
                Set("device_center_frequency", _frequency.ToString("0", CultureInfo.InvariantCulture));
                SendLna();
                if (_antenna is not null)
                {
                    Set("active_antenna", _antenna);
                }

                Send("iq_stream_enable", string.Empty, "true");
                _streaming = true;
                _logger.LogInformation(
                    "Streaming from {Device} through SDRconnect at {Frequency:N0} Hz / {SampleRate:N0} S/s",
                    Info.Label, _frequency, _rate);
            },
            cancellationToken);
    }

    public Task StopAsync()
    {
        if (_streaming)
        {
            _streaming = false;
            Send("iq_stream_enable", string.Empty, "false");
            Send("device_stream_enable", string.Empty, "false");
        }

        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        Shutdown();
        _receiver?.Join(2000);

        _samples.Writer.TryComplete();
        while (_samples.Reader.TryRead(out var block))
        {
            block.Dispose();
        }

        _block?.Dispose();
        _block = null;
    }

    private void SendLna()
    {
        var state = Math.Min(_lnaWanted, SdrplayApi.MaxLnaState(HwVer, _frequency));
        Set("lna_state", state.ToString(CultureInfo.InvariantCulture));
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private void Send(string eventType, string property, string value)
    {
        if (_lost || _socket.State != WebSocketState.Open)
        {
            return;
        }

        var json = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["event_type"] = eventType,
            ["property"] = property,
            ["value"] = value,
        });

        lock (_sendLock)
        {
            try
            {
                _socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None)
                    .GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
            {
                Fail("The connection to SDRconnect closed");
            }
        }
    }

    private void Set(string property, string value) => Send("set_property", property, value);

    private void MuteEngineAudio()
    {
        Set("audio_mute", "true");
        Set("audio_volume_percent", "0");
    }

    /// <summary>
    /// SDRconnect's engine demodulates its VFO and plays the result on the default sound device,
    /// which nobody asked for here: StratoTrace only wants the IQ, and plays a sonde itself when
    /// Listen is ticked. Mute it, and turn its volume to zero in case the mute isn't honoured.
    /// </summary>
    private void SilenceEngineAudio()
    {
        MuteEngineAudio();
        // The engine applies them a moment later, and answers with the old values until then.
        var mute = WaitFor("audio_mute", v => v == "true", 3000, ask: true);
        var volume = WaitFor("audio_volume_percent", v => v == "0", 1000, ask: true);
        if (mute == "true" || volume == "0")
        {
            _logger.LogInformation("SDRconnect's own audio is off (mute {Mute}, volume {Volume})", mute ?? "?", volume ?? "?");
        }
        else
        {
            _logger.LogWarning(
                "SDRconnect may still play audio: it reports mute {Mute}, volume {Volume}", mute ?? "no answer", volume ?? "no answer");
        }
    }

    /// <summary>Waits until a property has a value <paramref name="accept"/> takes; null on time-out.</summary>
    private string? WaitFor(string property, Func<string, bool> accept, int milliseconds, bool ask = false)
    {
        var clock = Stopwatch.StartNew();
        long lastAsk = -1000;
        while (clock.ElapsedMilliseconds < milliseconds && !_lost)
        {
            lock (_properties)
            {
                if (_properties.TryGetValue(property, out var value) && accept(value))
                {
                    return value;
                }
            }

            if (ask && clock.ElapsedMilliseconds - lastAsk >= 500)
            {
                lastAsk = clock.ElapsedMilliseconds;
                Send("get_property", property, string.Empty);
            }

            _propertyChanged.Wait(100);
            _propertyChanged.Reset();
        }

        return null;
    }

    private void ReceiveLoop()
    {
        var chunk = new byte[1 << 16];
        var message = new byte[1 << 20];
        try
        {
            while (_disposed == 0 && _socket.State == WebSocketState.Open)
            {
                var length = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    result = _socket.ReceiveAsync(chunk.AsMemory(), CancellationToken.None).AsTask().GetAwaiter().GetResult();
                    if (length + result.Count > message.Length)
                    {
                        Array.Resize(ref message, Math.Max(message.Length * 2, length + result.Count));
                    }

                    Buffer.BlockCopy(chunk, 0, message, length, result.Count);
                    length += result.Count;
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    OnBinary(message, length);
                }
                else
                {
                    OnText(Encoding.UTF8.GetString(message, 0, length));
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException or IOException)
        {
        }

        if (_disposed == 0)
        {
            Fail(_engine.HasExited ? "The SDRconnect engine exited" : "The connection to SDRconnect closed");
        }
    }

    private void OnBinary(byte[] message, int length)
    {
        if (length < 6 || (message[0] | (message[1] << 8)) != IqPrimary || !_streaming)
        {
            return;
        }

        Volatile.Write(ref _lastSampleTicks, Stopwatch.GetTimestamp());
        const float scale = 1f / 32768f;
        var count = (length - 2) / 4;
        var source = MemoryMarshal.Cast<byte, short>(message.AsSpan(2, count * 4));
        for (var i = 0; i < count; i++)
        {
            _block ??= IqBlock.Rent(BlockSamples, _sampleIndex, _rate, _frequency);
            _block.WritableSpan[_fill] = new Complex32(source[2 * i] * scale, source[(2 * i) + 1] * scale);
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

    private void OnText(string json)
    {
        string property;
        string value;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            property = root.TryGetProperty("property", out var p) ? p.GetString() ?? string.Empty : string.Empty;
            value = root.TryGetProperty("value", out var v)
                ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : v.ToString())
                : string.Empty;
        }
        catch (JsonException)
        {
            return;
        }

        if (property == "overload" && value == "true")
        {
            _logger.LogDebug("SDRplay ADC overload (SDRconnect)");
        }

        lock (_properties)
        {
            _properties[property] = value;
        }

        _propertyChanged.Set();
    }

    private void CheckForStall()
    {
        if (!_streaming || _disposed != 0)
        {
            return;
        }

        if (Stopwatch.GetElapsedTime(Volatile.Read(ref _lastSampleTicks)) >= StallTimeout)
        {
            Fail($"No samples from the SDRplay for {StallTimeout.TotalSeconds:0} s: it was unplugged, or SDRconnect lost it");
        }
    }

    private void Fail(string message)
    {
        if (_lost || _disposed != 0)
        {
            return;
        }

        _lost = true;
        _streaming = false;
        _logger.LogError("{Message}", message);
        _samples.Writer.TryComplete(new SoapyException(message));
    }

    private void Shutdown()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _watchdog?.Dispose();
        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var timeout = new CancellationTokenSource(1000);
                _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, timeout.Token).GetAwaiter().GetResult();
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
        }

        _socket.Dispose();
        try
        {
            if (!_engine.HasExited)
            {
                _engine.Kill();
                _engine.WaitForExit(3000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }

        _engine.Dispose();
        Job.Close(_job);
    }

    /// <summary>A Windows job object that ends its processes when this program ends, however it ends.</summary>
    private static class Job
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimit
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimit
        {
            public BasicLimit Basic;
            public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

#pragma warning disable SYSLIB1054 // Plain DllImport, as in SdrplayService.
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(IntPtr job, int informationClass, ref ExtendedLimit info, int size);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
#pragma warning restore SYSLIB1054

        public static IntPtr KillOnClose()
        {
            var job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
            {
                return job;
            }

            var info = new ExtendedLimit { Basic = new BasicLimit { LimitFlags = 0x2000 } }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            SetInformationJobObject(job, 9, ref info, Marshal.SizeOf<ExtendedLimit>());       // JobObjectExtendedLimitInformation
            return job;
        }

        public static void Add(IntPtr job, Process process)
        {
            if (job != IntPtr.Zero)
            {
                AssignProcessToJobObject(job, process.Handle);
            }
        }

        public static void Close(IntPtr job)
        {
            if (job != IntPtr.Zero)
            {
                CloseHandle(job);
            }
        }
    }
}
