using System.Buffers;

namespace StratoTrace.Core;

/// <summary>
/// A block of IQ samples backed by a pooled array. The consumer owns the block and must
/// dispose it; failing to do so degrades to ordinary GC rather than corrupting data.
/// </summary>
public sealed class IqBlock : IDisposable
{
    private Complex32[]? _buffer;
    private readonly int _length;

    private IqBlock(Complex32[] buffer, int length, long sampleIndex, double sampleRate, double centerFrequency)
    {
        _buffer = buffer;
        _length = length;
        SampleIndex = sampleIndex;
        SampleRate = sampleRate;
        CenterFrequency = centerFrequency;
    }

    /// <summary>Index of the first sample since the stream was started.</summary>
    public long SampleIndex { get; }

    public double SampleRate { get; }

    public double CenterFrequency { get; }

    public int Length => _length;

    public ReadOnlySpan<Complex32> Span =>
        _buffer is null ? throw new ObjectDisposedException(nameof(IqBlock)) : _buffer.AsSpan(0, _length);

    public ReadOnlyMemory<Complex32> Memory =>
        _buffer is null ? throw new ObjectDisposedException(nameof(IqBlock)) : _buffer.AsMemory(0, _length);

    public static IqBlock Rent(int length, long sampleIndex, double sampleRate, double centerFrequency)
    {
        var buffer = ArrayPool<Complex32>.Shared.Rent(length);
        return new IqBlock(buffer, length, sampleIndex, sampleRate, centerFrequency);
    }

    /// <summary>Writable view used by the producer before the block is published.</summary>
    public Span<Complex32> WritableSpan =>
        _buffer is null ? throw new ObjectDisposedException(nameof(IqBlock)) : _buffer.AsSpan(0, _length);

    public void Dispose()
    {
        var buffer = Interlocked.Exchange(ref _buffer, null);
        if (buffer is not null)
        {
            ArrayPool<Complex32>.Shared.Return(buffer);
        }
    }
}
