using StratoTrace.Core;
using Xunit.Abstractions;

namespace StratoTrace.Decoders.Tests;

/// <summary>
/// Drives the real rs1729 binaries when they have been built into native/bin. These tests skip
/// cleanly when the decoders are absent, since they are not committed to the repository.
/// </summary>
public class NativeDecoderTests
{
    private readonly ITestOutputHelper _output;
    private readonly DecoderCatalog _catalog = new();

    public NativeDecoderTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void CatalogProbesTheRepositoryNativeBinDirectory()
    {
        foreach (var path in _catalog.ProbePaths)
        {
            _output.WriteLine(path);
        }

        Assert.NotEmpty(_catalog.ProbePaths);
    }

    [SkippableFact]
    public void ReportsWhichDecodersAreAvailable()
    {
        var available = _catalog.AvailableTypes();
        var missing = _catalog.MissingTypes();

        _output.WriteLine($"available: {string.Join(", ", available)}");
        _output.WriteLine($"missing  : {string.Join(", ", missing)}");

        Skip.If(available.Count == 0, "No decoders built. Run native/build-decoders.ps1.");
        Assert.Contains(SondeType.Rs41, available);
    }

    [SkippableFact]
    public async Task RealRs41Decoder_AcceptsTheGeneratedInvocationAndConsumesIq()
    {
        var executable = _catalog.FindExecutable(SondeType.Rs41);
        Skip.If(executable is null, "rs41mod not built. Run native/build-decoders.ps1.");

        var options = new DecoderProcessOptions
        {
            SondeType = SondeType.Rs41,
            ExecutablePath = executable!,
            SampleRate = 48_000,
            NormalizedOffset = 0.0,
            MaxRestarts = 0,
        };

        await using var host = new DecoderProcessHost(options);

        var diagnostics = new List<string>();
        host.DiagnosticReceived += (_, line) => diagnostics.Add(line);

        await host.StartAsync();
        Assert.True(host.IsRunning);

        // Noise produces no frames, but the decoder must accept the arguments and keep running.
        var random = new Random(42);
        var samples = new Complex32[48_000];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = new Complex32(
                (float)((random.NextDouble() * 2) - 1),
                (float)((random.NextDouble() * 2) - 1));
        }

        for (var block = 0; block < 4; block++)
        {
            await host.WriteAsync(samples);
        }

        await Task.Delay(500);

        foreach (var line in diagnostics)
        {
            _output.WriteLine(line);
        }

        // The decoder must accept the generated arguments and keep running on a live feed.
        // stderr is not asserted: it stays block-buffered while the process is alive.
        Assert.True(host.IsRunning, "rs41mod exited while being fed");
        Assert.Equal(0, host.RestartCount);

        await host.StopAsync();
    }
}
