using System.Runtime.InteropServices;

namespace StratoTrace.Sdr.Sdrplay;

/// <summary>
/// Bindings for the SDRplay API v3 (sdrplay_api.dll, from SDRplay's API installer, which also runs
/// the SDRplayAPIService the DLL talks to). Ported from HackRFTools. The structs mirror
/// sdrplay_api*.h of API 3.15 with natural (MSVC) alignment; only the fields used here are read or
/// written. The DLL is loaded at first use from the search path or %ProgramFiles%\SDRplay\API\x64.
/// </summary>
/// <remarks>
/// Called directly rather than through SoapySDR's SDRplay module: that module's destructor throws
/// when the radio has been unplugged, which ends the whole process, and keeping the dead device
/// instead leaves the radio claimed so it can't be opened again. Every call here returns an error
/// code, so a vanished radio is released cleanly and opened again once it is back.
/// </remarks>
internal static unsafe class SdrplayApi
{
    // ───────────── structs (sdrplay_api.h and friends) ─────────────

    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceT
    {
        public fixed byte SerNo[64];
        public byte HwVer;
        public int Tuner;              // sdrplay_api_TunerSelectT
        public int RspDuoMode;         // sdrplay_api_RspDuoModeT
        public byte Valid;
        public double RspDuoSampleFreq;
        public IntPtr Dev;
    }

    [StructLayout(LayoutKind.Sequential)] public struct FsFreqT { public double FsHz; public byte SyncUpdate, ReCal; }

    [StructLayout(LayoutKind.Sequential)] public struct SyncUpdateT { public uint SampleNum, Period; }

    [StructLayout(LayoutKind.Sequential)] public struct ResetFlagsT { public byte Gain, Rf, Fs; }

    [StructLayout(LayoutKind.Sequential)] public struct Rsp1aParamsT { public byte RfNotch, RfDabNotch; }

    [StructLayout(LayoutKind.Sequential)] public struct Rsp2ParamsT { public byte ExtRefOutputEn; }

