using StratoTrace.Core;
using StratoTrace.Dsp;

namespace StratoTrace.App.Services;

/// <summary>
/// Averages a couple of seconds of the tuned window's spectrum for a carrier search. Asked for on
/// the UI thread, filled on the IQ thread: the request is only a flag, and the averager is touched
/// by the IQ thread alone, so a new request can never reset it while a block is being added.
/// </summary>
public sealed class WindowScan(int fftSize, int blocks = 40)
{
    private readonly SpectrumAverager _averager = new(fftSize);
    private readonly SpectrumAnalyzer _analyzer = new(fftSize, WindowFunction.BlackmanHarris);
    private readonly float[] _scratch = new float[fftSize];
    private volatile bool _requested;
    private volatile bool _cancelled;
    private int _remaining;
    private double _centerHz;

    /// <summary>True from the request until the average is handed back or the scan is cancelled.</summary>
    public bool IsActive => _requested || Volatile.Read(ref _remaining) > 0;

    /// <summary>Starts a scan with the next block, discarding one still in progress.</summary>
    public void Request()
    {
        _cancelled = false;
        _requested = true;
    }

    /// <summary>Drops a requested or running scan; nothing is handed back for it.</summary>
    public void Cancel()
    {
        _requested = false;
        _cancelled = true;
    }

    /// <summary>
    /// Adds one block, on the IQ thread. <paramref name="firstSpectrum"/> is the spectrum of the
    /// block's first FFT, already worked out for the display; the rest of the block is analysed
    /// here, because averaging a single FFT per block left carriers up to 600 Hz out. Returns the
    /// averaged spectrum once enough blocks are in, otherwise null. A retune restarts the scan, so
    /// one average never mixes two windows.
    /// </summary>
    public float[]? Add(IqBlock block, ReadOnlySpan<float> firstSpectrum)
    {
        if (_cancelled)
        {
            _cancelled = false;
            Volatile.Write(ref _remaining, 0);
        }

        if (_requested || (_remaining > 0 && Math.Abs(block.CenterFrequency - _centerHz) >= 1))
        {
            _requested = false;
            _averager.Reset();
            _centerHz = block.CenterFrequency;
            Volatile.Write(ref _remaining, blocks);
        }

        if (_remaining <= 0)
        {
            return null;
        }

        _averager.Add(firstSpectrum);
        var samples = block.Span;
        for (var offset = fftSize; offset + fftSize <= samples.Length; offset += fftSize)
        {
            _analyzer.Process(samples.Slice(offset, fftSize), _scratch);
            _averager.Add(_scratch);
        }

        if (Interlocked.Decrement(ref _remaining) > 0)
        {
            return null;
        }

        return _averager.Average();
    }
}
