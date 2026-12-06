using StratoTrace.Core;

namespace StratoTrace.Sdr.Simulation;

/// <summary>How the bits of a frame are put on the air.</summary>
public enum LineCoding
{
    /// <summary>Each line bit is one symbol (RS41, LMS6: the data is already whitened or coded).</summary>
    Nrz,

    /// <summary>Each data bit becomes "10" or "01", so the symbol rate is twice the bit rate.</summary>
    Manchester,

    /// <summary>Bytes framed as start bit, 8 data bits, stop bit (iMet-54).</summary>
    Uart8N1,

    /// <summary>
    /// Audio-frequency FSK: bits key a 1200 Hz (mark) or 2200 Hz (space) tone, which then
    /// frequency-modulates the carrier (iMet-4).
    /// </summary>
    Afsk,
}

/// <summary>
/// The on-air shape of one sonde type, used by the simulator to show what each type looks like
/// on the spectrum and waterfall. Symbol rates and sync headers are those the rs1729 decoders and
/// dft_detect look for; deviations are typical values, not exact transmitter specifications.
/// </summary>
public sealed record SondeSignalProfile
{
    public required string Name { get; init; }

    public required SondeType Type { get; init; }

    /// <summary>Line symbols per second (for Manchester, twice the data rate).</summary>
    public required double SymbolRate { get; init; }

    /// <summary>Peak frequency deviation of the carrier, in Hz.</summary>
    public required double DeviationHz { get; init; }

    /// <summary>
    /// Bandwidth-time product of the Gaussian filter that smooths each frequency step (GFSK).
    /// Smaller is smoother and narrower.
    /// </summary>
    public double GaussianBt { get; init; } = 1.0;

    public required LineCoding Coding { get; init; }

    /// <summary>The sync pattern at the start of every frame, as line bits ('0'/'1').</summary>
    public required string HeaderBits { get; init; }

    /// <summary>Time between frame starts; every type listed sends about one frame a second.</summary>
    public double FrameSeconds { get; init; } = 1.0;

    /// <summary>One line for the UI: what makes this type look the way it does.</summary>
    public required string Description { get; init; }

    public override string ToString() => Name;

    /// <summary>Every type the simulator can show, in the order offered.</summary>
    public static IReadOnlyList<SondeSignalProfile> All { get; } =
    [
        new()
        {
            Name = "RS41",
            Type = SondeType.Rs41,
            SymbolRate = 4800,
            DeviationHz = 2400,
            GaussianBt = 0.5,
            Coding = LineCoding.Nrz,
            HeaderBits = "00001000011011010101001110001000" + "01000100011010010100100000011111",
            Description = "GFSK 4800 baud, ±2.4 kHz",
        },
        new()
        {
            Name = "RS92",
            Type = SondeType.Rs92,
            SymbolRate = 4800,
            DeviationHz = 2400,
            GaussianBt = 0.5,
            Coding = LineCoding.Manchester,
            HeaderBits = "10100110011001101001" + "10100110011001101001" + "1010011001100110100110101010100110101001",
            Description = "GFSK 4800 baud Manchester (2400 bit/s), ±2.4 kHz",
        },
        new()
        {
            Name = "DFM-09/17",
            Type = SondeType.Dfm09,
            SymbolRate = 2500,
            DeviationHz = 1800,
            Coding = LineCoding.Manchester,
            HeaderBits = "10011010100110010101101001010101",
            Description = "FSK 2500 baud Manchester (1250 bit/s), ±1.8 kHz",
        },
        new()
        {
            Name = "M10",
            Type = SondeType.M10,
            SymbolRate = 9616,
            DeviationHz = 4800,
            Coding = LineCoding.Manchester,
            HeaderBits = "1001100110010100110010011001" + "1010",
            Description = "FSK 9616 baud Manchester (4808 bit/s), ±4.8 kHz: the widest",
        },
        new()
        {
            Name = "M20",
            Type = SondeType.M20,
            SymbolRate = 9600,
            DeviationHz = 4800,
            Coding = LineCoding.Manchester,
            HeaderBits = "1001100110010100110010011001" + "1010",
            Description = "FSK 9600 baud Manchester (4800 bit/s), ±4.8 kHz",
        },
        new()
        {
            Name = "iMet-4",
            Type = SondeType.Imet4,
            SymbolRate = 1200,
            DeviationHz = 4500,
            Coding = LineCoding.Afsk,
            HeaderBits = string.Empty,
            Description = "FM carrying 1200 bit/s audio tones (1200/2200 Hz), ±4.5 kHz: distinct sidebands",
        },
        new()
        {
            Name = "iMet-54",
            Type = SondeType.Imet54,
            SymbolRate = 4800,
            DeviationHz = 2400,
            GaussianBt = 0.5,
            Coding = LineCoding.Uart8N1,
            HeaderBits = "0000000001" + "0101010101" + "0001001001" + "0001001001",
            Description = "GFSK 4800 baud, 8N1 bytes, ±2.4 kHz",
        },
        new()
        {
            Name = "LMS6 (403 MHz)",
            Type = SondeType.Lms6,
            SymbolRate = 4800,
            DeviationHz = 2400,
            Coding = LineCoding.Nrz,
            HeaderBits = "0101011000001000" + "0001110010010111" + "0001101010100111" + "0011110100111110",
            Description = "FSK 4800 baud, convolutionally coded, ±2.4 kHz",
        },
        new()
        {
            Name = "Meisei iMS-100",
            Type = SondeType.MeiseiIms100,
            SymbolRate = 2400,
            DeviationHz = 1500,
            Coding = LineCoding.Manchester,
            HeaderBits = "110011001101001101001101010100101010110010101010",
            Description = "FSK 2400 baud Manchester (1200 bit/s), ±1.5 kHz: the narrowest",
        },
        new()
        {
            Name = "MRZ",
            Type = SondeType.Mrz,
            SymbolRate = 2400,
            DeviationHz = 1500,
            Coding = LineCoding.Manchester,
            HeaderBits = "1001100110011001" + "1001101010101010",
            Description = "FSK 2400 baud Manchester (1200 bit/s), ±1.5 kHz",
        },
    ];
}
