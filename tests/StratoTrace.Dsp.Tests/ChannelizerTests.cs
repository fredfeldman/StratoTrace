using StratoTrace.Core;

namespace StratoTrace.Dsp.Tests;

public class FirDesignTests
{
    [Fact]
    public void LowPass_HasUnityDcGain()
    {
        var taps = FirDesign.LowPass(48_000, 5_000, 2_000);

        Assert.Equal(1.0, taps.Sum(), 4);
    }

    [Fact]
    public void LowPass_IsSymmetricForLinearPhase()
    {
        var taps = FirDesign.LowPass(48_000, 5_000, 2_000);

        for (var i = 0; i < taps.Length / 2; i++)
        {
            Assert.Equal(taps[i], taps[^(i + 1)], 6);
        }
    }

    [Fact]
    public void NarrowerTransition_NeedsMoreTaps()
    {
        var wide = FirDesign.LowPass(48_000, 5_000, 4_000);
        var narrow = FirDesign.LowPass(48_000, 5_000, 500);

        Assert.True(narrow.Length > wide.Length);
    }

    [Fact]
    public void TapCount_IsAlwaysOdd() =>
        Assert.Equal(1, FirDesign.LowPass(2_048_000, 8_000, 4_000).Length % 2);

    [Fact]
    public void CutoffAboveNyquist_IsRejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => FirDesign.LowPass(48_000, 30_000, 1_000));

    [Fact]
    public void EvenTapCount_IsRejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => FirDesign.LowPassWithTaps(48_000, 5_000, 64));
}

public class ComplexNcoTests
{
    [Fact]
    public void Mix_ShiftsAToneByTheOscillatorFrequency()
    {
        const double sampleRate = 48_000;
        const int size = 4096;

        // A tone at +6 kHz mixed by -6 kHz must land at DC.
        var input = Tone(sampleRate, 6_000, size);
        var output = new Complex32[size];

        new ComplexNco(sampleRate, -6_000).Mix(input, output);

        var mean = Mean(output);
        Assert.Equal(1.0, mean.Magnitude, 2);
    }

    [Fact]
    public void Phasor_DoesNotDriftOverManySamples()
    {
        const int size = 200_000;
        var input = new Complex32[size];
        Array.Fill(input, new Complex32(1, 0));
        var output = new Complex32[size];

        new ComplexNco(48_000, 1_234).Mix(input, output);

        // Renormalisation must keep unit magnitude across long runs.
        Assert.Equal(1.0, output[^1].Magnitude, 3);
    }

    [Fact]
    public void Reset_ReturnsThePhasorToZeroPhase()
    {
        var nco = new ComplexNco(48_000, 1_000);
        var scratch = new Complex32[100];
        var input = new Complex32[100];
        Array.Fill(input, new Complex32(1, 0));

        nco.Mix(input, scratch);
        var driftedFirst = scratch[0];
        nco.Reset();
        nco.Mix(input, scratch);

        Assert.Equal(new Complex32(1, 0), driftedFirst);
        Assert.Equal(new Complex32(1, 0), scratch[0]);
    }

    internal static Complex32[] Tone(double sampleRate, double frequency, int count, double amplitude = 1.0)
    {
        var samples = new Complex32[count];
        for (var i = 0; i < count; i++)
        {
            var angle = 2.0 * Math.PI * frequency * i / sampleRate;
            samples[i] = new Complex32(
                (float)(amplitude * Math.Cos(angle)),
                (float)(amplitude * Math.Sin(angle)));
        }

        return samples;
    }

    internal static Complex32 Mean(ReadOnlySpan<Complex32> samples)
    {
        double real = 0;
        double imaginary = 0;
        foreach (var sample in samples)
        {
            real += sample.Real;
            imaginary += sample.Imaginary;
        }

        return new Complex32((float)(real / samples.Length), (float)(imaginary / samples.Length));
    }
}

public class DecimatingFirFilterTests
{
    [Fact]
    public void Decimation_ReducesTheOutputRate()
    {
        var filter = new DecimatingFirFilter(FirDesign.LowPass(48_000, 4_000, 2_000), 4);
        var input = new Complex32[4000];
        var output = new Complex32[filter.MaxOutputFor(input.Length)];

        var written = filter.Process(input, output);

        Assert.Equal(1000, written);
    }

