using System.Buffers.Binary;
using System.Text;
using StratoTrace.Core;

namespace StratoTrace.Sdr;

/// <summary>
/// Reads IQ captures stored as WAV, the format SDR#, SDRuno, SDR Console and GQRX produce.
/// Stereo is interpreted as I/Q. The optional <c>auxi</c> chunk written by SDR# and SDRuno
/// carries the centre frequency and capture time, which are otherwise lost.
/// </summary>
public sealed class WavIqReader : IDisposable
{
    private const int WaveFormatPcm = 1;
    private const int WaveFormatIeeeFloat = 3;
    private const int WaveFormatExtensible = 0xFFFE;
    private const float Int32Scale = 2147483648f;

    /// <summary>
    /// The last 14 bytes shared by every KSDATAFORMAT_SUBTYPE GUID derived from a WAVE format tag
    /// (xxxxxxxx-0000-0010-8000-00aa00389b71); the first two bytes carry the tag itself.
    /// </summary>
    private static readonly byte[] SubFormatGuidTail =
        [0x00, 0x00, 0x00, 0x00, 0x10, 0x00, 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71];

    private readonly FileStream _stream;
    private readonly long _dataStart;
    private readonly long _dataLength;

    private WavIqReader(
        FileStream stream,
        long dataStart,
        long dataLength,
        int sampleRate,
        int bitsPerSample,
        int channels,
        bool isFloatingPoint,
        double? centerFrequency,
        DateTimeOffset? startTime)
    {
        _stream = stream;
        _dataStart = dataStart;
        _dataLength = dataLength;
        SampleRate = sampleRate;
        BitsPerSample = bitsPerSample;
        Channels = channels;
        IsFloatingPoint = isFloatingPoint;
        CenterFrequency = centerFrequency;
        StartTime = startTime;

        _stream.Position = _dataStart;
    }

    public int SampleRate { get; }

    public int BitsPerSample { get; }

    public int Channels { get; }

    /// <summary>True for 32-bit IEEE float samples; false for integer PCM.</summary>
    public bool IsFloatingPoint { get; }

    /// <summary>Centre frequency in Hz from the <c>auxi</c> chunk, when present.</summary>
    public double? CenterFrequency { get; }

    public DateTimeOffset? StartTime { get; }

    public int BytesPerFrame => Channels * (BitsPerSample / 8);

    public long SampleCount => _dataLength / BytesPerFrame;

    public TimeSpan Duration => TimeSpan.FromSeconds((double)SampleCount / SampleRate);

