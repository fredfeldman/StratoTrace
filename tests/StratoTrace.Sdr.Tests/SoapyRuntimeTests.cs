using StratoTrace.Sdr.Interop;
using Xunit.Abstractions;

namespace StratoTrace.Sdr.Tests;

/// <summary>
/// Exercises the real native SoapySDR runtime. Tests that need the library or physical hardware
/// report their findings and skip rather than fail, so CI without an SDR stays green.
/// </summary>
public class SoapyRuntimeTests
{
    private readonly ITestOutputHelper _output;

    public SoapyRuntimeTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void ProbePaths_AreOrderedAndNonEmpty()
    {
        var paths = SoapyRuntime.ProbePaths();

        Assert.NotEmpty(paths);
        Assert.Equal(paths.Count, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var path in paths)
        {
            _output.WriteLine(path);
        }
    }

    [SkippableFact]
    public void NativeLibrary_LoadsAndReportsApiVersion()
    {
        Skip.IfNot(SoapyRuntime.IsAvailable, $"SoapySDR not installed. {SoapyRuntime.FailureReason}");

        var version = SoapyRuntime.ApiVersion;
        _output.WriteLine($"SoapySDR      : {version}");
        _output.WriteLine($"Library       : {SoapyRuntime.LibraryPath}");
        _output.WriteLine($"Plugin path   : {SoapyRuntime.ModulePath}");

        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.StartsWith("0.8", version);
    }

    [SkippableFact]
    public void Enumerate_ReturnsDevicesWithUsableDeviceStrings()
    {
        Skip.IfNot(SoapyRuntime.IsAvailable, $"SoapySDR not installed. {SoapyRuntime.FailureReason}");

        var factory = new SoapyRadioDeviceFactory();
        var devices = factory.Enumerate();

        _output.WriteLine($"{devices.Count} device(s):");
        foreach (var device in devices)
        {
            _output.WriteLine($"  {device.Driver,-10} {device.Label}  [{device.DeviceString}]");
        }

        // Enumeration itself must not throw even with nothing plugged in.
        foreach (var device in devices)
        {
            Assert.False(string.IsNullOrWhiteSpace(device.Driver));
            Assert.False(string.IsNullOrWhiteSpace(device.DeviceString));
            Assert.Contains("driver=", device.DeviceString, StringComparison.Ordinal);
        }
    }

    [SkippableFact]
    public async Task Open_ProbesCapabilities_AndStreamsSamples()
    {
        Skip.IfNot(SoapyRuntime.IsAvailable, $"SoapySDR not installed. {SoapyRuntime.FailureReason}");

        var factory = new SoapyRadioDeviceFactory();
        var devices = factory.Enumerate();
        Skip.If(devices.Count == 0, "No SDR hardware connected.");

        var info = devices[0];
        await using var device = factory.Open(info);
        var capabilities = device.Capabilities;

        _output.WriteLine($"Hardware   : {capabilities.HardwareKey}");
        _output.WriteLine($"Tunable    : {capabilities.FrequencyRange}");
        _output.WriteLine($"Rates      : {string.Join(", ", capabilities.SampleRates)}");
        _output.WriteLine($"Rate ranges: {string.Join(", ", capabilities.SampleRateRanges)}");
        _output.WriteLine($"Antennas   : {string.Join(", ", capabilities.Antennas)}");
        _output.WriteLine($"Gains      : {string.Join(", ", capabilities.GainElements.Select(g => g.Name))}");
        _output.WriteLine($"AGC        : {capabilities.SupportsAutomaticGain}");

        Assert.True(capabilities.FrequencyRange.Maximum > capabilities.FrequencyRange.Minimum);
        Assert.True(capabilities.MaxSampleRate > 0);

        // 403 MHz is mid-band for radiosondes; fall back if this device cannot reach it.
        var target = capabilities.FrequencyRange.Clamp(403e6);
        device.SetSampleRate(Math.Min(2.048e6, capabilities.MaxSampleRate));
        device.SetCenterFrequency(target);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await device.StartAsync(timeout.Token);

        var total = 0;
        try
        {
            while (total < 100_000 && await device.Samples.WaitToReadAsync(timeout.Token))
            {
                while (device.Samples.TryRead(out var block))
                {
                    using (block)
                    {
                        total += block.Length;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Fall through to the assertion below.
        }

        await device.StopAsync();
        _output.WriteLine($"Received {total:N0} samples at {device.SampleRate:N0} S/s");

        Assert.True(total > 0, "No IQ samples were received from the device.");
    }
}
