using StratoTrace.Core;
using StratoTrace.Dsp;
using Xunit.Abstractions;

namespace StratoTrace.Sdr.Tests;

/// <summary>
/// Points the carrier detector at a real recording with no prior knowledge of where the sonde
/// is, and checks it independently arrives at the frequency that actually decodes.
/// </summary>
public class CarrierSearchOnCaptureTests
{
    private static readonly string CapturePath =
        ReferenceCapture.Path;

    // Established by decoding: 477 frames came out at this carrier.
    private const double KnownCarrierHz = 405_810_482;

    private readonly ITestOutputHelper _output;

    public CarrierSearchOnCaptureTests(ITestOutputHelper output) => _output = output;

    [SkippableFact]
    public void FindsTheSondeCarrierWithoutBeingToldWhereItIs()
    {
        Skip.IfNot(File.Exists(CapturePath), $"Capture not found at {CapturePath}");

        const int fftSize = 4096;

        using var reader = WavIqReader.Open(CapturePath);
        var centre = reader.CenterFrequency ?? 0;

        var analyzer = new SpectrumAnalyzer(fftSize, WindowFunction.BlackmanHarris);
        var samples = new Complex32[fftSize];
        var spectrum = new float[fftSize];
        var average = new double[fftSize];
        var frames = 0;

        while (frames < 400 && reader.ReadSamples(samples) == fftSize)
        {
            analyzer.Process(samples, spectrum);
            for (var i = 0; i < fftSize; i++)
            {
                average[i] += spectrum[i];
            }

            frames++;
        }

        var averaged = new float[fftSize];
        for (var i = 0; i < fftSize; i++)
        {
            averaged[i] = (float)(average[i] / frames);
        }

        var detector = new CarrierDetector();
        var candidates = detector.Detect(averaged, centre, reader.SampleRate);

        _output.WriteLine($"noise floor: {CarrierDetector.EstimateNoiseFloor(averaged):F1} dBFS");
        _output.WriteLine($"{candidates.Count} candidate(s):");
        foreach (var candidate in candidates)
        {
            _output.WriteLine($"  {candidate}");
        }

        Assert.NotEmpty(candidates);

        // The top candidate should be the FSK pair, and it should land on the known carrier.
        var best = candidates[0];
        Assert.True(best.IsFskPair, "expected the sonde to be identified by its FSK tone pair");

        var errorHz = Math.Abs(best.FrequencyHz - KnownCarrierHz);
        _output.WriteLine($"best {best.FrequencyHz:N0} Hz, known {KnownCarrierHz:N0} Hz, error {errorHz:N0} Hz");

        // Well inside the decoder's capture range for a 4.8 kHz-shift sonde.
        Assert.True(errorHz < 1_000, $"carrier was {errorHz:N0} Hz from the known value");
    }
}
