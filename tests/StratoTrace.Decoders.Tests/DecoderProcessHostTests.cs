using StratoTrace.Core;

namespace StratoTrace.Decoders.Tests;

/// <summary>
/// Exercises the process host against a stub that speaks the same contract as the rs1729
/// decoders, so lifecycle behaviour is verified without needing the native binaries.
/// </summary>
public class DecoderProcessHostTests
{
    private static string StubPath
    {
        get
        {
            const string Exe = "StratoTrace.StubDecoder.exe";
            var candidates = new List<string>();

            // Walk up to the folder holding the stub project. Building the solution puts it under
            // bin/x64/<configuration>, building the project alone under bin/<configuration>.
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                var project = Path.Combine(dir.FullName, "StratoTrace.StubDecoder");
                if (Directory.Exists(project))
                {
                    candidates.Add(Path.Combine(project, "bin", "x64", Configuration, "net10.0", Exe));
                    candidates.Add(Path.Combine(project, "bin", Configuration, "net10.0", Exe));
                    break;
                }
            }

            // With --artifacts-path the layout is bin/<project>/<configuration lowercased>/.
            candidates.Add(Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory, "..", "..", "StratoTrace.StubDecoder", Configuration.ToLowerInvariant(), Exe)));

            return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
        }
    }

    private static string Configuration =>
#if DEBUG
        "Debug";
#else
        "Release";
#endif

    private static DecoderProcessOptions Options(string? executable = null) => new()
    {
        SondeType = SondeType.Rs41,
        ExecutablePath = executable ?? StubPath,
        SampleRate = 48_000,
        RestartDelay = TimeSpan.FromMilliseconds(100),
    };

    private static Complex32[] Samples(int count)
    {
        var samples = new Complex32[count];
        for (var i = 0; i < count; i++)
        {
            samples[i] = new Complex32(i * 0.001f, -i * 0.001f);
        }

        return samples;
    }

    [Fact]
    public async Task MissingDecoderBinary_FailsWithAnActionableMessage()
    {
        var host = new DecoderProcessHost(Options(Path.Combine(Path.GetTempPath(), "no-such-decoder.exe")));

        var exception = await Assert.ThrowsAsync<FileNotFoundException>(() => host.StartAsync());
        Assert.Contains("native/bin", exception.Message, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task DecodedFramesFlowFromStdoutToTheTelemetryChannel()
    {
        Skip.IfNot(File.Exists(StubPath), $"Stub decoder not built at {StubPath}");
        Environment.SetEnvironmentVariable("STUB_FRAMES_BEFORE_EXIT", null);
        Environment.SetEnvironmentVariable("STUB_BYTES_PER_FRAME", "4096");

        await using var host = new DecoderProcessHost(Options());
        await host.StartAsync();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var received = new List<SondeTelemetry>();

        var writer = Task.Run(async () =>
        {
            for (var i = 0; i < 20 && !timeout.IsCancellationRequested; i++)
            {
                await host.WriteAsync(Samples(512), timeout.Token);
                await Task.Delay(20, timeout.Token);
            }
        }, timeout.Token);

        try
        {
            await foreach (var telemetry in host.Telemetry.ReadAllAsync(timeout.Token))
            {
                received.Add(telemetry);
                if (received.Count >= 3)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }

        try
        {
            await writer;
        }
        catch (OperationCanceledException)
        {
        }

        Assert.True(received.Count >= 3, $"expected 3 frames, got {received.Count}");
        Assert.All(received, frame => Assert.Equal(SondeType.Rs41, frame.Type));
        Assert.All(received, frame => Assert.Equal("V1234567", frame.SerialNumber));

        // Frame numbers must arrive in order.
        Assert.Equal(received.Select(f => f.FrameNumber).OrderBy(n => n), received.Select(f => f.FrameNumber));
        Assert.Equal(-12.4, received[0].TemperatureCelsius);
        Assert.True(received[0].HasValidPosition);
    }

    [SkippableFact]
    public async Task NonJsonDecoderChatter_DoesNotBreakTheStream()
    {
        Skip.IfNot(File.Exists(StubPath), $"Stub decoder not built at {StubPath}");
        Environment.SetEnvironmentVariable("STUB_EMIT_GARBAGE", "1");
        Environment.SetEnvironmentVariable("STUB_FRAMES_BEFORE_EXIT", null);

        try
        {
            await using var host = new DecoderProcessHost(Options());
            await host.StartAsync();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var writer = Task.Run(async () =>
            {
                for (var i = 0; i < 20 && !timeout.IsCancellationRequested; i++)
                {
                    await host.WriteAsync(Samples(512), timeout.Token);
                    await Task.Delay(20, timeout.Token);
                }
            }, timeout.Token);

            SondeTelemetry? first = null;
            try
            {
                await foreach (var telemetry in host.Telemetry.ReadAllAsync(timeout.Token))
                {
                    first = telemetry;
                    break;
                }
            }
            catch (OperationCanceledException)
            {
            }

            try
            {
                await writer;
            }
            catch (OperationCanceledException)
            {
            }

            Assert.NotNull(first);
        }
        finally
        {
            Environment.SetEnvironmentVariable("STUB_EMIT_GARBAGE", null);
        }
    }

    [SkippableFact]
    public async Task CrashedDecoder_IsRestartedAutomatically()
    {
        Skip.IfNot(File.Exists(StubPath), $"Stub decoder not built at {StubPath}");
        Environment.SetEnvironmentVariable("STUB_FRAMES_BEFORE_EXIT", "1");
        Environment.SetEnvironmentVariable("STUB_EXIT_CODE", "3");

        try
        {
            await using var host = new DecoderProcessHost(Options());
            await host.StartAsync();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

            // Keep feeding through the crash; the host should relaunch and keep decoding.
            while (host.RestartCount < 2 && !timeout.IsCancellationRequested)
            {
                await host.WriteAsync(Samples(512), CancellationToken.None);
                await Task.Delay(50, CancellationToken.None);
            }

            Assert.True(host.RestartCount >= 2, $"expected restarts, got {host.RestartCount}");
        }
        finally
        {
            Environment.SetEnvironmentVariable("STUB_FRAMES_BEFORE_EXIT", null);
            Environment.SetEnvironmentVariable("STUB_EXIT_CODE", null);
        }
    }

    [SkippableFact]
    public async Task StopAsync_ShutsTheProcessDownCleanly()
    {
        Skip.IfNot(File.Exists(StubPath), $"Stub decoder not built at {StubPath}");
        Environment.SetEnvironmentVariable("STUB_FRAMES_BEFORE_EXIT", null);

        var host = new DecoderProcessHost(Options());
        await host.StartAsync();
        Assert.True(host.IsRunning);

        await host.StopAsync();

        Assert.False(host.IsRunning);
        await host.DisposeAsync();
    }

    [SkippableFact]
    public async Task WritingAfterStop_IsIgnoredRatherThanThrowing()
    {
        Skip.IfNot(File.Exists(StubPath), $"Stub decoder not built at {StubPath}");

        var host = new DecoderProcessHost(Options());
        await host.StartAsync();
        await host.StopAsync();

        await host.WriteAsync(Samples(128));
        await host.DisposeAsync();
    }
}
