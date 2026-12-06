using StratoTrace.Core;

namespace StratoTrace.Dsp.Tests;

/// <summary>
/// The oscillator advances by repeated complex multiplication, which is cheap but accumulates
/// rounding error. Magnitude drift is easy to spot; phase drift is not, and it shows up as a
/// frequency offset that stops a decoder locking on long captures.
/// </summary>
public class ComplexNcoAccuracyTests
{
    [Theory]
    [InlineData(10_000)]
    [InlineData(1_000_000)]
    [InlineData(4_000_000)]
    public void PhaseStaysAccurateOverLongRuns(int sampleCount)
    {
        const double sampleRate = 31_250;
        const double frequency = -10_242;

        var nco = new ComplexNco(sampleRate, frequency);

        var input = new Complex32[4096];
        Array.Fill(input, new Complex32(1, 0));
        var output = new Complex32[4096];

        var produced = 0;
        Complex32 last = default;

        while (produced < sampleCount)
        {
            var take = Math.Min(input.Length, sampleCount - produced);
            nco.Mix(input.AsSpan(0, take), output.AsSpan(0, take));
            last = output[take - 1];
            produced += take;
        }

        // Exact phase of the final sample.
        var exactPhase = 2.0 * Math.PI * frequency * (produced - 1) / sampleRate;
        var expected = new Complex32(
            (float)Math.Cos(exactPhase), (float)Math.Sin(exactPhase));

        var error = Math.Atan2(
            (double)last.Imaginary * expected.Real - (double)last.Real * expected.Imaginary,
            (double)last.Real * expected.Real + (double)last.Imaginary * expected.Imaginary);

        var degrees = Math.Abs(error) * 180.0 / Math.PI;

        Assert.True(
            degrees < 1.0,
            $"phase drifted {degrees:F2} degrees after {produced:N0} samples");
    }

    [Fact]
    public void MagnitudeStaysUnitOverLongRuns()
    {
        var nco = new ComplexNco(31_250, -10_242);
        var input = new Complex32[4096];
        Array.Fill(input, new Complex32(1, 0));
        var output = new Complex32[4096];

        for (var i = 0; i < 500; i++)
        {
            nco.Mix(input, output);
        }

        Assert.Equal(1.0, output[^1].Magnitude, 3);
    }

    [Fact]
    public void MixingAToneToBasebandLeavesADcTermWithStablePhase()
    {
        const double sampleRate = 31_250;
        const double toneFrequency = 10_242;
        const int count = 500_000;

        var nco = new ComplexNco(sampleRate, -toneFrequency);
        var input = new Complex32[4096];
        var output = new Complex32[4096];

        double sumReal = 0;
        double sumImaginary = 0;
        var produced = 0;

        while (produced < count)
        {
            for (var i = 0; i < input.Length; i++)
            {
                var angle = 2.0 * Math.PI * toneFrequency * (produced + i) / sampleRate;
                input[i] = new Complex32((float)Math.Cos(angle), (float)Math.Sin(angle));
            }

            nco.Mix(input, output);

            foreach (var sample in output)
            {
                sumReal += sample.Real;
                sumImaginary += sample.Imaginary;
            }

            produced += input.Length;
        }

        // A correctly mixed tone integrates coherently: the mean magnitude stays near 1.
        var magnitude = Math.Sqrt((sumReal * sumReal) + (sumImaginary * sumImaginary)) / produced;

        Assert.True(
            magnitude > 0.99,
            $"coherent integration gave {magnitude:F4}; phase error is destroying the DC term");
    }
}
