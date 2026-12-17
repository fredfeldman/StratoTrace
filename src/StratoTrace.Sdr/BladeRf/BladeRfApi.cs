using System.Runtime.InteropServices;
using System.Text;

namespace StratoTrace.Sdr.BladeRf;

/// <summary>
/// Bindings for libbladeRF 2.x (bladeRF.dll), ported from HackRFTools. Nuand's Windows installer
/// puts the DLL, the USB driver and the FPGA images (which the library loads into a bladeRF
/// x40/x115 when it is opened) in %ProgramFiles%\bladeRF. One receive channel is used: RX1, or RX2 on the 2.0 micro.
/// </summary>
internal static unsafe class BladeRfApi
{
    public const int Rx0 = 0;          // BLADERF_CHANNEL_RX(0): RX1
    public const int Rx1 = 2;          // BLADERF_CHANNEL_RX(1): RX2, on the 2.0 micro only
    public const int LayoutRxX1 = 0;   // BLADERF_RX_X1
    public const int FormatSc16Q11 = 0; // int16 I/Q, ±2048 full scale
    public const int GainDefault = 0;  // The board's automatic gain
    public const int GainManual = 1;
    public const int ErrTimeout = -6;
    public const int ErrNoDev = -7;
    private const int LogError = 4;

    [StructLayout(LayoutKind.Sequential)]
    public struct Range
    {
        public long Min;
        public long Max;
        public long Step;
        public float Scale;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DevInfo
    {
        public int Backend;
        public fixed byte Serial[33];
        public byte UsbBus;
        public byte UsbAddr;
        public uint Instance;
        public fixed byte Manufacturer[33];
        public fixed byte Product[33];
    }

    public static delegate* unmanaged[Cdecl]<IntPtr*, byte*, int> Open;
    public static delegate* unmanaged[Cdecl]<IntPtr, void> Close;
    public static delegate* unmanaged[Cdecl]<DevInfo**, int> GetDeviceList;
    public static delegate* unmanaged[Cdecl]<DevInfo*, void> FreeDeviceList;
    public static delegate* unmanaged[Cdecl]<IntPtr, byte*> GetBoardName;
    public static delegate* unmanaged[Cdecl]<IntPtr, int, ulong, int> SetFrequency;
    public static delegate* unmanaged[Cdecl]<IntPtr, int, Range**, int> GetFrequencyRange;
    public static delegate* unmanaged[Cdecl]<IntPtr, int, uint, uint*, int> SetSampleRate;
    public static delegate* unmanaged[Cdecl]<IntPtr, int, uint, uint*, int> SetBandwidth;
    public static delegate* unmanaged[Cdecl]<IntPtr, int, Range**, int> GetBandwidthRange;
    public static delegate* unmanaged[Cdecl]<IntPtr, int, int, int> SetGain;
    public static delegate* unmanaged[Cdecl]<IntPtr, int, int, int> SetGainMode;
    public static delegate* unmanaged[Cdecl]<IntPtr, int, Range**, int> GetGainRange;
    public static delegate* unmanaged[Cdecl]<IntPtr, int, int, uint, uint, uint, uint, int> SyncConfig;
    public static delegate* unmanaged[Cdecl]<IntPtr, void*, uint, void*, uint, int> SyncRx;
    public static delegate* unmanaged[Cdecl]<IntPtr, int, byte, int> EnableModule;
    public static delegate* unmanaged[Cdecl]<int, byte*> StrError;

    /// <summary>bladerf_set_bias_tee: only the bladeRF 2.0 micro has one; null in older libraries.</summary>
    public static delegate* unmanaged[Cdecl]<IntPtr, int, byte, int> SetBiasTee;

    private static readonly Lock LoadLock = new();
    private static bool _loaded;

    public static string InstalledPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "bladeRF", "x64", "bladeRF.dll");

    /// <summary>bladeRF.dll can be found (next to the app, on the path, or in Nuand's install folder).</summary>
    public static bool IsInstalled
    {
        get
        {
            try
            {
                Load();
                return true;
            }
            catch (SoapyException)
            {
                return false;
            }
        }
    }

