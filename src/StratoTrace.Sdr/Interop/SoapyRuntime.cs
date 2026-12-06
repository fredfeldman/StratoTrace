using System.Reflection;
using System.Runtime.InteropServices;

namespace StratoTrace.Sdr.Interop;

/// <summary>
/// Locates the native SoapySDR runtime and its driver modules, then binds the P/Invoke
/// declarations in <see cref="SoapyNative"/> to it.
/// </summary>
public static class SoapyRuntime
{
    private const string ModulesRelativePath = @"lib\SoapySDR\modules0.8";

    private static readonly Lock Gate = new();
    private static bool _initialized;
    private static bool _resolverInstalled;
    private static string? _libraryPath;
    private static string? _modulePath;
    private static string? _failureReason;

    public static bool IsAvailable
    {
        get
        {
            Initialize();
            return _libraryPath is not null;
        }
    }

    public static string? LibraryPath
    {
        get
        {
            Initialize();
            return _libraryPath;
        }
    }

    public static string? ModulePath
    {
        get
        {
            Initialize();
            return _modulePath;
        }
    }

    public static string? FailureReason
    {
        get
        {
            Initialize();
            return _failureReason;
        }
    }

    public static string ApiVersion
    {
        get
        {
            EnsureAvailable();
            return Marshal.PtrToStringUTF8(SoapyNative.GetApiVersion()) ?? "unknown";
        }
    }

    public static void EnsureAvailable()
    {
        Initialize();

        if (_libraryPath is null)
        {
            throw new SoapyException(
                $"SoapySDR native runtime not found. {_failureReason} " +
                "Install PothosSDR, or set STRATOTRACE_SOAPY_DIR to the folder containing SoapySDR.dll.");
        }
    }

    /// <summary>Directories probed for SoapySDR.dll, in priority order.</summary>
    public static IReadOnlyList<string> ProbePaths()
    {
        var candidates = new List<string>();

        Add(Environment.GetEnvironmentVariable("STRATOTRACE_SOAPY_DIR"));
        Add(Environment.GetEnvironmentVariable("RADIOSONDE_SOAPY_DIR")); // name before the rename

        var soapyRoot = Environment.GetEnvironmentVariable("SOAPY_SDR_ROOT");
        if (!string.IsNullOrWhiteSpace(soapyRoot))
        {
            Add(Path.Combine(soapyRoot, "bin"));
        }

        Add(Path.Combine(AppContext.BaseDirectory, "native", "soapysdr", "bin"));

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Add(Path.Combine(programFiles, "PothosSDR", "bin"));

        // Dev fallback: SkyRoof bundles a complete SoapySDR 0.8 runtime with airspy/hackrf/rtlsdr/sdrplay modules.
        Add(Path.Combine(programFiles, "Afreet", "SkyRoof"));

        return candidates;

        void Add(string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && !candidates.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                candidates.Add(path);
            }
        }
    }

    /// <summary>
    /// Probes for the native library and binds the resolver. "Initialized" is only published once
    /// the resolver is installed, so no thread can take the fast path and call into SoapySDR before
    /// it is resolvable. A library that is not found (or a failure while binding) leaves the runtime
    /// uninitialized, so a later call probes again, e.g. after PothosSDR has been installed.
    /// </summary>
    private static void Initialize()
    {
        if (Volatile.Read(ref _initialized))
        {
            return;
        }

        lock (Gate)
        {
            if (_initialized)
            {
                return;
            }

            var probed = ProbePaths();
            string? libraryPath = null;
            foreach (var directory in probed)
            {
                var candidate = Path.Combine(directory, "SoapySDR.dll");
                if (File.Exists(candidate))
                {
                    libraryPath = candidate;
                    break;
                }
            }

            if (libraryPath is null)
            {
                _failureReason = $"Probed: {string.Join("; ", probed)}.";
                return;
            }

            ConfigureModulePath(Path.GetDirectoryName(libraryPath)!);

            // SetDllImportResolver may only be called once per assembly; guard it separately so a
            // retry after a later failure does not throw InvalidOperationException.
            if (!_resolverInstalled)
            {
                NativeLibrary.SetDllImportResolver(
                    Assembly.GetExecutingAssembly(),
                    (name, _, _) => name == SoapyNative.LibraryName
                        ? NativeLibrary.Load(libraryPath)
                        : IntPtr.Zero);
                _resolverInstalled = true;
            }

            _libraryPath = libraryPath;
            _failureReason = null;
            Volatile.Write(ref _initialized, true);
        }
    }

    /// <summary>
    /// Driver modules are loaded by absolute path, so Windows resolves their dependent DLLs
    /// (libusb, sdrplay_api, libairspy, ...) against the process search path rather than the
    /// module's own folder. Without this every module fails with "module could not be found".
    /// </summary>
    private static void PrependToSearchPath(params string?[] directories)
    {
        var current = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var existing = current.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var additions = directories
            .Where(directory => !string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
            .Where(directory => !existing.Contains(directory, StringComparer.OrdinalIgnoreCase))
            .ToArray();

        if (additions.Length > 0)
        {
            Environment.SetEnvironmentVariable(
                "PATH", string.Join(Path.PathSeparator, additions.Append(current)));
        }
    }

    private static void ConfigureModulePath(string libraryDirectory)
    {
        // SOAPY_SDR_PLUGIN_PATH must be set before the first call into the library, or no drivers load.
        var configured = Environment.GetEnvironmentVariable("SOAPY_SDR_PLUGIN_PATH");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            _modulePath = configured;
            PrependToSearchPath(libraryDirectory, configured);
            return;
        }

        foreach (var root in new[] { libraryDirectory, Path.GetDirectoryName(libraryDirectory) })
        {
            if (root is null)
            {
                continue;
            }

            var modules = Path.Combine(root, ModulesRelativePath);
            if (Directory.Exists(modules))
            {
                _modulePath = modules;
                Environment.SetEnvironmentVariable("SOAPY_SDR_PLUGIN_PATH", modules);
                break;
            }
        }

        PrependToSearchPath(libraryDirectory, _modulePath);
    }
}
