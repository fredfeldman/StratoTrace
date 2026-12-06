using StratoTrace.Core;
using StratoTrace.Dsp;

namespace StratoTrace.Dsp.Tests;

public class FftTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(1000)]
    public void NonPowerOfTwoSizes_AreRejected(int size) =>
        Assert.Throws<ArgumentException>(() => new Fft(size));

    [Fact]
    public void DcInput_ConcentratesAllEnergyInBinZero()
    {
        var fft = new Fft(16);
        var buffer = new Complex32[16];
        Array.Fill(buffer, new Complex32(1, 0));

        fft.Transform(buffer);

        Assert.Equal(16, buffer[0].Real, 3);
        for (var i = 1; i < buffer.Length; i++)
        {
            Assert.Equal(0, buffer[i].Magnitude, 3);
        }
    }

    [Fact]
    public void SingleComplexTone_LandsInItsOwnBin()
    {
        const int size = 64;
        const int toneBin = 7;

        var fft = new Fft(size);
        var buffer = new Complex32[size];
        for (var i = 0; i < size; i++)
        {
            var angle = 2.0 * Math.PI * toneBin * i / size;
            buffer[i] = new Complex32((float)Math.Cos(angle), (float)Math.Sin(angle));
        }

        fft.Transform(buffer);

        Assert.Equal(size, buffer[toneBin].Magnitude, 2);
        for (var i = 0; i < size; i++)
        {
            if (i != toneBin)
            {
                Assert.True(buffer[i].Magnitude < 0.01f, $"bin {i} leaked {buffer[i].Magnitude}");
            }
        }
    }

    [Fact]
    public void Transform_MatchesNaiveDft()
    {
        const int size = 32;
        var random = new Random(20260818);

        var input = new Complex32[size];
        for (var i = 0; i < size; i++)
        {
            input[i] = new Complex32(
                (float)((random.NextDouble() * 2) - 1),
                (float)((random.NextDouble() * 2) - 1));
        }

        var expected = NaiveDft(input);
        var actual = input.ToArray();
        new Fft(size).Transform(actual);

        for (var i = 0; i < size; i++)
        {
            Assert.Equal(expected[i].Real, actual[i].Real, 2);
            Assert.Equal(expected[i].Imaginary, actual[i].Imaginary, 2);
        }
    }

    [Fact]
    public void WrongBufferLength_IsRejected()
    {
        var fft = new Fft(8);
        Assert.Throws<ArgumentException>(() => fft.Transform(new Complex32[16]));
    }

    private static Complex32[] NaiveDft(ReadOnlySpan<Complex32> input)
    {
        var size = input.Length;
        var output = new Complex32[size];

        for (var k = 0; k < size; k++)
        {
            double real = 0;
            double imaginary = 0;

            for (var n = 0; n < size; n++)
            {
                var angle = -2.0 * Math.PI * k * n / size;
                var cos = Math.Cos(angle);
                var sin = Math.Sin(angle);
                real += (input[n].Real * cos) - (input[n].Imaginary * sin);
                imaginary += (input[n].Real * sin) + (input[n].Imaginary * cos);
            }

            output[k] = new Complex32((float)real, (float)imaginary);
        }

        return output;
    }
}

public class SpectrumAnalyzerTests
{
    [Fact]
    public void FullScaleDcTone_SitsNearZeroDbfs()
    {
        var analyzer = new SpectrumAnalyzer(256, WindowFunction.Hann);
        var samples = new Complex32[256];
        Array.Fill(samples, new Complex32(1, 0));
        var spectrum = new float[256];

        analyzer.Process(samples, spectrum);

        // DC lands at the centre bin after the FFT shift.
        Assert.Equal(0, spectrum[128], 1);
    }

    [Fact]
    public void Output_IsFftShifted_SoPositiveTonesSitAboveCentre()
    {
        const int size = 256;
        const int toneBin = 20;

        var analyzer = new SpectrumAnalyzer(size, WindowFunction.Hann);
        var samples = new Complex32[size];
        for (var i = 0; i < size; i++)
        {
            var angle = 2.0 * Math.PI * toneBin * i / size;
            samples[i] = new Complex32((float)Math.Cos(angle), (float)Math.Sin(angle));
        }

        var spectrum = new float[size];
        analyzer.Process(samples, spectrum);

        var peak = Array.IndexOf(spectrum, spectrum.Max());
        Assert.Equal((size / 2) + toneBin, peak);
    }

    [Fact]
    public void ShortBlock_IsZeroPaddedRatherThanRejected()
    {
        var analyzer = new SpectrumAnalyzer(128);
        var spectrum = new float[128];

        analyzer.Process(new Complex32[10], spectrum);

        Assert.All(spectrum, value => Assert.True(float.IsFinite(value)));
    }

    [Fact]
    public void Silence_ProducesFiniteFloorRatherThanNegativeInfinity()
    {
        var analyzer = new SpectrumAnalyzer(64);
        var spectrum = new float[64];

        analyzer.Process(new Complex32[64], spectrum);

        Assert.All(spectrum, value => Assert.True(value < -100 && float.IsFinite(value)));
    }

    [Fact]
    public void BinToFrequency_MapsCentreBinToTunedFrequency()
    {
        Assert.Equal(403e6, SpectrumAnalyzer.BinToFrequency(512, 1024, 403e6, 2.048e6));
        Assert.Equal(403e6 - 1.024e6, SpectrumAnalyzer.BinToFrequency(0, 1024, 403e6, 2.048e6));
    }

    [Fact]
    public void WrongDestinationLength_IsRejected()
    {
        var analyzer = new SpectrumAnalyzer(64);
        Assert.Throws<ArgumentException>(() => analyzer.Process(new Complex32[64], new float[32]));
    }
}
