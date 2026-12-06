using StratoTrace.Core;

namespace StratoTrace.Decoders.Tests;

public class DecoderProcessOptionsTests
{
    [Fact]
    public void BuildsTheRawIqInvocationTheDecodersExpect()
    {
        var options = new DecoderProcessOptions
        {
            SondeType = SondeType.Rs41,
            ExecutablePath = "rs41mod.exe",
            SampleRate = 48_000,
            NormalizedOffset = 0.0,
        };

        var arguments = options.BuildArguments();

        // Trailing "- <rate> 32" is what selects raw interleaved float32 IQ on stdin.
        Assert.Equal(["--ecc2", "--json", "--ptu", "--IQ", "0.0", "--lpIQ", "-", "48000", "32"], arguments);
    }

    [Theory]
    [InlineData(SondeType.Rs41, "--ecc2")]
    [InlineData(SondeType.Rs92, "--ecc2")]
    [InlineData(SondeType.Dfm09, "--ecc")]
    [InlineData(SondeType.Lms6, "--ecc")]
    public void EccFlagPrecedesJsonSoItCannotLowerTheJsonEccLevel(SondeType type, string expectedFlag)
    {
        var arguments = new DecoderProcessOptions
        {
            SondeType = type,
            ExecutablePath = "decoder.exe",
            SampleRate = 48_000,
        }.BuildArguments().ToList();

        // rs41mod/rs92mod: "--json" sets ecc=2, a later "--ecc" would reset it to 1.
        Assert.Contains(expectedFlag, arguments);
        Assert.True(arguments.IndexOf(expectedFlag) < arguments.IndexOf("--json"));
    }

    [Fact]
    public void OffsetUsesInvariantDecimalSeparator()
    {
        var original = Thread.CurrentThread.CurrentCulture;
        try
        {
            // A comma separator here would silently corrupt the decoder's argument parsing.
            Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");

            var arguments = new DecoderProcessOptions
            {
                SondeType = SondeType.Rs41,
                ExecutablePath = "rs41mod.exe",
                SampleRate = 48_000,
                NormalizedOffset = -0.25,
            }.BuildArguments();

            Assert.Contains("-0.25", arguments);
            Assert.DoesNotContain("-0,25", arguments);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = original;
        }
    }

    [Fact]
    public void OptionalFlagsAreOmittedWhenDisabled()
    {
        var arguments = new DecoderProcessOptions
        {
            SondeType = SondeType.Rs41,
            ExecutablePath = "rs41mod.exe",
            SampleRate = 48_000,
            ErrorCorrection = false,
            Ptu = false,
            LowPassIq = false,
        }.BuildArguments();

        Assert.DoesNotContain("--ecc", arguments);
        Assert.DoesNotContain("--ecc2", arguments);
        Assert.DoesNotContain("--ptu", arguments);
        Assert.DoesNotContain("--lpIQ", arguments);
    }

    [Fact]
    public void FrequencyIsPassedThroughForJsonEcho()
    {
        var arguments = new DecoderProcessOptions
        {
            SondeType = SondeType.Rs41,
            ExecutablePath = "rs41mod.exe",
            SampleRate = 48_000,
            FrequencyHz = 404_500_000,
        }.BuildArguments();

        // rs1729 names this --jsn_cfq and wants Hz; --json_freq is not a real option.
        Assert.Contains("--jsn_cfq", arguments);
        Assert.Contains("404500000", arguments);
    }
}
