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

    /// <summary>
    /// Track the sonde's carrier offset ("--dc"): the decoder acquires with a wider filter, then
    /// follows the carrier as it drifts, so a slightly off-centre or drifting sonde keeps all of
    /// its signal inside the channel filter. Off by default: the channel extractor already
    /// centres the sonde, and on a centred channel the wider acquisition filter only lets in noise.
    /// On the 2022 RS41 reference capture with added noise it cut decoded frames by 80-90%.
    /// </summary>
    public bool FrequencyTracking { get; init; }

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

    /// <summary>
    /// The types whose decoder has an error-correction switch. The rs1729 decoders take any option
    /// they don't know as the name of the input file and exit at once, so an M10/M20 decoder
    /// given "--ecc" never decoded anything.
    /// </summary>
    private static bool HasEccOption(SondeType type) => type is SondeType.Rs41 or SondeType.Rs92
        or SondeType.Dfm09 or SondeType.Dfm17 or SondeType.Imet54 or SondeType.Lms6
        or SondeType.MeiseiIms100 or SondeType.MeiseiRs11g or SondeType.Mrz;

    /// <summary>The types whose decoder has "--ptu". lms6Xmod has none; it always sends what it has.</summary>
    private static bool HasPtuOption(SondeType type) => type is SondeType.Rs41 or SondeType.Rs92
        or SondeType.Dfm09 or SondeType.Dfm17 or SondeType.M10 or SondeType.M20 or SondeType.Imet54
        or SondeType.MeiseiIms100 or SondeType.MeiseiRs11g or SondeType.Mrz;

    public IReadOnlyList<string> BuildArguments()
    {
        var arguments = new List<string>();

        // rs1729 parses options left to right and the last one wins. In rs41mod/rs92mod "--json"
        // itself selects ecc level 2, and a later plain "--ecc" would lower it back to level 1,
        // so the ecc flag must come before "--json" (and asks for level 2 explicitly there).
        if (ErrorCorrection && HasEccOption(SondeType))
        {
            arguments.Add(SondeType is SondeType.Rs41 or SondeType.Rs92 ? "--ecc2" : "--ecc");
        }

        arguments.Add("--json");

        // RS41 only: "--ecc3" adds soft-decision repair. When Reed-Solomon fails, it retries with
        // the least reliable bytes marked as erasures and with uncertain bits flipped, recovering
        // frames from noise that level 2 rejects. It must follow "--json", which sets level 2.
        if (ErrorCorrection && SondeType is SondeType.Rs41)
        {
            arguments.Add("--ecc3");
        }

        if (Ptu && HasPtuOption(SondeType))
        {
            arguments.Add("--ptu");
        }

        // imet4iq (iMet-4) is a separate program from the demod/mod decoders and spells the
        // baseband-IQ switch in lower case; it has neither --ecc nor --ptu.
        arguments.Add(SondeType == SondeType.Imet4 ? "--iq" : "--IQ");
        arguments.Add(NormalizedOffset.ToString("0.0####", System.Globalization.CultureInfo.InvariantCulture));

        if (LowPassIq)
        {
            arguments.Add("--lpIQ");
        }

        if (FrequencyTracking)
        {
            arguments.Add("--dc");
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
