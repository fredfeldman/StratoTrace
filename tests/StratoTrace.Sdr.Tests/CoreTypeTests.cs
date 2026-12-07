using StratoTrace.Core;

namespace StratoTrace.Sdr.Tests;

public class IqBlockTests
{
    [Fact]
    public void Rent_ExposesRequestedLength()
    {
        using var block = IqBlock.Rent(1000, sampleIndex: 42, sampleRate: 2.4e6, centerFrequency: 403e6);

        Assert.Equal(1000, block.Length);
        Assert.Equal(1000, block.Span.Length);
        Assert.Equal(42, block.SampleIndex);
        Assert.Equal(2.4e6, block.SampleRate);
        Assert.Equal(403e6, block.CenterFrequency);
    }

    [Fact]
    public void Rent_MayReturnOversizedPoolArray_ButSpanIsExact()
    {
        // ArrayPool rounds up to a power of two; the block must not leak the extra capacity.
        using var block = IqBlock.Rent(1000, 0, 1, 1);

        Assert.Equal(1000, block.Span.Length);
        Assert.Equal(1000, block.Memory.Length);
    }

    [Fact]
    public void WrittenSamples_SurviveRoundTrip()
    {
        using var block = IqBlock.Rent(4, 0, 1, 1);
        var destination = block.WritableSpan;
        for (var i = 0; i < destination.Length; i++)
        {
            destination[i] = new Complex32(i, -i);
        }

        Assert.Equal(new Complex32(3, -3), block.Span[3]);
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var block = IqBlock.Rent(16, 0, 1, 1);
        block.Dispose();
        block.Dispose();

        Assert.Throws<ObjectDisposedException>(() => _ = block.Memory);
    }
}

public class Complex32Tests
{
    [Fact]
    public void Layout_MatchesInterleavedFloatPairs()
    {
        // SoapySDR CF32 buffers are cast directly to Complex32, so the size must stay at 8 bytes.
        Assert.Equal(8, System.Runtime.InteropServices.Marshal.SizeOf<Complex32>());
    }

    [Fact]
    public void Multiply_FollowsComplexArithmetic()
    {
        var product = new Complex32(1, 2) * new Complex32(3, 4);

        Assert.Equal(-5, product.Real, 5);
        Assert.Equal(10, product.Imaginary, 5);
    }

    [Fact]
    public void Magnitude_UsesPythagoras()
    {
        Assert.Equal(5, new Complex32(3, 4).Magnitude, 5);
        Assert.Equal(25, new Complex32(3, 4).MagnitudeSquared, 5);
    }

    [Fact]
    public void FromPolar_RoundTripsThroughMagnitudeAndPhase()
    {
        var value = Complex32.FromPolar(2, MathF.PI / 3);

        Assert.Equal(2, value.Magnitude, 4);
        Assert.Equal(MathF.PI / 3, value.Phase, 4);
    }

    [Fact]
    public void Conjugate_NegatesImaginaryPart() =>
        Assert.Equal(new Complex32(3, -4), new Complex32(3, 4).Conjugate());
}

public class ValueRangeTests
{
    [Fact]
    public void Contains_IsInclusive()
    {
        var range = new ValueRange(100, 200);

        Assert.True(range.Contains(100));
        Assert.True(range.Contains(200));
        Assert.False(range.Contains(99.9));
        Assert.False(range.Contains(200.1));
    }

    [Fact]
    public void Clamp_BoundsToRange()
    {
        var range = new ValueRange(400e6, 406e6);

        Assert.Equal(400e6, range.Clamp(1e6));
        Assert.Equal(406e6, range.Clamp(900e6));
        Assert.Equal(403e6, range.Clamp(403e6));
    }
}

public class RadioDeviceCapabilitiesTests
{
    [Theory]
    [InlineData(404_800_000, true)]   // "Use radio centre": exactly on the spike
    [InlineData(404_805_000, true)]   // a sonde 5 kHz off still overlaps it
    [InlineData(404_791_000, true)]
    [InlineData(404_810_000, false)]  // the next 10 kHz channel is clear
    [InlineData(404_700_000, false)]
    public void OnARadioWithoutDcCorrection_TheCentreIsFlagged(double frequencyHz, bool expected)
    {
        var hackRf = NewCapabilities() with { SupportsDcOffsetCorrection = false };

        Assert.Equal(expected, hackRf.IsOnCentreSpike(404_800_000, frequencyHz));
    }

    [Fact]
    public void ARadioThatCorrectsDc_HasNoCentreSpike()
    {
        var rspdx = NewCapabilities() with { SupportsDcOffsetCorrection = true };

        Assert.False(rspdx.IsOnCentreSpike(404_800_000, 404_800_000));
    }

    [Fact]
    public void MaxSampleRate_PrefersDiscreteList()
    {
        var capabilities = NewCapabilities() with { SampleRates = [250_000, 1_024_000, 2_048_000] };

        Assert.Equal(2_048_000, capabilities.MaxSampleRate);
    }

    [Theory]
    [InlineData("HackRF", 2_000_000)]
    [InlineData("HackRF One", 2_000_000)]
    [InlineData("RSPdx", 0)]
    [InlineData("R820T", 0)]
    public void HackRF_HasAMinimumUsableSampleRate(string hardwareKey, double expected)
    {
        // At 1 MS/s a HackRF aliases badly; see RadioDeviceCapabilities.MinimumUsableSampleRateFor.
        Assert.Equal(expected, RadioDeviceCapabilities.MinimumUsableSampleRateFor(hardwareKey));
    }

    [Fact]
    public void MaxSampleRate_FallsBackToRanges()
    {
        var capabilities = NewCapabilities() with
        {
            SampleRateRanges = [new ValueRange(62_500, 8_000_000)],
        };

        Assert.Equal(8_000_000, capabilities.MaxSampleRate);
    }

    [Fact]
    public void MaxSampleRate_IsZeroWhenDriverAdvertisesNothing() =>
        Assert.Equal(0, NewCapabilities().MaxSampleRate);

    private static RadioDeviceCapabilities NewCapabilities() => new()
    {
        HardwareKey = "test",
        FrequencyRange = new ValueRange(24e6, 1.7e9),
        OverallGainRange = new ValueRange(0, 49),
    };
}
