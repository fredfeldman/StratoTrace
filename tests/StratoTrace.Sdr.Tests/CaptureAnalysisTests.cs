using StratoTrace.Core;
using StratoTrace.Dsp;
using Xunit.Abstractions;

namespace StratoTrace.Sdr.Tests;

/// <summary>
/// Reads a real IQ capture and reports where the signal sits, which is what determines the
/// channel offset a decoder must be given. Skips when the capture is not present.
/// </summary>
public class CaptureAnalysisTests
{
    private static readonly string CapturePath =
        ReferenceCapture.Path;

    private readonly ITestOutputHelper _output;

    public CaptureAnalysisTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public void ReadsHeaderAndAuxiMetadata()
    {
        Skip.IfNot(File.Exists(CapturePath), $"Capture not found at {CapturePath}");

        using var reader = WavIqReader.Open(CapturePath);

        _output.WriteLine($"sample rate : {reader.SampleRate:N0} S/s");
        _output.WriteLine($"bit depth   : {reader.BitsPerSample}");
        _output.WriteLine($"channels    : {reader.Channels}");
        _output.WriteLine($"centre freq : {reader.CenterFrequency:N0} Hz");
        _output.WriteLine($"start time  : {reader.StartTime:u}");
        _output.WriteLine($"samples     : {reader.SampleCount:N0}");
        _output.WriteLine($"duration    : {reader.Duration:g}");

        Assert.Equal(31_250, reader.SampleRate);
        Assert.Equal(16, reader.BitsPerSample);
        Assert.Equal(2, reader.Channels);
        Assert.Equal(405_800_240, reader.CenterFrequency);
    }

    [SkippableFact]
    public void LocatesTheStrongestCarrierInTheCapture()
    {
        Skip.IfNot(File.Exists(CapturePath), $"Capture not found at {CapturePath}");

        const int fftSize = 4096;

        using var reader = WavIqReader.Open(CapturePath);
        var analyzer = new SpectrumAnalyzer(fftSize, WindowFunction.BlackmanHarris);

        var samples = new Complex32[fftSize];
        var spectrum = new float[fftSize];
        var average = new double[fftSize];
        var frames = 0;

        // Average across the capture so a bursty signal still shows up.
        while (frames < 400 && reader.ReadSamples(samples) == fftSize)
        {
            analyzer.Process(samples, spectrum);
            for (var i = 0; i < fftSize; i++)
            {
                average[i] += spectrum[i];
            }

            frames++;
        }

        Assert.True(frames > 0, "capture produced no full FFT frames");

        for (var i = 0; i < fftSize; i++)
        {
            average[i] /= frames;
        }

        var noiseFloor = average.OrderBy(value => value).ElementAt(fftSize / 2);
        var peakBin = 0;
        for (var i = 1; i < fftSize; i++)
        {
            if (average[i] > average[peakBin])
            {
                peakBin = i;
            }
        }

        var peakOffset = SpectrumAnalyzer.BinToFrequency(peakBin, fftSize, 0, reader.SampleRate);
        var centre = reader.CenterFrequency ?? 0;

        _output.WriteLine($"frames averaged : {frames}");
        _output.WriteLine($"noise floor     : {noiseFloor:F1} dBFS");
        _output.WriteLine($"peak            : {average[peakBin]:F1} dBFS, {average[peakBin] - noiseFloor:F1} dB above floor");
        _output.WriteLine($"peak offset     : {peakOffset:N0} Hz from centre");
        _output.WriteLine($"absolute freq   : {centre + peakOffset:N0} Hz");
        _output.WriteLine($"normalised (--IQ): {peakOffset / reader.SampleRate:F4}");

        // Report the strongest few peaks, separated so one carrier is not listed repeatedly.
        var reported = new List<int>();
        foreach (var bin in Enumerable.Range(0, fftSize).OrderByDescending(i => average[i]))
        {
            if (reported.Any(existing => Math.Abs(existing - bin) < 40))
            {
                continue;
            }

            reported.Add(bin);
            var offset = SpectrumAnalyzer.BinToFrequency(bin, fftSize, 0, reader.SampleRate);
            _output.WriteLine(
                $"  candidate: {offset,9:N0} Hz  ->  {centre + offset,12:N0} Hz   " +
                $"{average[bin] - noiseFloor,5:F1} dB");

            if (reported.Count >= 6)
            {
                break;
            }
        }

        Assert.True(
            average[peakBin] - noiseFloor > 3,
            "no carrier stands out above the noise floor");
    }
}
