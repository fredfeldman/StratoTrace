using StratoTrace.Core;
using StratoTrace.Sdr.Simulation;

namespace StratoTrace.Sdr.Tests;

public class SimulatorTests
{
    private const double SampleRate = 96_000;

    /// <summary>Instantaneous frequency (Hz) of each sample, as an FM discriminator gives it.</summary>
    private static double[] Discriminate(ReadOnlySpan<Complex32> samples)
    {
        var frequencies = new double[samples.Length];
        for (var i = 1; i < samples.Length; i++)
        {
            var a = samples[i];
            var b = samples[i - 1];
            var real = (a.Real * b.Real) + (a.Imaginary * b.Imaginary);
            var imaginary = (a.Imaginary * b.Real) - (a.Real * b.Imaginary);
            frequencies[i] = Math.Atan2(imaginary, real) * SampleRate / (2 * Math.PI);
        }

        return frequencies;
    }

    private static Complex32[] Transmit(SondeSignalProfile profile, double seconds, double offsetHz = 0)
    {
        var transmitter = new SimulatedTransmitter(profile, 404_000_000 + offsetHz, 1f, seed: 1);
        var samples = new Complex32[(int)(SampleRate * seconds)];
        transmitter.Render(samples, 404_000_000, SampleRate);
        return samples;
    }

    [Theory]
    [InlineData("RS41")]
    [InlineData("DFM-09/17")]
    [InlineData("M10")]
    [InlineData("Meisei iMS-100")]
    [InlineData("LMS6 (403 MHz)")]
    public void EachFrame_StartsWithTheTypesSyncHeader(string name)
    {
        // The header is what the decoders and dft_detect search for; demodulating the simulated
        // carrier must give it back, bit for bit, at the centre of each symbol.
        var profile = SondeSignalProfile.All.Single(p => p.Name == name);
        var frequencies = Discriminate(Transmit(profile, 0.05));
        var samplesPerSymbol = SampleRate / profile.SymbolRate;

        var decoded = new char[profile.HeaderBits.Length];
        for (var k = 0; k < decoded.Length; k++)
        {
            var centre = (int)((k + 0.5) * samplesPerSymbol);
            decoded[k] = frequencies[Math.Max(1, centre)] > 0 ? '1' : '0';
        }

        Assert.Equal(profile.HeaderBits, new string(decoded));
    }

    [Theory]
    [MemberData(nameof(Profiles))]
    public void EveryType_StaysWithinItsDeviation(string name)
    {
        var profile = SondeSignalProfile.All.Single(p => p.Name == name);
        var frequencies = Discriminate(Transmit(profile, 0.5));

        var peak = frequencies.Skip(1).Max(Math.Abs);
        Assert.InRange(peak, profile.DeviationHz * 0.7, profile.DeviationHz * 1.02);
    }

    public static TheoryData<string> Profiles()
    {
        var data = new TheoryData<string>();
        foreach (var profile in SondeSignalProfile.All)
        {
            data.Add(profile.Name);
        }

        return data;
    }

    [Fact]
    public void ManchesterTypes_NeverHoldOneFrequencyForMoreThanTwoSymbols()
    {
        // The data part of a Manchester signal changes at least every two symbols; that is what
        // gives DFM, M10 and Meisei their spectral shape.
        var profile = SondeSignalProfile.All.Single(p => p.Name == "DFM-09/17");
        var frequencies = Discriminate(Transmit(profile, 0.3));
        var samplesPerSymbol = SampleRate / profile.SymbolRate;

        var run = 0;
        var longest = 0;
        var previous = 0;
        for (var k = profile.HeaderBits.Length; k < (int)(0.3 * profile.SymbolRate) - 1; k++)
        {
            var sign = Math.Sign(frequencies[(int)((k + 0.5) * samplesPerSymbol)]);
            run = sign == previous ? run + 1 : 1;
            previous = sign;
            longest = Math.Max(longest, run);
        }

        Assert.InRange(longest, 1, 2);
    }

    [Fact]
    public void AnOffsetCarrier_IsCentredOnItsFrequency()
    {
        var profile = SondeSignalProfile.All.Single(p => p.Name == "RS41");
        var frequencies = Discriminate(Transmit(profile, 0.5, offsetHz: 20_000));

        Assert.InRange(frequencies.Skip(1).Average(), 19_000, 21_000);
    }

    [Fact]
    public void Sondes_AreSpreadAcrossTheWindow_OnA10kHzRaster_AwayFromTheCentre()
    {
        const double center = 404_800_000;
        const double rate = 1_000_000;

        var frequencies = SimulatedRadioDevice.PlaceSondes(SondeSignalProfile.All.Count, center, rate);

        Assert.Equal(frequencies.Length, frequencies.Distinct().Count());
        Assert.All(frequencies, f =>
        {
            Assert.InRange(f, center - (rate * 0.45), center + (rate * 0.45));
            Assert.True(Math.Abs(f - center) >= rate * 0.015, $"{f} is on the centre");
            Assert.Equal(0, f % 10_000);
        });
    }

    [Fact]
    public void ASingleSonde_SitsOffTheCentre()
    {
        var frequency = Assert.Single(SimulatedRadioDevice.PlaceSondes(1, 404_800_000, 1_000_000));

        Assert.Equal(404_900_000, frequency);
    }

    [Fact]
    public async Task TheDevice_StreamsBlocksStampedWithItsTuning()
    {
        await using var device = new SimulatedRadioDevice(SondeSignalProfile.All, 404_800_000, 1_000_000);
        await device.StartAsync();

        using var block = await device.Samples.ReadAsync();

        Assert.Equal(SimulatedRadioDevice.BlockSize, block.Length);
        Assert.Equal(404_800_000, block.CenterFrequency);
        Assert.Equal(1_000_000, block.SampleRate);
        Assert.Contains(block.Span.ToArray(), sample => sample.Magnitude > 0);
    }
}
