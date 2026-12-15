using System.Runtime.InteropServices;

namespace StratoTrace.App.Services;

/// <summary>
/// Plays mono audio on Windows' default sound device through waveOut (winmm), which every
/// Windows has, so no audio library is needed. A short ring of buffers is kept queued; when the
/// radio's clock runs ahead of the sound card's and the ring is full, new audio is dropped rather
/// than queued, so the sound never lags more than half a second behind the radio.
/// </summary>
internal sealed class WaveOutPlayer : IDisposable
{
    public const int SampleRate = 48_000;

    private const int BufferSamples = 2_400; // 50 ms
    private const int BufferCount = 10;      // 0.5 s at most queued
    private const uint WaveMapper = 0xFFFFFFFF;
    private const int WhdrDone = 0x1;

    private static readonly int HeaderSize = Marshal.SizeOf<WaveHeader>();
    private static readonly int FlagsOffset = (int)Marshal.OffsetOf<WaveHeader>(nameof(WaveHeader.Flags));

    private readonly IntPtr _device;
    private readonly IntPtr[] _headers = new IntPtr[BufferCount];
    private readonly IntPtr[] _data = new IntPtr[BufferCount];
    private readonly bool[] _queued = new bool[BufferCount];
    private readonly short[] _pending = new short[BufferSamples];
    private int _pendingCount;
    private bool _disposed;

    public WaveOutPlayer()
    {
        var format = new WaveFormat
        {
            FormatTag = 1, // PCM
            Channels = 1,
            SamplesPerSec = SampleRate,
            AvgBytesPerSec = SampleRate * 2,
            BlockAlign = 2,
            BitsPerSample = 16,
        };

        var result = waveOutOpen(out _device, WaveMapper, ref format, IntPtr.Zero, IntPtr.Zero, 0);
        if (result != 0)
        {
            throw new InvalidOperationException($"No sound device could be opened (waveOutOpen error {result}).");
        }

        for (var i = 0; i < BufferCount; i++)
        {
            _data[i] = Marshal.AllocHGlobal(BufferSamples * 2);
            _headers[i] = Marshal.AllocHGlobal(HeaderSize);
            var header = new WaveHeader { Data = _data[i], BufferLength = BufferSamples * 2 };
            Marshal.StructureToPtr(header, _headers[i], false);
            waveOutPrepareHeader(_device, _headers[i], HeaderSize);
        }
    }

    /// <summary>Queues samples (about -1..1); anything beyond that is clipped.</summary>
    public void Write(ReadOnlySpan<float> samples)
    {
        foreach (var sample in samples)
        {
            _pending[_pendingCount++] = (short)(Math.Clamp(sample, -1f, 1f) * short.MaxValue);
            if (_pendingCount == BufferSamples)
            {
                Flush();
                _pendingCount = 0;
            }
        }
    }

    private void Flush()
    {
        for (var i = 0; i < BufferCount; i++)
        {
            var flags = Marshal.ReadInt32(_headers[i], FlagsOffset);
            if (_queued[i] && (flags & WhdrDone) == 0)
            {
                continue; // Still playing or waiting to play.
            }

            Marshal.Copy(_pending, 0, _data[i], BufferSamples);
            Marshal.WriteInt32(_headers[i], FlagsOffset, flags & ~WhdrDone);
            _queued[i] = waveOutWrite(_device, _headers[i], HeaderSize) == 0;
            return;
        }

        // Every buffer is queued: the sound card is behind, so this block is dropped.
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        waveOutReset(_device);
        for (var i = 0; i < BufferCount; i++)
        {
            waveOutUnprepareHeader(_device, _headers[i], HeaderSize);
            Marshal.FreeHGlobal(_headers[i]);
            Marshal.FreeHGlobal(_data[i]);
        }

        waveOutClose(_device);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveFormat
    {
        public ushort FormatTag;
        public ushort Channels;
        public int SamplesPerSec;
        public int AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public IntPtr Data;
        public int BufferLength;
        public int BytesRecorded;
        public IntPtr User;
        public int Flags;
        public int Loops;
        public IntPtr Next;
        public IntPtr Reserved;
    }

#pragma warning disable SYSLIB1054 // Plain DllImport keeps this free of unsafe code.
    [DllImport("winmm.dll")]
    private static extern int waveOutOpen(out IntPtr device, uint deviceId, ref WaveFormat format, IntPtr callback, IntPtr instance, int flags);

    [DllImport("winmm.dll")]
    private static extern int waveOutPrepareHeader(IntPtr device, IntPtr header, int size);

    [DllImport("winmm.dll")]
    private static extern int waveOutUnprepareHeader(IntPtr device, IntPtr header, int size);

    [DllImport("winmm.dll")]
    private static extern int waveOutWrite(IntPtr device, IntPtr header, int size);

    [DllImport("winmm.dll")]
    private static extern int waveOutReset(IntPtr device);

    [DllImport("winmm.dll")]
    private static extern int waveOutClose(IntPtr device);
#pragma warning restore SYSLIB1054
}
