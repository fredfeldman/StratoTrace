using System.Globalization;
using System.IO.Ports;

namespace StratoTrace.Rotator;

public static class EasycommProtocol
{
    public static string BuildPositionCommand(RotatorPosition position, RotatorLimits limits) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"AZ{limits.Clamp(position).AzimuthDegrees:F1} EL{limits.Clamp(position).ElevationDegrees:F1}\r\n");
}

public sealed class EasycommRotatorClient : IAsyncDisposable
{
    private readonly SerialPort _port;
    private readonly RotatorLimits _limits;

    public EasycommRotatorClient(
        string portName,
        int baudRate = 9_600,
        RotatorLimits? limits = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        _port = new SerialPort(portName, baudRate)
        {
            NewLine = "\r\n",
            ReadTimeout = 1_000,
            WriteTimeout = 1_000,
        };
        // Not `new RotatorLimits()`: for a struct that is default(T), all zeros, which would
        // clamp every command to AZ0 EL0.
        _limits = limits ?? RotatorLimits.FullRange;
    }

    public RotatorLimits Limits => _limits;

    public bool IsOpen => _port.IsOpen;

    public Task OpenAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _port.Open();
        return Task.CompletedTask;
    }

    public Task SetPositionAsync(
        RotatorPosition position,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_port.IsOpen)
        {
            throw new InvalidOperationException("Open the rotator before sending commands.");
        }

        _port.Write(EasycommProtocol.BuildPositionCommand(position, _limits));
        return Task.CompletedTask;
    }

    public Task ParkAsync(CancellationToken cancellationToken = default) =>
        SetPositionAsync(new RotatorPosition(0, 0), cancellationToken);

    public ValueTask DisposeAsync()
    {
        _port.Dispose();
        return ValueTask.CompletedTask;
    }
}