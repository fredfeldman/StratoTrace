using System.Numerics;
using StratoTrace.Core;

namespace StratoTrace.Dsp;

/// <summary>
/// In-place iterative radix-2 Cooley-Tukey FFT. Twiddle factors and the bit-reversal
/// permutation are precomputed per size, so instances should be reused.
/// </summary>
public sealed class Fft
{
    private readonly int[] _reversed;
    private readonly Complex32[] _twiddles;

    public Fft(int size)
    {
        if (size < 2 || (size & (size - 1)) != 0)
        {
            throw new ArgumentException("FFT size must be a power of two and at least 2.", nameof(size));
        }

        Size = size;
        _reversed = BuildBitReversal(size);
        _twiddles = BuildTwiddles(size);
    }

    public int Size { get; }

    public void Transform(Span<Complex32> buffer)
    {
        if (buffer.Length != Size)
        {
            throw new ArgumentException($"Expected {Size} samples, got {buffer.Length}.", nameof(buffer));
        }

        for (var i = 0; i < Size; i++)
        {
            var j = _reversed[i];
            if (j > i)
            {
                (buffer[i], buffer[j]) = (buffer[j], buffer[i]);
            }
        }

        for (var length = 2; length <= Size; length <<= 1)
        {
            var half = length >> 1;
            var step = Size / length;

            for (var start = 0; start < Size; start += length)
            {
                for (var offset = 0; offset < half; offset++)
                {
                    var twiddle = _twiddles[offset * step];
                    var upper = buffer[start + offset];
                    var lower = buffer[start + offset + half] * twiddle;

                    buffer[start + offset] = upper + lower;
                    buffer[start + offset + half] = new Complex32(
                        upper.Real - lower.Real, upper.Imaginary - lower.Imaginary);
                }
            }
        }
    }

    private static int[] BuildBitReversal(int size)
    {
        var bits = BitOperations.Log2((uint)size);
        var reversed = new int[size];

        for (var i = 0; i < size; i++)
        {
            var value = 0;
            for (var bit = 0; bit < bits; bit++)
            {
                if ((i & (1 << bit)) != 0)
                {
                    value |= 1 << (bits - 1 - bit);
                }
            }

            reversed[i] = value;
        }

        return reversed;
    }

    private static Complex32[] BuildTwiddles(int size)
    {
        var twiddles = new Complex32[size / 2];
        for (var i = 0; i < twiddles.Length; i++)
        {
            var angle = -2.0 * Math.PI * i / size;
            twiddles[i] = new Complex32((float)Math.Cos(angle), (float)Math.Sin(angle));
        }

        return twiddles;
    }
}