    public static void Load()
    {
        lock (LoadLock)
        {
            if (_loaded)
            {
                return;
            }

            if (!NativeLibrary.TryLoad("bladeRF.dll", typeof(BladeRfApi).Assembly, null, out var lib)
                && !NativeLibrary.TryLoad(InstalledPath, out lib))
            {
                throw new SoapyException(
                    "libbladeRF (bladeRF.dll) isn't installed. Install the bladeRF software for Windows from " +
                    "nuand.com: it installs bladeRF.dll, the USB driver and the FPGA images.");
            }

            IntPtr F(string name) => NativeLibrary.GetExport(lib, name);
            Open = (delegate* unmanaged[Cdecl]<IntPtr*, byte*, int>)F("bladerf_open");
            Close = (delegate* unmanaged[Cdecl]<IntPtr, void>)F("bladerf_close");
            GetDeviceList = (delegate* unmanaged[Cdecl]<DevInfo**, int>)F("bladerf_get_device_list");
            FreeDeviceList = (delegate* unmanaged[Cdecl]<DevInfo*, void>)F("bladerf_free_device_list");
            GetBoardName = (delegate* unmanaged[Cdecl]<IntPtr, byte*>)F("bladerf_get_board_name");
            SetFrequency = (delegate* unmanaged[Cdecl]<IntPtr, int, ulong, int>)F("bladerf_set_frequency");
            GetFrequencyRange = (delegate* unmanaged[Cdecl]<IntPtr, int, Range**, int>)F("bladerf_get_frequency_range");
            SetSampleRate = (delegate* unmanaged[Cdecl]<IntPtr, int, uint, uint*, int>)F("bladerf_set_sample_rate");
            SetBandwidth = (delegate* unmanaged[Cdecl]<IntPtr, int, uint, uint*, int>)F("bladerf_set_bandwidth");
            GetBandwidthRange = (delegate* unmanaged[Cdecl]<IntPtr, int, Range**, int>)F("bladerf_get_bandwidth_range");
            SetGain = (delegate* unmanaged[Cdecl]<IntPtr, int, int, int>)F("bladerf_set_gain");
            SetGainMode = (delegate* unmanaged[Cdecl]<IntPtr, int, int, int>)F("bladerf_set_gain_mode");
            GetGainRange = (delegate* unmanaged[Cdecl]<IntPtr, int, Range**, int>)F("bladerf_get_gain_range");
            SyncConfig = (delegate* unmanaged[Cdecl]<IntPtr, int, int, uint, uint, uint, uint, int>)F("bladerf_sync_config");
            SyncRx = (delegate* unmanaged[Cdecl]<IntPtr, void*, uint, void*, uint, int>)F("bladerf_sync_rx");
            EnableModule = (delegate* unmanaged[Cdecl]<IntPtr, int, byte, int>)F("bladerf_enable_module");
            StrError = (delegate* unmanaged[Cdecl]<int, byte*>)F("bladerf_strerror");
            SetBiasTee = NativeLibrary.TryGetExport(lib, "bladerf_set_bias_tee", out var biasTee)
                ? (delegate* unmanaged[Cdecl]<IntPtr, int, byte, int>)biasTee
                : null;

            var verbosity = (delegate* unmanaged[Cdecl]<int, void>)F("bladerf_log_set_verbosity");
            verbosity(LogError);
            _loaded = true;
        }
    }

    public static string Error(int code) =>
        StrError != null ? Marshal.PtrToStringUTF8((IntPtr)StrError(code)) ?? $"error {code}" : $"error {code}";

    public static void Check(int code, string what)
    {
        if (code < 0)
        {
            throw new SoapyException($"{what}: {Error(code)} ({code})");
        }
    }

    /// <summary>A range the library reports for RX1, scaled to real units, or the fallback.</summary>
    public static ValueRange GetRange(
        delegate* unmanaged[Cdecl]<IntPtr, int, Range**, int> query, IntPtr device, double fallbackMin, double fallbackMax)
    {
        Range* range = null;
        if (query(device, Rx0, &range) < 0 || range == null)
        {
            return new ValueRange(fallbackMin, fallbackMax);
        }

        double scale = range->Scale == 0 ? 1 : range->Scale;
        return new ValueRange(range->Min * scale, range->Max * scale);
    }

    /// <summary>The attached bladeRFs: serial and product name. Empty when none.</summary>
    public static List<(string Serial, string Product)> ListDevices()
    {
        Load();
        var list = new List<(string, string)>();
        DevInfo* devices = null;
        var count = GetDeviceList(&devices);
        if (count <= 0)
        {
            return list;
        }

        try
        {
            for (var i = 0; i < count; i++)
            {
                list.Add((Text(devices[i].Serial, 33), Text(devices[i].Product, 33)));
            }
        }
        finally
        {
            FreeDeviceList(devices);
        }

        return list;
    }

    /// <summary>"bladerf1" → "bladeRF x40/x115", "bladerf2" → "bladeRF 2.0 micro".</summary>
    public static string ModelName(string board) => board switch
    {
        "bladerf1" => "bladeRF x40/x115",
        "bladerf2" => "bladeRF 2.0 micro",
        _ => "bladeRF",
    };

    private static string Text(byte* text, int max)
    {
        var length = 0;
        while (length < max && text[length] != 0)
        {
            length++;
        }

        return Encoding.ASCII.GetString(text, length);
    }
}
