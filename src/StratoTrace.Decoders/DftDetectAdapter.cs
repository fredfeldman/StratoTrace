using StratoTrace.Core;
using System.Diagnostics;
using System.Globalization;

namespace StratoTrace.Decoders;

/// <summary>
/// Bridges the rs1729 dft_detect native detector to the app's sonde enums.
/// The detector prints lines like "RS41: 0.8321" or "DFM9: 0.8012"; the app only needs the
/// type name, while the numeric score remains available for thresholding later.
/// </summary>
public static class DftDetectAdapter
{
    public sealed record Detection(SondeType Type, double Score, string RawLine);

    public static async Task<IReadOnlyList<Detection>> DetectAsync(
        string executablePath,
        string inputPath,
        double? relativeFrequency = null,
        IReadOnlyCollection<SondeType>? types = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);

        if (!File.Exists(executablePath))
        {
            throw new FileNotFoundException("dft_detect executable was not found.", executablePath);
        }

        if (!File.Exists(inputPath))
        {
            throw new FileNotFoundException("dft_detect input was not found.", inputPath);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executablePath) ?? Environment.CurrentDirectory,
        };

        startInfo.ArgumentList.Add("--types");
        startInfo.ArgumentList.Add(BuildTypeList(types));
        // --IQ takes the signal's offset as a fraction of the sample rate (-0.5..0.5), not MHz.
        if (relativeFrequency is { } frequency)
        {
            startInfo.ArgumentList.Add("--IQ");
            startInfo.ArgumentList.Add(
                Math.Clamp(frequency, -0.5, 0.5).ToString("0.########", CultureInfo.InvariantCulture));
        }

        startInfo.ArgumentList.Add(inputPath);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start dft_detect.");
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            throw;
        }

        var output = await outputTask.ConfigureAwait(false);
        var error = await errorTask.ConfigureAwait(false);

        var detections = output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(ParseDetection)
            .Where(detection => detection is not null)
            .Select(detection => detection!)
            // A negative score is the same match with inverted polarity, so rank by magnitude.
            .OrderByDescending(detection => Math.Abs(detection.Score))
            .ToArray();

        // The exit code is not a status: dft_detect returns the detected type's code on success
        // (e.g. 3 for RS41), its negation for an inverted DFM, and 0 when nothing was found.
        // Its own failures (bad arguments, out of memory) return negative codes with no result.
        if (detections.Length == 0 && process.ExitCode < 0)
        {
            var detail = string.IsNullOrWhiteSpace(error) ? string.Empty : $": {error.Trim()}";
            throw new InvalidOperationException($"dft_detect failed with code {process.ExitCode}{detail}");
        }

        return detections;
    }

    public static string BuildTypeList(IReadOnlyCollection<SondeType>? types)
    {
        if (types is null or { Count: 0 })
        {
            return "DFM9,RS41,RS92,LMS6,IMET5,M10,MEISEI,MRZ,IMET4";
        }

        return string.Join(',', types.Select(ToNativeType).Distinct());
    }

    public static SondeType ParseType(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return SondeType.Unknown;
        }

        var trimmed = line.Trim();
        var prefix = trimmed.Split([':', ' ', '\t'], 2)[0].Trim();
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return SondeType.Unknown;
        }

        return prefix switch
        {
            "RS41" => SondeType.Rs41,
            "RS92" => SondeType.Rs92,
            "DFM9" or "DFM6" or "DFM17" => SondeType.Dfm09,
            "M10" => SondeType.M10,
            "M20" => SondeType.M20,
            "IMET5" => SondeType.Imet54,
            "IMET4" => SondeType.Imet4,
            "LMS6" => SondeType.Lms6,
            "MEISEI" => SondeType.MeiseiIms100,
            "MRZ" => SondeType.Mrz,
            "IMET1RS" => SondeType.Imet4,
            "IMETafsk" => SondeType.Imet4,
            _ => SondeType.Unknown,
        };
    }

    internal static Detection? ParseDetection(string line)
    {
        var parts = line.Trim().Split([':', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return null;
        }

        var type = ParseType(parts[0]);
        if (type == SondeType.Unknown)
        {
            return null;
        }

        // The score follows the type; some types append ", +12.3Hz" after it.
        return double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var score)
            ? new Detection(type, score, line)
            : null;
    }

    private static string ToNativeType(SondeType type) => type switch
    {
        SondeType.Dfm09 or SondeType.Dfm17 => "DFM9",
        SondeType.Rs41 => "RS41",
        SondeType.Rs92 => "RS92",
        SondeType.Lms6 => "LMS6",
        SondeType.Imet54 => "IMET5",
        SondeType.Imet4 => "IMET4",
        SondeType.M10 or SondeType.M20 => "M10",
        SondeType.MeiseiIms100 or SondeType.MeiseiRs11g => "MEISEI",
        SondeType.Mrz => "MRZ",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "No dft_detect type mapping."),
    };
}
