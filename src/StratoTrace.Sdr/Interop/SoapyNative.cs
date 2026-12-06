using System.Runtime.InteropServices;

namespace StratoTrace.Sdr.Interop;

[StructLayout(LayoutKind.Sequential)]
internal struct SoapyKwargs
{
    public nuint Size;
    public IntPtr Keys;
    public IntPtr Vals;
}

[StructLayout(LayoutKind.Sequential)]
internal struct SoapyRange
{
    public double Minimum;
    public double Maximum;
    public double Step;
}

internal static class SoapyDirection
{
    public const int Tx = 0;
    public const int Rx = 1;
}

internal static class SoapyFormat
{
    public const string ComplexFloat32 = "CF32";
    public const string ComplexInt16 = "CS16";
}

internal static class SoapyErrorCode
{
    public const int Timeout = -1;
    public const int StreamError = -2;
    public const int Corruption = -3;
    public const int Overflow = -4;
    public const int NotSupported = -5;
    public const int TimeError = -6;
    public const int Underflow = -7;
}

/// <summary>Raw bindings to the SoapySDR 0.8 C ABI. Resolved at runtime by <see cref="SoapyRuntime"/>.</summary>
internal static partial class SoapyNative
{
    internal const string LibraryName = "SoapySDR";

    [DllImport(LibraryName, EntryPoint = "SoapySDR_getAPIVersion")]
    internal static extern IntPtr GetApiVersion();

    [DllImport(LibraryName, EntryPoint = "SoapySDR_setLogLevel")]
    internal static extern void SetLogLevel(int logLevel);

    [DllImport(LibraryName, EntryPoint = "SoapySDR_getRootPath")]
    internal static extern IntPtr GetRootPath();

    [DllImport(LibraryName, EntryPoint = "SoapySDR_loadModules")]
    internal static extern void LoadModules();

    [DllImport(LibraryName, EntryPoint = "SoapySDR_listModules")]
    internal static extern IntPtr ListModules(out nuint length);

    [DllImport(LibraryName, EntryPoint = "SoapySDR_free")]
    internal static extern void Free(IntPtr ptr);

    [DllImport(LibraryName, EntryPoint = "SoapySDRStrings_clear")]
    internal static extern void StringsClear(ref IntPtr elems, nuint size);

    [DllImport(LibraryName, EntryPoint = "SoapySDRKwargs_clear")]
    internal static extern void KwargsClear(ref SoapyKwargs args);

    [DllImport(LibraryName, EntryPoint = "SoapySDRKwargsList_clear")]
    internal static extern void KwargsListClear(IntPtr args, nuint length);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_enumerate")]
    internal static extern IntPtr Enumerate(IntPtr args, out nuint length);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_makeStrArgs")]
    internal static extern IntPtr MakeStrArgs([MarshalAs(UnmanagedType.LPUTF8Str)] string args);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_unmake")]
    internal static extern int Unmake(IntPtr device);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_lastError")]
    internal static extern IntPtr LastError();

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_getHardwareKey")]
    internal static extern IntPtr GetHardwareKey(IntPtr device);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_setFrequency")]
    internal static extern int SetFrequency(IntPtr device, int direction, nuint channel, double frequency, IntPtr args);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_getFrequency")]
    internal static extern double GetFrequency(IntPtr device, int direction, nuint channel);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_getFrequencyRange")]
    internal static extern IntPtr GetFrequencyRange(IntPtr device, int direction, nuint channel, out nuint length);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_setFrequencyCorrection")]
    internal static extern int SetFrequencyCorrection(IntPtr device, int direction, nuint channel, double value);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_setSampleRate")]
    internal static extern int SetSampleRate(IntPtr device, int direction, nuint channel, double rate);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_getSampleRate")]
    internal static extern double GetSampleRate(IntPtr device, int direction, nuint channel);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_listSampleRates")]
    internal static extern IntPtr ListSampleRates(IntPtr device, int direction, nuint channel, out nuint length);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_getSampleRateRange")]
    internal static extern IntPtr GetSampleRateRange(IntPtr device, int direction, nuint channel, out nuint length);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_setBandwidth")]
    internal static extern int SetBandwidth(IntPtr device, int direction, nuint channel, double bandwidth);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_listAntennas")]
    internal static extern IntPtr ListAntennas(IntPtr device, int direction, nuint channel, out nuint length);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_setAntenna")]
    internal static extern int SetAntenna(IntPtr device, int direction, nuint channel, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_listGains")]
    internal static extern IntPtr ListGains(IntPtr device, int direction, nuint channel, out nuint length);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_setGain")]
    internal static extern int SetGain(IntPtr device, int direction, nuint channel, double value);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_setGainElement")]
    internal static extern int SetGainElement(IntPtr device, int direction, nuint channel, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, double value);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_getGainRange")]
    internal static extern SoapyRange GetGainRange(IntPtr device, int direction, nuint channel);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_hasGainMode")]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool HasGainMode(IntPtr device, int direction, nuint channel);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_hasDCOffsetMode")]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool HasDcOffsetMode(IntPtr device, int direction, nuint channel);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_setGainMode")]
    internal static extern int SetGainMode(IntPtr device, int direction, nuint channel, [MarshalAs(UnmanagedType.I1)] bool automatic);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_setupStream")]
    internal static extern IntPtr SetupStream(IntPtr device, int direction, [MarshalAs(UnmanagedType.LPUTF8Str)] string format, nuint[]? channels, nuint numChans, IntPtr args);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_closeStream")]
    internal static extern int CloseStream(IntPtr device, IntPtr stream);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_getStreamMTU")]
    internal static extern nuint GetStreamMtu(IntPtr device, IntPtr stream);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_activateStream")]
    internal static extern int ActivateStream(IntPtr device, IntPtr stream, int flags, long timeNs, nuint numElems);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_deactivateStream")]
    internal static extern int DeactivateStream(IntPtr device, IntPtr stream, int flags, long timeNs);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_readStream")]
    internal static extern int ReadStream(IntPtr device, IntPtr stream, IntPtr[] buffs, nuint numElems, ref int flags, ref long timeNs, CLong timeoutUs);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_writeSetting")]
    internal static extern int WriteSetting(IntPtr device, [MarshalAs(UnmanagedType.LPUTF8Str)] string key, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport(LibraryName, EntryPoint = "SoapySDRDevice_readSetting")]
    internal static extern IntPtr ReadSetting(IntPtr device, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);
}
