namespace StratoTrace.Sdr;

public sealed class SoapyException : Exception
{
    public SoapyException(string message)
        : base(message)
    {
    }

    public SoapyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