    public static WavIqReader Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);

        try
        {
            var header = new byte[12];
            ReadExactly(stream, header);

            var riffId = Encoding.ASCII.GetString(header, 0, 4);
            if (riffId is not ("RIFF" or "RF64" or "BW64") ||
                Encoding.ASCII.GetString(header, 8, 4) != "WAVE")
            {
                throw new InvalidDataException($"'{path}' is not a WAV file.");
            }

            // RF64/BW64 (EBU Tech 3306) store 0xFFFFFFFF in the 32-bit sizes and put the real
            // 64-bit sizes in a mandatory ds64 chunk that precedes fmt and data.
            var isRf64 = riffId != "RIFF";
            long? ds64DataSize = null;

            int sampleRate = 0, bitsPerSample = 0, channels = 0, formatTag = -1;
            long dataStart = 0, dataLength = 0;
            double? centerFrequency = null;
            DateTimeOffset? startTime = null;

            var chunkHeader = new byte[8];
            while (stream.Position <= stream.Length - 8)
            {
                ReadExactly(stream, chunkHeader);
                var id = Encoding.ASCII.GetString(chunkHeader, 0, 4);
                long size = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.AsSpan(4));

                if (id == "data" && isRf64 && size == uint.MaxValue)
                {
                    size = ds64DataSize
                        ?? throw new InvalidDataException($"'{path}' is RF64 but has no ds64 chunk before its data.");
                }

                var next = stream.Position + size + (size % 2);

                switch (id)
                {
                    case "ds64" when isRf64:
                    {
                        if (size < 24)
                        {
                            throw new InvalidDataException($"'{path}' has a truncated ds64 chunk.");
                        }

                        // riffSize (8), dataSize (8), sampleCount (8), table length (4), table.
                        var ds64 = new byte[24];
                        ReadExactly(stream, ds64);
                        var dataSize = BinaryPrimitives.ReadInt64LittleEndian(ds64.AsSpan(8));
                        if (dataSize < 0)
                        {
                            throw new InvalidDataException($"'{path}' has an invalid ds64 data size.");
                        }

                        ds64DataSize = dataSize;
                        break;
                    }

                    case "fmt ":
                    {
                        if (size < 16)
                        {
                            throw new InvalidDataException($"'{path}' has a truncated fmt chunk.");
                        }

                        // WAVEFORMATEXTENSIBLE is 40 bytes; the subformat GUID sits at offset 24.
                        var fmt = new byte[Math.Min(size, 40)];
                        ReadExactly(stream, fmt);
                        formatTag = BinaryPrimitives.ReadUInt16LittleEndian(fmt);
                        channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(2));
                        sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(fmt.AsSpan(4));
                        bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(14));

                        if (formatTag == WaveFormatExtensible)
                        {
                            if (fmt.Length < 40)
                            {
                                throw new InvalidDataException(
                                    $"'{path}' uses WAVE_FORMAT_EXTENSIBLE but its fmt chunk is truncated.");
                            }

                            formatTag = ReadExtensibleSubFormat(fmt.AsSpan(24, 16))
                                ?? throw new InvalidDataException(
                                    $"'{path}' uses an unsupported WAVE_FORMAT_EXTENSIBLE subformat.");
                        }

                        break;
                    }

                    case "auxi":
                    {
                        var auxi = new byte[Math.Min(size, 64)];
                        ReadExactly(stream, auxi);
                        startTime = TryReadSystemTime(auxi.AsSpan(0, 16));
                        if (auxi.Length >= 36)
                        {
                            var value = BinaryPrimitives.ReadUInt32LittleEndian(auxi.AsSpan(32));
                            if (value > 0)
                            {
                                centerFrequency = value;
                            }
                        }

                        break;
                    }

                    case "data":
                        dataStart = stream.Position;
                        dataLength = Math.Min(size, stream.Length - dataStart);
                        break;
                }

                if (dataStart > 0 && sampleRate > 0)
                {
                    break;
                }

                stream.Position = next;
            }

            if (sampleRate == 0 || dataStart == 0)
            {
                throw new InvalidDataException($"'{path}' has no usable fmt/data chunks.");
            }

            if (channels != 2)
            {
                throw new InvalidDataException(
                    $"'{path}' has {channels} channel(s); an IQ capture must be stereo.");
            }

            var isFloat = (formatTag, bitsPerSample) switch
            {
                (WaveFormatPcm, 8 or 16 or 32) => false,
                (WaveFormatIeeeFloat, 32) => true,
                _ => throw new InvalidDataException(
                    $"'{path}' has an unsupported sample format (format tag {formatTag}, {bitsPerSample} bits); " +
                    "supported are 8/16/32-bit integer PCM and 32-bit IEEE float."),
            };

            return new WavIqReader(
                stream, dataStart, dataLength, sampleRate, bitsPerSample, channels, isFloat, centerFrequency, startTime);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Reads up to <paramref name="destination"/>.Length samples. Returns 0 at end of data.</summary>
    public int ReadSamples(Span<Complex32> destination)
    {
        var frameSize = BytesPerFrame;
        var remaining = _dataStart + _dataLength - _stream.Position;
        if (remaining <= 0)
        {
            return 0;
        }

        var wanted = (int)Math.Min(destination.Length, remaining / frameSize);
        if (wanted == 0)
        {
            return 0;
        }

        var raw = new byte[wanted * frameSize];
        var read = _stream.Read(raw, 0, raw.Length);
        var count = read / frameSize;

        for (var i = 0; i < count; i++)
        {
            var offset = i * frameSize;
            destination[i] = BitsPerSample switch
            {
                8 => new Complex32((raw[offset] - 127.5f) / 127.5f, (raw[offset + 1] - 127.5f) / 127.5f),
                16 => new Complex32(
                    BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(offset)) / 32768f,
                    BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(offset + 2)) / 32768f),
                _ when IsFloatingPoint => new Complex32(
                    BinaryPrimitives.ReadSingleLittleEndian(raw.AsSpan(offset)),
                    BinaryPrimitives.ReadSingleLittleEndian(raw.AsSpan(offset + 4))),
                _ => new Complex32(
                    BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(offset)) / Int32Scale,
                    BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(offset + 4)) / Int32Scale),
            };
        }

        return count;
    }

    public void Rewind() => _stream.Position = _dataStart;

    public void Dispose() => _stream.Dispose();

    /// <summary>Maps a WAVE_FORMAT_EXTENSIBLE subformat GUID back to its format tag, or null if it is not one.</summary>
    private static int? ReadExtensibleSubFormat(ReadOnlySpan<byte> guid) =>
        guid[2..].SequenceEqual(SubFormatGuidTail)
            ? BinaryPrimitives.ReadUInt16LittleEndian(guid)
            : null;

    private static DateTimeOffset? TryReadSystemTime(ReadOnlySpan<byte> value)
    {
        // Windows SYSTEMTIME: year, month, dayOfWeek, day, hour, minute, second, milliseconds.
        var year = BinaryPrimitives.ReadUInt16LittleEndian(value);
        var month = BinaryPrimitives.ReadUInt16LittleEndian(value[2..]);
        var day = BinaryPrimitives.ReadUInt16LittleEndian(value[6..]);
        var hour = BinaryPrimitives.ReadUInt16LittleEndian(value[8..]);
        var minute = BinaryPrimitives.ReadUInt16LittleEndian(value[10..]);
        var second = BinaryPrimitives.ReadUInt16LittleEndian(value[12..]);

        if (year is < 1970 or > 2200 || month is < 1 or > 12 || day is < 1 or > 31)
        {
            return null;
        }

        try
        {
            return new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan.Zero);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static void ReadExactly(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            total += read;
        }
    }
}
