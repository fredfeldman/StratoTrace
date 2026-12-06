using System.Diagnostics;
using StratoTrace.Core;
using Xunit.Abstractions;

namespace StratoTrace.Decoders.Tests;

/// <summary>
/// Localises the "decoder exits early" behaviour: drives rs41mod through a bare Process with no
/// DecoderProcessHost involved, so a failure here is the decoder/pipe and a pass means the bug
/// is in our host.
/// </summary>
public class DecoderPipeBehaviourTests
{
    private readonly ITestOutputHelper _output;
    private readonly DecoderCatalog _catalog = new();

    public DecoderPipeBehaviourTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public async Task RawProcess_SurvivesAContinuousPipedFeed()
    {
        var executable = _catalog.FindExecutable(SondeType.Rs41);
        Skip.If(executable is null, "rs41mod not built. Run native/build-decoders.ps1.");

        var startInfo = new ProcessStartInfo
        {
            FileName = executable!,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var argument in new[] { "--ecc2", "--json", "--ptu", "--IQ", "0.0", "--lpIQ", "-", "48000", "32" })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;

        var stderr = new List<string>();
        var errorReader = Task.Run(async () =>
        {
            string? line;
            while ((line = await process.StandardError.ReadLineAsync()) is not null)
            {
                lock (stderr)
                {
                    stderr.Add(line);
                }
            }
        });

        var random = new Random(11);
        var chunk = new Complex32[4096];
        var bytes = new byte[chunk.Length * 8];
        var written = 0;
        var stopwatch = Stopwatch.StartNew();

        try
        {
            // Slightly above real time at 48 kS/s: 4096 samples every 60 ms is ~68 kS/s.
            while (stopwatch.Elapsed < TimeSpan.FromSeconds(3) && !process.HasExited)
            {
                for (var i = 0; i < chunk.Length; i++)
                {
                    chunk[i] = new Complex32(
                        (float)((random.NextDouble() * 2) - 1),
                        (float)((random.NextDouble() * 2) - 1));
                }

                System.Runtime.InteropServices.MemoryMarshal.AsBytes(chunk.AsSpan()).CopyTo(bytes);
                await process.StandardInput.BaseStream.WriteAsync(bytes);
                await process.StandardInput.BaseStream.FlushAsync();
                written++;

                await Task.Delay(60);
            }
        }
        catch (IOException ex)
        {
            _output.WriteLine($"write failed after {written} writes: {ex.Message}");
        }

        var exited = process.HasExited;
        _output.WriteLine($"writes: {written}, elapsed: {stopwatch.Elapsed.TotalSeconds:F2}s, exited: {exited}");

        if (!exited)
        {
            process.Kill(entireProcessTree: true);
        }

        await errorReader.WaitAsync(TimeSpan.FromSeconds(2)).ContinueWith(_ => { });

        lock (stderr)
        {
            foreach (var line in stderr.Take(10))
            {
                _output.WriteLine($"stderr: {line}");
            }
        }

        Assert.True(written > 10, $"only managed {written} writes");
        Assert.False(exited, "rs41mod exited while its stdin pipe was still being fed");
    }

    [SkippableFact]
    public async Task RawProcess_ExitsPromptlyWhenStdinCloses()
    {
        var executable = _catalog.FindExecutable(SondeType.Rs41);
        Skip.If(executable is null, "rs41mod not built. Run native/build-decoders.ps1.");

        var startInfo = new ProcessStartInfo
        {
            FileName = executable!,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var argument in new[] { "--json", "--IQ", "0.0", "--lpIQ", "-", "48000", "32" })
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();

        // Feed a little, let the decoder drain the pipe and start waiting, then close the writer.
        var bytes = new byte[4096 * 8];
        await process.StandardInput.BaseStream.WriteAsync(bytes);
        await process.StandardInput.BaseStream.FlushAsync();
        await Task.Delay(300);
        process.StandardInput.Close();

        var exited = process.WaitForExit(TimeSpan.FromSeconds(1.5));
        if (!exited)
        {
            process.Kill(entireProcessTree: true);
        }

        Assert.True(exited, "rs41mod kept running after its stdin pipe was closed");
    }
}