    [Fact]
    public void PassbandSignal_SurvivesWithItsAmplitude()
    {
        const double sampleRate = 48_000;
        var filter = new DecimatingFirFilter(FirDesign.LowPass(sampleRate, 4_000, 1_000), 1);

        var input = ComplexNcoTests.Tone(sampleRate, 500, 8192);
        var output = new Complex32[filter.MaxOutputFor(input.Length)];
        var written = filter.Process(input, output);

        // Skip the filter's startup transient before measuring.
        var settled = output.AsSpan(filter.TapCount, written - filter.TapCount);
        var average = 0.0;
        foreach (var sample in settled)
        {
            average += sample.Magnitude;
        }

        Assert.Equal(1.0, average / settled.Length, 2);
    }

    [Fact]
    public void StopbandSignal_IsStronglyAttenuated()
    {
        const double sampleRate = 48_000;
        var filter = new DecimatingFirFilter(FirDesign.LowPass(sampleRate, 3_000, 1_000), 1);

        var input = ComplexNcoTests.Tone(sampleRate, 15_000, 8192);
        var output = new Complex32[filter.MaxOutputFor(input.Length)];
        var written = filter.Process(input, output);

        var settled = output.AsSpan(filter.TapCount, written - filter.TapCount);
        var peak = 0.0;
        foreach (var sample in settled)
        {
            peak = Math.Max(peak, sample.Magnitude);
        }

        // Better than 60 dB down.
        Assert.True(peak < 0.001, $"stopband leakage was {peak}");
    }

    [Fact]
    public void UndersizedOutputBuffer_IsRejected()
    {
        var filter = new DecimatingFirFilter(FirDesign.LowPass(48_000, 4_000, 2_000), 2);
        Assert.Throws<ArgumentException>(() => filter.Process(new Complex32[1000], new Complex32[10]));
    }
}

public class ChannelExtractorTests
{
    [Fact]
    public void ReportsTheAchievableRateForAnIntegerDecimation()
    {
        var extractor = new ChannelExtractor(2_048_000, offsetHz: 0, targetSampleRate: 48_000);

        Assert.Equal(43, extractor.Decimation);
        Assert.Equal(2_048_000d / 43, extractor.OutputSampleRate, 3);
    }

    [Fact]
    public void SelectsTheWantedChannelAndRejectsItsNeighbour()
    {
        const double inputRate = 960_000;
        const int size = 200_000;

        // Two equal tones 100 kHz apart; we want the one at +120 kHz.
        var wanted = ComplexNcoTests.Tone(inputRate, 120_000, size);
        var interferer = ComplexNcoTests.Tone(inputRate, 20_000, size);
        var combined = new Complex32[size];
        for (var i = 0; i < size; i++)
        {
            combined[i] = wanted[i] + interferer[i];
        }

        var extractor = new ChannelExtractor(inputRate, offsetHz: 120_000, targetSampleRate: 20_000);
        var output = new Complex32[extractor.MaxOutputFor(size)];
        var written = extractor.Process(combined, output);

        // The wanted tone is now at DC, so the mean magnitude reflects only it.
        var settled = output.AsSpan(200, written - 200);
        var mean = ComplexNcoTests.Mean(settled);

        Assert.Equal(1.0, mean.Magnitude, 2);
    }

    [Fact]
    public void AtTenMspsAnInterfererJustOutsideTheChannelIsStronglyAttenuated()
    {
        const double inputRate = 10_000_000;
        const double channelOffset = 1_200_000;
        const int size = 2_000_000;

        var extractor = new ChannelExtractor(inputRate, channelOffset, targetSampleRate: 48_000);

        // Same output rate as a single-stage design, but split so no filter is starved of taps.
        Assert.Equal(208, extractor.Decimation);
        Assert.Equal(inputRate / 208, extractor.OutputSampleRate, 6);
        Assert.Equal(208, extractor.StageDecimations.Aggregate(1, (a, b) => a * b));
        Assert.True(extractor.StageDecimations.Count > 1);

        // An equal-strength neighbour 25 kHz above the wanted carrier, just beyond the channel's
        // 0.45 * 48 kS/s = 21.6 kHz stopband edge.
        var wanted = ComplexNcoTests.Tone(inputRate, channelOffset, size);
        var interferer = ComplexNcoTests.Tone(inputRate, channelOffset + 25_000, size);

        var wantedOnly = Run(new ChannelExtractor(inputRate, channelOffset, 48_000), wanted);
        var interfererOnly = Run(new ChannelExtractor(inputRate, channelOffset, 48_000), interferer);

        Assert.Equal(1.0, ComplexNcoTests.Mean(wantedOnly).Magnitude, 2);

        var leakage = 0.0;
        foreach (var sample in interfererOnly)
        {
            leakage = Math.Max(leakage, sample.Magnitude);
        }

        // Better than 60 dB down.
        Assert.True(leakage < 0.001, $"interferer leaked through at {20 * Math.Log10(leakage):F1} dB");

        static Complex32[] Run(ChannelExtractor extractor, Complex32[] input)
        {
            var output = new Complex32[extractor.MaxOutputFor(input.Length)];
            var written = extractor.Process(input, output);

            // Skip the filters' start-up transient.
            return output.AsSpan(500, written - 500).ToArray();
        }
    }

