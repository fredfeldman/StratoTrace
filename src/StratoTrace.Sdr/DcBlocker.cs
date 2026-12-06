using StratoTrace.Core;

namespace StratoTrace.Sdr;

/// <summary>
/// Removes the DC offset a radio adds at its centre frequency (local-oscillator leakage and ADC
/// offset), which shows as a carrier on the tuned frequency. Radios such as the HackRF have no
/// correction of their own; the SDRplay and RTL drivers do it in hardware or the driver.
/// </summary>
/// <remarks>
/// Subtracts a running mean with a <see cref="TimeConstantSeconds"/> time constant: a notch only
/// a few hertz wide at 0 Hz, so a signal even a few hundred hertz off centre is untouched, while
/// the offset is tracked again within tens of milliseconds after a retune.
/// </remarks>
public sealed class DcBlocker
{
    public const double TimeConstantSeconds = 0.02;

    private double _meanReal;
    private double _meanImaginary;
    private bool _primed;

    public void Process(Span<Complex32> samples, double sampleRate)
    {
        if (samples.IsEmpty || sampleRate <= 0)
        {
            return;
        }

        var alpha = Math.Min(1.0, 1.0 / (TimeConstantSeconds * sampleRate));

        // Start from the first block's mean so the spike does not take a time constant to fade.
        if (!_primed)
        {
            double real = 0, imaginary = 0;
            foreach (var sample in samples)
            {
                real += sample.Real;
                imaginary += sample.Imaginary;
            }

            _meanReal = real / samples.Length;
            _meanImaginary = imaginary / samples.Length;
            _primed = true;
        }

        for (var i = 0; i < samples.Length; i++)
        {
            var sample = samples[i];
            _meanReal += alpha * (sample.Real - _meanReal);
            _meanImaginary += alpha * (sample.Imaginary - _meanImaginary);
            samples[i] = new Complex32((float)(sample.Real - _meanReal), (float)(sample.Imaginary - _meanImaginary));
        }
    }

    /// <summary>Forget the tracked offset, e.g. when a new stream starts.</summary>
    public void Reset() => _primed = false;
}
