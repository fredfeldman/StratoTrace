namespace StratoTrace.Dsp;

/// <summary>Windowed-sinc FIR design. Coefficients are real and symmetric (linear phase).</summary>
public static class FirDesign
{
    /// <summary>
    /// Designs a low-pass filter. <paramref name="cutoffHz"/> is the -6 dB point and
    /// <paramref name="transitionHz"/> sets the taper width, which determines the tap count.
    /// </summary>
    public static float[] LowPass(double sampleRate, double cutoffHz, double transitionHz)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cutoffHz);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(transitionHz);

        if (cutoffHz >= sampleRate / 2)
        {
            throw new ArgumentOutOfRangeException(
                nameof(cutoffHz), cutoffHz, "Cutoff must be below the Nyquist frequency.");
        }

        // Blackman window needs roughly 5.5/normalised-transition taps to hit its stopband.
        var taps = (int)Math.Ceiling(5.5 / (transitionHz / sampleRate));
        if (taps % 2 == 0)
        {
            taps++;
        }

        // No upper cap: silently truncating the filter would widen its transition band and let
        // neighbouring signals alias in. Callers that need few taps decimate in stages instead
        // (see ChannelExtractor).
        taps = Math.Max(taps, 15);
        return LowPassWithTaps(sampleRate, cutoffHz, taps);
    }

    public static float[] LowPassWithTaps(double sampleRate, double cutoffHz, int taps)
    {
        if (taps < 3 || taps % 2 == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(taps), taps, "Tap count must be odd and at least 3.");
        }

        var coefficients = new float[taps];
        var middle = (taps - 1) / 2;
        var normalized = 2.0 * cutoffHz / sampleRate;
        var sum = 0.0;

        for (var i = 0; i < taps; i++)
        {
            var n = i - middle;
            var sinc = n == 0 ? normalized : Math.Sin(Math.PI * normalized * n) / (Math.PI * n);

            // Blackman window.
            var ratio = 2.0 * Math.PI * i / (taps - 1);
            var window = 0.42 - (0.5 * Math.Cos(ratio)) + (0.08 * Math.Cos(2 * ratio));

            var value = sinc * window;
            coefficients[i] = (float)value;
            sum += value;
        }

        // Normalise to unity DC gain so filtering does not change signal level.
        for (var i = 0; i < taps; i++)
        {
            coefficients[i] = (float)(coefficients[i] / sum);
        }

        return coefficients;
    }
}
