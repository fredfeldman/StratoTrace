using StratoTrace.Core;

namespace StratoTrace.Decoders;

/// <summary>
/// Locates the rs1729 decoder executables. They are built by <c>native/build-decoders.ps1</c>
/// into <c>native/bin</c> and are not committed, so absence is an expected state.
/// </summary>
public sealed class DecoderCatalog
{
    private static readonly Dictionary<SondeType, string> ExecutableNames = new()
    {
        [SondeType.Rs41] = "rs41mod",
        [SondeType.Rs92] = "rs92mod",
        [SondeType.Dfm09] = "dfm09mod",
        [SondeType.Dfm17] = "dfm09mod",
        [SondeType.M10] = "m10m20mod",
        [SondeType.M20] = "m10m20mod",
        [SondeType.Imet4] = "imet4iq",
        [SondeType.Imet54] = "imet54mod",
        [SondeType.MeiseiIms100] = "meisei100mod",
        [SondeType.MeiseiRs11g] = "meisei100mod",
        [SondeType.Lms6] = "lms6Xmod",
        [SondeType.Mrz] = "mp3h1mod",
    };

    private readonly string[] _probePaths;

    public DecoderCatalog(string? directory = null) =>
        _probePaths = directory is not null ? [directory] : BuildProbePaths();

    public IReadOnlyList<string> ProbePaths => _probePaths;

    public bool IsSupported(SondeType type) => ExecutableNames.ContainsKey(type);

    public string? FindExecutable(SondeType type)
    {
        if (!ExecutableNames.TryGetValue(type, out var name))
        {
            return null;
        }

        return FindTool(name);
    }

    /// <summary>The rs1729 type detector, used to classify an unknown signal before decoding.</summary>
    public string? FindDftDetect() => FindTool("dft_detect");

    private string? FindTool(string name)
    {
        var fileName = OperatingSystem.IsWindows() ? $"{name}.exe" : name;

        foreach (var directory in _probePaths)
        {
            var candidate = Path.Combine(directory, fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    public IReadOnlyList<SondeType> AvailableTypes() =>
        [.. ExecutableNames.Keys.Where(type => FindExecutable(type) is not null)];

    public IReadOnlyList<SondeType> MissingTypes() =>
        [.. ExecutableNames.Keys.Where(type => FindExecutable(type) is null)];

    private static string[] BuildProbePaths()
    {
        var paths = new List<string>();

        var configured = Environment.GetEnvironmentVariable("STRATOTRACE_DECODER_DIR")
            ?? Environment.GetEnvironmentVariable("RADIOSONDE_DECODER_DIR"); // name before the rename
        if (!string.IsNullOrWhiteSpace(configured))
        {
            paths.Add(configured);
        }

        paths.Add(Path.Combine(AppContext.BaseDirectory, "native", "bin"));

        // Walk up from the output directory to find the repo's native/bin during development.
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 7 && directory is not null; depth++)
        {
            var candidate = Path.Combine(directory.FullName, "native", "bin");
            if (Directory.Exists(candidate))
            {
                paths.Add(candidate);
                break;
            }

            directory = directory.Parent;
        }

        return [.. paths.Distinct(StringComparer.OrdinalIgnoreCase)];
    }
}
