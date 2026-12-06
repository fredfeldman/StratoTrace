using System.Runtime.InteropServices;

namespace StratoTrace.Core;

/// <summary>
/// Single-precision complex sample. Layout is binary-compatible with SoapySDR's <c>CF32</c>
/// and with interleaved I/Q float pairs, so buffers can be cast rather than converted.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct Complex32(float Real, float Imaginary)
{
    public float MagnitudeSquared => (Real * Real) + (Imaginary * Imaginary);

    public float Magnitude => MathF.Sqrt(MagnitudeSquared);

    public float Phase => MathF.Atan2(Imaginary, Real);

    public static Complex32 operator +(Complex32 a, Complex32 b) =>
        new(a.Real + b.Real, a.Imaginary + b.Imaginary);

    public static Complex32 operator *(Complex32 a, Complex32 b) =>
        new((a.Real * b.Real) - (a.Imaginary * b.Imaginary), (a.Real * b.Imaginary) + (a.Imaginary * b.Real));

    public static Complex32 operator *(Complex32 a, float scale) =>
        new(a.Real * scale, a.Imaginary * scale);

    public Complex32 Conjugate() => new(Real, -Imaginary);

    public static Complex32 FromPolar(float magnitude, float phase) =>
        new(magnitude * MathF.Cos(phase), magnitude * MathF.Sin(phase));
}
