using StratoTrace.Core;

namespace StratoTrace.Decoders;

/// <summary>
/// How to launch one rs1729 decoder. The decoders read interleaved IQ from stdin when given
/// <c>- &lt;sample-rate&gt; &lt;bits&gt;</c> and emit one JSON object per line on stdout.
/// </summary>
public sealed record DecoderProcessOptions
{
    public required SondeType SondeType { get; init; }

    public required string ExecutablePath { get; init; }

    /// <summary>Sample rate of the IQ written to the decoder's stdin.</summary>
    public required int SampleRate { get; init; }

    /// <summary>Normalised offset (-0.5..0.5) of the sonde within the supplied IQ stream.</summary>
    public double NormalizedOffset { get; init; }

    /// <summary>Enable Reed-Solomon error correction.</summary>
    public bool ErrorCorrection { get; init; } = true;

    /// <summary>Request pressure/temperature/humidity output.</summary>
    public bool Ptu { get; init; } = true;

    /// <summary>IQ low-pass inside the decoder, recommended for wideband input.</summary>
    public bool LowPassIq { get; init; } = true;

    /// <summary>Transmit frequency in Hz, echoed back in the JSON as kHz when supplied.</summary>
    public int? FrequencyHz { get; init; }

    public TimeSpan RestartDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Give up after this many consecutive crashes. A run that lasts at least
    /// <see cref="StableRunTime"/> resets the count. Zero disables restarting.
    /// </summary>
    public int MaxRestarts { get; init; } = 5;

    /// <summary>
    /// How long a decoder must run before its exit is treated as a fresh failure rather than
    /// part of a crash loop, so occasional crashes hours apart never exhaust <see cref="MaxRestarts"/>.
    /// </summary>
    public TimeSpan StableRunTime { get; init; } = TimeSpan.FromMinutes(1);

    public IReadOnlyList<string> BuildArguments()
    {
        var arguments = new List<string>();

        // rs1729 parses options left to right and the last one wins. In rs41mod/rs92mod "--json"
        // itself selects ecc level 2, and a later plain "--ecc" would lower it back to level 1,
        // so the ecc flag must come before "--json" (and asks for level 2 explicitly there).
        if (ErrorCorrection)
        {
            arguments.Add(SondeType is SondeType.Rs41 or SondeType.Rs92 ? "--ecc2" : "--ecc");
        }

        arguments.Add("--json");

        if (Ptu)
        {
            arguments.Add("--ptu");
        }

        arguments.Add("--IQ");
        arguments.Add(NormalizedOffset.ToString("0.0####", System.Globalization.CultureInfo.InvariantCulture));

        if (LowPassIq)
        {
            arguments.Add("--lpIQ");
        }

        if (FrequencyHz is > 0)
        {
            // rs1729 spells this --jsn_cfq and expects Hz; it divides down to kHz internally.
            arguments.Add("--jsn_cfq");
            arguments.Add(FrequencyHz.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        // Raw interleaved float32 IQ on stdin: "-" <sample rate> <bits per sample>.
        arguments.Add("-");
        arguments.Add(SampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture));
        arguments.Add("32");

        return arguments;
    }
}