    [Fact]
    public void Upsampling_IsRejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new ChannelExtractor(48_000, 0, 96_000));
}

public class FmDemodulatorTests
{
    [Fact]
    public void FirstSample_IsNotASpike()
    {
        // A steady tone starting at phase pi: comparing against a fixed (1, 0) reference used to
        // emit a full-scale spike on the very first output sample.
        var input = new[] { new Complex32(-1, 0), new Complex32(-1, 0), new Complex32(-1, 0) };
        var output = new float[input.Length];
        var demodulator = new FmDemodulator(48_000, 4_800);

        demodulator.Process(input, output);
        Assert.All(output, value => Assert.Equal(0f, value, 4));

        demodulator.Reset();
        demodulator.Process(input, output);
        Assert.Equal(0f, output[0], 4);
    }

    [Fact]
    public void ConstantFrequencyOffset_ProducesAConstantLevel()
    {
        const double sampleRate = 48_000;
        const double deviation = 4_800;

        // A steady tone at half the deviation should sit at +0.5.
        var input = ComplexNcoTests.Tone(sampleRate, deviation / 2, 4096);
        var output = new float[input.Length];

        new FmDemodulator(sampleRate, deviation).Process(input, output);

        var settled = output.AsSpan(1);
        foreach (var value in settled)
        {
            Assert.Equal(0.5, value, 2);
        }
    }

    [Fact]
    public void PositiveAndNegativeOffsets_ProduceOppositeSigns()
    {
        const double sampleRate = 48_000;
        const double deviation = 2_400;

        var positive = new float[2048];
        var negative = new float[2048];

        new FmDemodulator(sampleRate, deviation)
            .Process(ComplexNcoTests.Tone(sampleRate, deviation, 2048), positive);
        new FmDemodulator(sampleRate, deviation)
            .Process(ComplexNcoTests.Tone(sampleRate, -deviation, 2048), negative);

        Assert.Equal(1.0, positive[100], 2);
        Assert.Equal(-1.0, negative[100], 2);
    }

    [Fact]
    public void RecoversAnFskBitPattern()
    {
        const double sampleRate = 48_000;
        const double deviation = 2_400;
        const int samplesPerBit = 10;

        bool[] bits = [true, false, false, true, true, false, true, false];

        var samples = new Complex32[bits.Length * samplesPerBit];
        double phase = 0;
        var index = 0;
        foreach (var bit in bits)
        {
            var frequency = bit ? deviation : -deviation;
            for (var i = 0; i < samplesPerBit; i++)
            {
                phase += 2.0 * Math.PI * frequency / sampleRate;
                samples[index++] = new Complex32((float)Math.Cos(phase), (float)Math.Sin(phase));
            }
        }

        var demodulated = new float[samples.Length];
        new FmDemodulator(sampleRate, deviation).Process(samples, demodulated);

        // Sample the middle of each bit and check the recovered polarity.
        for (var i = 0; i < bits.Length; i++)
        {
            var value = demodulated[(i * samplesPerBit) + (samplesPerBit / 2)];
            Assert.Equal(bits[i], value > 0);
        }
    }

    [Fact]
    public void UndersizedOutputBuffer_IsRejected()
    {
        var demodulator = new FmDemodulator(48_000, 2_400);
        Assert.Throws<ArgumentException>(() => demodulator.Process(new Complex32[100], new float[10]));
    }
}
