using System.Buffers.Binary;
using System.Text;
using StratoTrace.Core;

namespace StratoTrace.Sdr.Tests;

/// <summary>Parses small synthetic WAV/RF64 files to pin down header and sample-format handling.</summary>
public class WavIqReaderTests : IDisposable
{
    private const ushort Pcm = 1;
    private const ushort IeeeFloat = 3;
    private const ushort Extensible = 0xFFFE;

    private readonly List<string> _tempPaths = [];

    [Fact]
    public void Pcm16_IsScaledToUnitRange()
    {
        var data = new byte[8];
        BinaryPrimitives.WriteInt16LittleEndian(data, 16384);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(2), -32768);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(4), 0);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(6), -16384);

        using var reader = WavIqReader.Open(WriteFile(Riff(Fmt(Pcm, 16), data)));
        var samples = ReadAll(reader);

        Assert.False(reader.IsFloatingPoint);
        Assert.Equal([new Complex32(0.5f, -1f), new Complex32(0f, -0.5f)], samples);
    }

    [Fact]
    public void Pcm32Integer_IsDecodedAsIntegerNotFloat()
    {
        var data = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(data, 1 << 30);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), int.MinValue);

        using var reader = WavIqReader.Open(WriteFile(Riff(Fmt(Pcm, 32), data)));
        var samples = ReadAll(reader);

        Assert.Equal(32, reader.BitsPerSample);
        Assert.False(reader.IsFloatingPoint);
        Assert.Equal([new Complex32(0.5f, -1f)], samples);
    }

    [Fact]
    public void Float32_IsReadVerbatim()
    {
        var data = new byte[8];
        BinaryPrimitives.WriteSingleLittleEndian(data, 0.25f);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(4), -0.75f);

        using var reader = WavIqReader.Open(WriteFile(Riff(Fmt(IeeeFloat, 32), data)));

        Assert.True(reader.IsFloatingPoint);
        Assert.Equal([new Complex32(0.25f, -0.75f)], ReadAll(reader));
    }

    [Theory]
    [InlineData(Pcm, false)]
    [InlineData(IeeeFloat, true)]
    public void Extensible32_UsesTheSubformat(ushort subFormat, bool expectFloat)
    {
        var data = new byte[8];
        if (expectFloat)
        {
            BinaryPrimitives.WriteSingleLittleEndian(data, 0.5f);
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(4), -0.5f);
        }
        else
        {
            BinaryPrimitives.WriteInt32LittleEndian(data, 1 << 30);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), -(1 << 30));
        }

        using var reader = WavIqReader.Open(WriteFile(Riff(Fmt(Extensible, 32, subFormat), data)));

        Assert.Equal(expectFloat, reader.IsFloatingPoint);
        Assert.Equal([new Complex32(0.5f, -0.5f)], ReadAll(reader));
    }

    [Theory]
    [InlineData(Pcm, 24)]
    [InlineData(IeeeFloat, 64)]
    [InlineData(IeeeFloat, 16)]
    [InlineData((ushort)2, 16)] // Microsoft ADPCM
    public void UnsupportedFormats_AreRejected(ushort formatTag, int bits)
    {
        var path = WriteFile(Riff(Fmt(formatTag, bits), new byte[16]));

        var ex = Assert.Throws<InvalidDataException>(() => WavIqReader.Open(path));
        Assert.Contains("unsupported sample format", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExtensibleWithForeignSubformatGuid_IsRejected()
    {
        var fmt = Fmt(Extensible, 32, Pcm);
        fmt[8 + 24 + 15] ^= 0xFF; // corrupt the GUID tail

        var path = WriteFile(Riff(fmt, new byte[8]));

        Assert.Throws<InvalidDataException>(() => WavIqReader.Open(path));
    }

    [Fact]
    public void Rf64_TakesTheDataSizeFromDs64()
    {
        // Four frames on disk, but ds64 says only two belong to the data chunk. The 32-bit data
        // size is the 0xFFFFFFFF placeholder, so a reader that ignores ds64 would see four.
        var data = new byte[16];
        for (var i = 0; i < 8; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(i * 2), (short)(i * 1024));
        }

        var file = Rf64(dataSize: 8, Fmt(Pcm, 16), data);
        using var reader = WavIqReader.Open(WriteFile(file));

        Assert.Equal(2, reader.SampleCount);
        var samples = ReadAll(reader);
        Assert.Equal(2, samples.Length);
        Assert.Equal(new Complex32(2048 / 32768f, 3072 / 32768f), samples[1]);
    }

    [Fact]
    public void Rf64_DataSizeBeyondFourGigabytesIsNotTruncated()
    {
        // Only the header is synthesised; the claimed size is clamped to what is on disk, so the
        // sample count proves the 64-bit size was honoured rather than a 32-bit one.
        const long hugeSize = 5L * 1024 * 1024 * 1024;
        var file = Rf64(dataSize: hugeSize, Fmt(Pcm, 16), new byte[400]);

        using var reader = WavIqReader.Open(WriteFile(file));

        Assert.Equal(100, reader.SampleCount);
    }

    [Fact]
    public void Rf64_WithoutDs64_IsRejected()
    {
        using var buffer = new MemoryStream();
        WriteAscii(buffer, "RF64");
        WriteUInt32(buffer, uint.MaxValue);
        WriteAscii(buffer, "WAVE");
        buffer.Write(Fmt(Pcm, 16));
        WriteAscii(buffer, "data");
        WriteUInt32(buffer, uint.MaxValue);
        buffer.Write(new byte[8]);

        var path = WriteFile(buffer.ToArray());

        Assert.Throws<InvalidDataException>(() => WavIqReader.Open(path));
    }

    public void Dispose()
    {
        foreach (var path in _tempPaths.Where(File.Exists))
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
        }
    }

    private static Complex32[] ReadAll(WavIqReader reader)
    {
        var buffer = new Complex32[1024];
        var count = reader.ReadSamples(buffer);
        return buffer[..count];
    }

    private string WriteFile(byte[] content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"stratotrace-wav-{Guid.NewGuid():N}.wav");
        _tempPaths.Add(path);
        File.WriteAllBytes(path, content);
        return path;
    }

    /// <summary>A complete fmt chunk (header included) for a stereo 48 kHz stream.</summary>
    private static byte[] Fmt(ushort formatTag, int bits, ushort? subFormat = null)
    {
        var extensible = formatTag == Extensible;
        var body = new byte[extensible ? 40 : 16];
        const int channels = 2;
        const int sampleRate = 48_000;
        var blockAlign = channels * bits / 8;

        BinaryPrimitives.WriteUInt16LittleEndian(body, formatTag);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(2), channels);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(8), sampleRate * blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(12), (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(14), (ushort)bits);

        if (extensible)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(16), 22);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(18), (ushort)bits);
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(20), 0x3);

            // KSDATAFORMAT_SUBTYPE_xxx = {0000tttt-0000-0010-8000-00aa00389b71}
            var guid = new Guid($"{subFormat ?? Pcm:x8}-0000-0010-8000-00aa00389b71");
            guid.TryWriteBytes(body.AsSpan(24));
        }

        using var chunk = new MemoryStream();
        WriteAscii(chunk, "fmt ");
        WriteUInt32(chunk, (uint)body.Length);
        chunk.Write(body);
        return chunk.ToArray();
    }

    private static byte[] Riff(byte[] fmtChunk, byte[] data)
    {
        using var buffer = new MemoryStream();
        WriteAscii(buffer, "RIFF");
        WriteUInt32(buffer, (uint)(4 + fmtChunk.Length + 8 + data.Length));
        WriteAscii(buffer, "WAVE");
        buffer.Write(fmtChunk);
        WriteAscii(buffer, "data");
        WriteUInt32(buffer, (uint)data.Length);
        buffer.Write(data);
        return buffer.ToArray();
    }

    private static byte[] Rf64(long dataSize, byte[] fmtChunk, byte[] data)
    {
        using var buffer = new MemoryStream();
        WriteAscii(buffer, "RF64");
        WriteUInt32(buffer, uint.MaxValue);
        WriteAscii(buffer, "WAVE");

        WriteAscii(buffer, "ds64");
        WriteUInt32(buffer, 28);
        var ds64 = new byte[28];
        BinaryPrimitives.WriteInt64LittleEndian(ds64, 4 + 36 + fmtChunk.Length + 8 + dataSize);
        BinaryPrimitives.WriteInt64LittleEndian(ds64.AsSpan(8), dataSize);
        BinaryPrimitives.WriteInt64LittleEndian(ds64.AsSpan(16), dataSize / 4);
        buffer.Write(ds64); // table length 0

        buffer.Write(fmtChunk);
        WriteAscii(buffer, "data");
        WriteUInt32(buffer, uint.MaxValue);
        buffer.Write(data);
        return buffer.ToArray();
    }

    private static void WriteAscii(Stream stream, string text) => stream.Write(Encoding.ASCII.GetBytes(text));

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }
}
