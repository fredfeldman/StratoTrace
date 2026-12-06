using System.Runtime.InteropServices;

namespace StratoTrace.Sdr.Interop;

internal static class SoapyMarshal
{
    /// <summary>Reads a SoapySDR-allocated <c>char**</c> array and releases it.</summary>
    public static string[] ReadStringList(IntPtr array, nuint length)
    {
        if (array == IntPtr.Zero || length == 0)
        {
            return [];
        }

        var result = new string[length];
        for (nuint i = 0; i < length; i++)
        {
            var element = Marshal.ReadIntPtr(array, (int)i * IntPtr.Size);
            result[i] = Marshal.PtrToStringUTF8(element) ?? string.Empty;
        }

        SoapyNative.StringsClear(ref array, length);
        return result;
    }

    /// <summary>Reads a SoapySDR-allocated <c>double*</c> array and releases it.</summary>
    public static double[] ReadDoubleList(IntPtr array, nuint length)
    {
        if (array == IntPtr.Zero || length == 0)
        {
            return [];
        }

        var result = new double[length];
        Marshal.Copy(array, result, 0, (int)length);
        SoapyNative.Free(array);
        return result;
    }

    /// <summary>Reads a SoapySDR-allocated <c>SoapySDRRange*</c> array and releases it.</summary>
    public static SoapyRange[] ReadRangeList(IntPtr array, nuint length)
    {
        if (array == IntPtr.Zero || length == 0)
        {
            return [];
        }

        var size = Marshal.SizeOf<SoapyRange>();
        var result = new SoapyRange[length];
        for (nuint i = 0; i < length; i++)
        {
            result[i] = Marshal.PtrToStructure<SoapyRange>(array + ((int)i * size));
        }

        SoapyNative.Free(array);
        return result;
    }

    /// <summary>Reads a SoapySDR-allocated <c>SoapySDRKwargs*</c> array and releases it.</summary>
    public static Dictionary<string, string>[] ReadKwargsList(IntPtr array, nuint length)
    {
        if (array == IntPtr.Zero || length == 0)
        {
            return [];
        }

        var size = Marshal.SizeOf<SoapyKwargs>();
        var result = new Dictionary<string, string>[length];
        for (nuint i = 0; i < length; i++)
        {
            var kwargs = Marshal.PtrToStructure<SoapyKwargs>(array + ((int)i * size));
            result[i] = ReadKwargs(kwargs);
        }

        SoapyNative.KwargsListClear(array, length);
        return result;
    }

    public static string ToDeviceString(IReadOnlyDictionary<string, string> args) =>
        string.Join(',', args.Select(pair => $"{pair.Key}={pair.Value}"));

    /// <summary>Reads a SoapySDR-allocated <c>char*</c> (caller-owned) and releases it with <c>SoapySDR_free</c>.</summary>
    public static string? ReadOwnedString(IntPtr str)
    {
        if (str == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUTF8(str);
        }
        finally
        {
            SoapyNative.Free(str);
        }
    }

    // lastError points at library-owned thread-local storage: never free it.
    public static string LastError() =>
        Marshal.PtrToStringUTF8(SoapyNative.LastError()) ?? "unknown error";

    public static void ThrowIfError(int code, string operation)
    {
        if (code != 0)
        {
            throw new SoapyException($"{operation} failed ({code}): {LastError()}");
        }
    }

    private static Dictionary<string, string> ReadKwargs(SoapyKwargs kwargs)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (nuint j = 0; j < kwargs.Size; j++)
        {
            var offset = (int)j * IntPtr.Size;
            var key = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(kwargs.Keys, offset));
            var value = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(kwargs.Vals, offset));
            if (key is not null)
            {
                map[key] = value ?? string.Empty;
            }
        }

        return map;
    }
}
