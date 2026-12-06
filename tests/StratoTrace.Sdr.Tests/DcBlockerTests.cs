using StratoTrace.Core;

namespace StratoTrace.Sdr.Tests;

public class DcBlockerTests
{
    private const double SampleRate = 2_000_000;

    private static Complex32[] ToneWithOffset(double toneHz, float offset, int count)
    {
        var samples = new Complex32[count];
        for (var i = 0; i < count; i++)
        {
            var phase = 2 * Math.PI * toneHz * i / SampleRate;
            samples[i] = new Complex32(offset + (0.1f * (float)Math.Cos(phase)), offset + (0.1f * (float)Math.Sin(phase)));
        }

        return samples;
    }

    private static (double Real, double Imaginary) Mean(ReadOnlySpan<Complex32> samples)
    {
        double real = 0, imaginary = 0;
        foreach (var sample in samples)
        {
            real += sample.Real;
            imaginary += sample.Imaginary;
        }

        return (real / samples.Length, imaginary / samples.Length);
    }

    [Fact]
    public void TheCentreOffset_IsRemoved_WhileANearbySignalIsKept()
    {
        // A HackRF-style DC offset of 0.05, with a sonde 10 kHz off centre.
        var samples = ToneWithOffset(10_000, 0.05f, 400_000);

        new DcBlocker().Process(samples, SampleRate);

        var settled = samples.AsSpan(200_000);
        var (real, imaginary) = Mean(settled);
        Assert.InRange(Math.Abs(real), 0, 0.001);
        Assert.InRange(Math.Abs(imaginary), 0, 0.001);

        // The tone keeps its amplitude.
        var power = 0.0;
        foreach (var sample in settled)
        {
            power += sample.MagnitudeSquared;
        }

        Assert.InRange(Math.Sqrt(power / settled.Length), 0.098, 0.102);
    }

    [Fact]
    public void AnOffsetThatChanges_IsTrackedAcrossBlocks()
    {
        var blocker = new DcBlocker();
        blocker.Process(ToneWithOffset(10_000, 0.05f, 100_000), SampleRate);

        // Retuned: the offset moves; within a few time constants it is gone again.
        var after = ToneWithOffset(10_000, -0.03f, 400_000);
        blocker.Process(after, SampleRate);

        var (real, _) = Mean(after.AsSpan(300_000));
        Assert.InRange(Math.Abs(real), 0, 0.001);
    }
}
