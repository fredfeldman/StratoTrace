using Microsoft.Extensions.Logging;

namespace StratoTrace.Sdr;

/// <summary>
/// Enforces that only one <see cref="IRadioDevice"/> owns a given piece of hardware at a time.
/// SDR backends fail in confusing ways when a device is opened twice, so the guard is explicit.
/// </summary>
public sealed class RadioDeviceRegistry
{
    private readonly IReadOnlyList<IRadioDeviceFactory> _factories;
    private readonly ILogger<RadioDeviceRegistry> _logger;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _openGate = new(1, 1);

    private IRadioDevice? _open;

    public RadioDeviceRegistry(IEnumerable<IRadioDeviceFactory> factories, ILogger<RadioDeviceRegistry> logger)
    {
        _factories = [.. factories];
        _logger = logger;
    }

    public IRadioDevice? Current
    {
        get
        {
            lock (_gate)
            {
                return _open;
            }
        }
    }

    /// <summary>
    /// Null when at least one backend can look for radios; otherwise why none can, such as
    /// SoapySDR not being installed. "No radio found" would then send the user to the wrong fix.
    /// </summary>
    public string? UnavailableReason
    {
        get
        {
            if (_factories.Any(factory => factory.IsAvailable))
            {
                return null;
            }

            var reasons = string.Join(" ", _factories.Select(factory => factory.UnavailableReason).OfType<string>());
            return reasons.Length > 0 ? reasons : "No radio backend is installed.";
        }
    }

    public IReadOnlyList<RadioDeviceInfo> Enumerate()
    {
        var devices = new List<RadioDeviceInfo>();

        foreach (var factory in _factories)
        {
            if (!factory.IsAvailable)
            {
                _logger.LogDebug("Backend {Backend} unavailable, skipping", factory.Name);
                continue;
            }

            try
            {
                devices.AddRange(factory.Enumerate());
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Backend {Backend} failed to enumerate", factory.Name);
            }
        }

        return devices;
    }

    /// <summary>
    /// Closes the current device (if any) and opens <paramref name="info"/> on the backend that
    /// enumerates it. Opens and closes are serialized, so two concurrent calls can never both own
    /// hardware. Throws <see cref="SoapyException"/> when no backend offers the requested device,
    /// rather than silently opening a different one.
    /// </summary>
    public async Task<IRadioDevice> OpenAsync(RadioDeviceInfo info, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(info);

        await _openGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await CloseCoreAsync().ConfigureAwait(false);

            var available = _factories.Where(f => f.IsAvailable).ToArray();
            if (available.Length == 0)
            {
                throw new SoapyException("No SDR backend is available.");
            }

            var factory = available.FirstOrDefault(f => Offers(f, info))
                ?? throw new SoapyException(
                    $"Device '{info.Label}' ({info.DeviceString}) was not found by any SDR backend " +
                    $"({string.Join(", ", available.Select(f => f.Name))}). Is it unplugged or in use?");

            var device = factory.Open(info);

            lock (_gate)
            {
                _open = device;
            }

            _logger.LogInformation("Opened {Device} via {Backend}", info.Label, factory.Name);
            return device;
        }
        finally
        {
            _openGate.Release();
        }
    }

    public async Task CloseAsync()
    {
        await _openGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _openGate.Release();
        }
    }

    private bool Offers(IRadioDeviceFactory factory, RadioDeviceInfo info)
    {
        try
        {
            return factory.Enumerate().Any(d => d.DeviceString == info.DeviceString);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Backend {Backend} failed to enumerate", factory.Name);
            return false;
        }
    }

    private async Task CloseCoreAsync()
    {
        IRadioDevice? device;
        lock (_gate)
        {
            device = _open;
            _open = null;
        }

        if (device is not null)
        {
            _logger.LogInformation("Closing {Device}", device.Info.Label);
            await device.DisposeAsync().ConfigureAwait(false);
        }
    }
}