    [StructLayout(LayoutKind.Sequential)] public struct RspDuoParamsT { public int ExtRefOutputEn; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RspDxParamsT
    {
        public byte HdrEnable, BiasTEnable;
        public int AntennaSel;
        public byte RfNotch, RfDabNotch;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DevParamsT
    {
        public double Ppm;
        public FsFreqT FsFreq;
        public SyncUpdateT SyncUpdate;
        public ResetFlagsT ResetFlags;
        public int Mode;               // ISOCH / BULK
        public uint SamplesPerPkt;
        public Rsp1aParamsT Rsp1a;
        public Rsp2ParamsT Rsp2;
        public RspDuoParamsT RspDuo;
        public RspDxParamsT RspDx;
    }

    [StructLayout(LayoutKind.Sequential)] public struct GainValuesT { public float Curr, Max, Min; }

    [StructLayout(LayoutKind.Sequential)]
    public struct GainT
    {
        public int GRdB;
        public byte LnaState, SyncUpdate;
        public int MinGr;
        public GainValuesT GainVals;
    }

    [StructLayout(LayoutKind.Sequential)] public struct RfFreqT { public double RfHz; public byte SyncUpdate; }

    [StructLayout(LayoutKind.Sequential)]
    public struct DcOffsetTunerT
    {
        public byte DcCal, SpeedUp;
        public int TrackTime, RefreshRateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TunerParamsT
    {
        public int BwType;             // kHz: 200, 300, 600, 1536, 5000, 6000, 7000, 8000
        public int IfType;             // kHz: 0 = zero IF
        public int LoMode;
        public GainT Gain;
        public RfFreqT RfFreq;
        public DcOffsetTunerT DcOffsetTuner;
    }

    [StructLayout(LayoutKind.Sequential)] public struct DcOffsetT { public byte DcEnable, IqEnable; }

    [StructLayout(LayoutKind.Sequential)] public struct DecimationT { public byte Enable, Factor, WideBandSignal; }

    [StructLayout(LayoutKind.Sequential)]
    public struct AgcT
    {
        public int Enable;             // 0 off, 1 100 Hz, 2 50 Hz, 3 5 Hz, 4 ctrl
        public int SetPointDbfs;
        public ushort AttackMs, DecayMs, DecayDelayMs, DecayThresholdDb;
        public int SyncUpdate;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ControlParamsT
    {
        public DcOffsetT DcOffset;
        public DecimationT Decimation;
        public AgcT Agc;
        public int AdsbMode;
    }

    [StructLayout(LayoutKind.Sequential)] public struct Rsp1aTunerParamsT { public byte BiasTEnable; }

    [StructLayout(LayoutKind.Sequential)]
    public struct Rsp2TunerParamsT
    {
        public byte BiasTEnable;
        public int AmPortSel;
        public int AntennaSel;
        public byte RfNotch;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RspDuoTunerParamsT
    {
        public byte BiasTEnable;
        public int Tuner1AmPortSel;
        public byte Tuner1AmNotch, RfNotch, RfDabNotch;
        public byte ResetSlaveGain, ResetSlaveRf;
    }

    [StructLayout(LayoutKind.Sequential)] public struct RspDxTunerParamsT { public int HdrBw; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RxChannelParamsT
    {
        public TunerParamsT Tuner;
        public ControlParamsT Ctrl;
        public Rsp1aTunerParamsT Rsp1a;
        public Rsp2TunerParamsT Rsp2;
        public RspDuoTunerParamsT RspDuo;
        public RspDxTunerParamsT RspDx;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DeviceParamsT
    {
        public DevParamsT* DevParams;
        public RxChannelParamsT* RxA;
        public RxChannelParamsT* RxB;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct StreamCbParamsT
    {
        public uint FirstSampleNum;
        public int GrChanged, RfChanged, FsChanged;
        public uint NumSamples;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CallbackFnsT
    {
        public delegate* unmanaged[Cdecl]<short*, short*, void*, uint, uint, void*, void> StreamA;
        public delegate* unmanaged[Cdecl]<short*, short*, void*, uint, uint, void*, void> StreamB;
        public delegate* unmanaged[Cdecl]<int, int, void*, void*, void> Event;
    }

    // ───────────── constants ─────────────

    public const int Success = 0, Fail = 1, OutOfRange = 3, ServiceNotResponding = 14;
    public const int TunerA = 1;
    public const int RspDuoSingleTuner = 1;

    // Reasons for sdrplay_api_Update.
    public const int UpdateDevFs = 0x1, UpdateDevPpm = 0x2;
    public const int UpdateRsp1aBiasT = 0x10, UpdateRsp2BiasT = 0x80;
    public const int UpdateRsp2AmPort = 0x100, UpdateRsp2Antenna = 0x200;
    public const int UpdateTunerGr = 0x8000, UpdateTunerFrf = 0x20000, UpdateTunerBw = 0x40000;
    public const int UpdateCtrlAgc = 0x01000000, UpdateCtrlOverloadAck = 0x04000000;
    public const int UpdateRspDuoBiasT = 0x08000000;

    // Extended reasons (the fourth argument of sdrplay_api_Update).
    public const int UpdateExt1RspDxBiasT = 0x2, UpdateExt1RspDxAntenna = 0x4;

    // Event ids.
    public const int EventPowerOverload = 1, EventDeviceRemoved = 2, EventDeviceFailure = 4;

    // hwVer of each model.
    public const byte Rsp1 = 1, Rsp1a = 255, Rsp2 = 2, RspDuo = 3, RspDx = 4, Rsp1b = 6, RspDxR2 = 7;

    // ───────────── functions ─────────────

    public static delegate* unmanaged[Cdecl]<int> Open;
    public static delegate* unmanaged[Cdecl]<int> Close;
    public static delegate* unmanaged[Cdecl]<float*, int> ApiVersion;
    public static delegate* unmanaged[Cdecl]<int> LockDeviceApi;
    public static delegate* unmanaged[Cdecl]<int> UnlockDeviceApi;
    public static delegate* unmanaged[Cdecl]<DeviceT*, uint*, uint, int> GetDevices;
    public static delegate* unmanaged[Cdecl]<DeviceT*, int> SelectDevice;
    public static delegate* unmanaged[Cdecl]<DeviceT*, int> ReleaseDevice;
    public static delegate* unmanaged[Cdecl]<int, byte*> GetErrorString;

    /// <summary>Optional (null if the DLL lacks it): the service's last error for a device, an ErrorInfoT*.</summary>
    public static delegate* unmanaged[Cdecl]<DeviceT*, byte*> GetLastError;
    public static delegate* unmanaged[Cdecl]<IntPtr, DeviceParamsT**, int> GetDeviceParams;
    public static delegate* unmanaged[Cdecl]<IntPtr, CallbackFnsT*, void*, int> Init;
    public static delegate* unmanaged[Cdecl]<IntPtr, int> Uninit;
    public static delegate* unmanaged[Cdecl]<IntPtr, int, int, int, int> Update;

    private static readonly Lock LoadLock = new();
    private static bool _loaded;

    /// <summary>Where SDRplay's installer puts the DLL.</summary>
    public static string InstalledPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SDRplay", "API", "x64", "sdrplay_api.dll");

    /// <summary>The SDRplay API is installed, so radios can be reached without SoapySDR.</summary>
    public static bool IsInstalled => OperatingSystem.IsWindows() && File.Exists(InstalledPath);

    /// <summary>Loads sdrplay_api.dll and resolves the functions, once. Throws a readable message if it isn't installed.</summary>
    public static void EnsureLoaded()
    {
        lock (LoadLock)
        {
            if (_loaded)
            {
                return;
            }

            if (!NativeLibrary.TryLoad("sdrplay_api.dll", typeof(SdrplayApi).Assembly, null, out var lib)
                && !NativeLibrary.TryLoad(InstalledPath, out lib))
            {
                throw new SoapyException(
                    "The SDRplay API (sdrplay_api.dll) is not installed. Install the SDRplay API 3.x for Windows " +
                    "from sdrplay.com; it also installs the RSP drivers and the SDRplay API service.");
            }

            IntPtr F(string name) => NativeLibrary.GetExport(lib, name);
            Open = (delegate* unmanaged[Cdecl]<int>)F("sdrplay_api_Open");
            Close = (delegate* unmanaged[Cdecl]<int>)F("sdrplay_api_Close");
            ApiVersion = (delegate* unmanaged[Cdecl]<float*, int>)F("sdrplay_api_ApiVersion");
            LockDeviceApi = (delegate* unmanaged[Cdecl]<int>)F("sdrplay_api_LockDeviceApi");
            UnlockDeviceApi = (delegate* unmanaged[Cdecl]<int>)F("sdrplay_api_UnlockDeviceApi");
            GetDevices = (delegate* unmanaged[Cdecl]<DeviceT*, uint*, uint, int>)F("sdrplay_api_GetDevices");
            SelectDevice = (delegate* unmanaged[Cdecl]<DeviceT*, int>)F("sdrplay_api_SelectDevice");
            ReleaseDevice = (delegate* unmanaged[Cdecl]<DeviceT*, int>)F("sdrplay_api_ReleaseDevice");
            GetErrorString = (delegate* unmanaged[Cdecl]<int, byte*>)F("sdrplay_api_GetErrorString");
            if (NativeLibrary.TryGetExport(lib, "sdrplay_api_GetLastError", out var lastError))
            {
                GetLastError = (delegate* unmanaged[Cdecl]<DeviceT*, byte*>)lastError;
            }

            GetDeviceParams = (delegate* unmanaged[Cdecl]<IntPtr, DeviceParamsT**, int>)F("sdrplay_api_GetDeviceParams");
            Init = (delegate* unmanaged[Cdecl]<IntPtr, CallbackFnsT*, void*, int>)F("sdrplay_api_Init");
            Uninit = (delegate* unmanaged[Cdecl]<IntPtr, int>)F("sdrplay_api_Uninit");
            Update = (delegate* unmanaged[Cdecl]<IntPtr, int, int, int, int>)F("sdrplay_api_Update");
            _loaded = true;
        }
    }

    public static string ErrorText(int error)
    {
        var text = GetErrorString != null ? GetErrorString(error) : null;
        return text != null ? Marshal.PtrToStringAnsi((IntPtr)text) ?? $"error {error}" : $"error {error}";
    }

    /// <summary>
    /// The service's last error for the device, e.g. "bridge_SetRegister(0x08) Error 0x00000001 (configureBridgeGpio)".
    /// ErrorInfoT: char file[256], function[256]; int line; char message[1024].
    /// </summary>
    public static string? LastError(DeviceT* device)
    {
        if (GetLastError == null || device == null)
        {
            return null;
        }

        var info = GetLastError(device);
        if (info == null)
        {
            return null;
        }

        var message = Marshal.PtrToStringAnsi((IntPtr)(info + 516))?.Trim() ?? string.Empty;
        var function = Marshal.PtrToStringAnsi((IntPtr)(info + 256))?.Trim() ?? string.Empty;
        return message.Length == 0 ? null : function.Length > 0 ? $"{message} ({function})" : message;
    }

    public static void Check(int error, string what)
    {
        if (error == Success)
        {
            return;
        }

        if (error == ServiceNotResponding)
        {
            throw new SoapyException(
                "The SDRplay API service is not responding. Restart it in an administrator PowerShell with " +
                "'Restart-Service SDRplayAPIService', or reinstall the SDRplay API.");
        }

        throw new SoapyException($"{what}: {ErrorText(error)}");
    }

    /// <summary>Opens the API: checks the service is there and the DLL is a 3.x version this code knows.</summary>
    public static void OpenApi()
    {
        EnsureLoaded();
        Check(Open(), "sdrplay_api_Open");
        float version;
        if (ApiVersion(&version) != Success || version < 3.07f || version >= 4f)
        {
            Close();
            throw new SoapyException(
                $"This SDRplay API version ({version:0.00}) is not supported; install API 3.x (3.07 or later).");
        }
    }

    /// <summary>Models and serial numbers of the RSPs that are free to use (not opened by another program).</summary>
    public static List<(byte HwVer, string Serial)> ListDevices()
    {
        OpenApi();
        try
        {
            var devices = stackalloc DeviceT[16];
            uint count = 0;
            LockDeviceApi();
            try
            {
                Check(GetDevices(devices, &count, 16), "sdrplay_api_GetDevices");
            }
            finally
            {
                UnlockDeviceApi();
            }

            var list = new List<(byte, string)>();
            for (var i = 0; i < count; i++)
            {
                list.Add((devices[i].HwVer, Serial(&devices[i])));
            }

            return list;
        }
        finally
        {
            Close();
        }
    }

    public static string Serial(DeviceT* device) => Marshal.PtrToStringAnsi((IntPtr)device->SerNo) ?? string.Empty;

    public static string ModelName(byte hwVer) => hwVer switch
    {
        Rsp1 => "RSP1",
        Rsp1a => "RSP1A",
        Rsp1b => "RSP1B",
        Rsp2 => "RSP2",
        RspDuo => "RSPduo",
        RspDx => "RSPdx",
        RspDxR2 => "RSPdx-R2",
        _ => $"RSP (hw {hwVer})",
    };

    /// <summary>Highest LNA state (most attenuation) of a model at a frequency, from the API specification's gain tables.</summary>
    public static int MaxLnaState(byte hwVer, double hz)
    {
        var mhz = hz / 1e6;
        return hwVer switch
        {
            Rsp1 => 3,
            Rsp1a or Rsp1b or RspDuo => mhz < 60 ? 6 : mhz < 1000 ? 9 : 8,
            Rsp2 => mhz < 420 ? 8 : 5,
            RspDx or RspDxR2 => mhz < 12 ? 18 : mhz < 50 ? 19 : mhz < 60 ? 24 : mhz < 250 ? 26 : mhz < 420 ? 27 : mhz < 1000 ? 20 : 18,
            _ => 9,
        };
    }

    /// <summary>Highest LNA state of a model at any frequency.</summary>
    public static int MaxLnaStateAny(byte hwVer) => hwVer switch
    {
        Rsp1 => 3,
        Rsp1a or Rsp1b or RspDuo => 9,
        Rsp2 => 8,
        _ => 27,
    };

    /// <summary>Antenna inputs the user can choose between, or none.</summary>
    public static string[] Antennas(byte hwVer) => hwVer switch
    {
        RspDx or RspDxR2 => ["Antenna A", "Antenna B", "Antenna C"],
        Rsp2 => ["Antenna A", "Antenna B", "Hi-Z"],
        _ => [],
    };

    /// <summary>SDRconnect's device name ("RSPdxR2", "RSP1A", ...) to the API's hardware version.</summary>
    public static byte ModelOf(string name) => name.ToUpperInvariant().Replace("-", string.Empty).Replace(" ", string.Empty) switch
    {
        "RSPDXR2" => RspDxR2,
        "RSPDX" => RspDx,
        "RSPDUO" => RspDuo,
        "RSP2" or "RSP2PRO" => Rsp2,
        "RSP1A" => Rsp1a,
        "RSP1B" => Rsp1b,
        "RSP1" => Rsp1,
        _ => Rsp1a,
    };
}
