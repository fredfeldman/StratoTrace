using System.Globalization;
using System.Net.Sockets;
using System.Text;

namespace StratoTrace.Rotator;

/// <summary>rotctld answered a command with a non-zero <c>RPRT</c> code.</summary>
public sealed class HamlibRotatorException(int code, string command)
    : IOException($"rotctld rejected \"{command}\" with RPRT {code}.")
{
    /// <summary>Hamlib error code (negative), e.g. -1 invalid parameter, -9 rotator I/O error.</summary>
    public int Code { get; } = code;
}

/// <summary>
/// Drives a rotator through Hamlib's <c>rotctld</c> network daemon (default protocol, port 4533).
/// Every set command is answered with <c>RPRT n</c>; the reply is read back so the socket's
/// receive buffer never fills and rotctld errors surface as <see cref="HamlibRotatorException"/>.
/// </summary>
public sealed class HamlibRotatorClient : IAsyncDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly RotatorLimits _limits;
    private TimeSpan _responseTimeout;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private TcpClient? _client;
    private StreamWriter? _writer;
    private StreamReader? _reader;

    public HamlibRotatorClient(
        string host = "127.0.0.1",
        int port = 4533,
        RotatorLimits? limits = null,
        TimeSpan? responseTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(port);
        _host = host;
        _port = port;
        // Not `new RotatorLimits()`: for a struct that is default(T), all zeros.
        _limits = limits ?? RotatorLimits.FullRange;
        _responseTimeout = responseTimeout ?? TimeSpan.FromSeconds(5);
    }

    public RotatorLimits Limits => _limits;

    /// <summary>
    /// How long to wait for each reply. Settable for tests that need a short timeout for one
    /// command and a generous one for the next.
    /// </summary>
    internal TimeSpan ResponseTimeout
    {
        get => _responseTimeout;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero);
            _responseTimeout = value;
        }
    }

    public bool IsConnected => _client?.Connected == true;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsConnected)
            {
                return;
            }

            // A previous connection that dropped (or a failed connect) must be released first,
            // otherwise each reconnect leaks a socket.
            CloseConnection();

            var client = new TcpClient();
            try
            {
                await client.ConnectAsync(_host, _port, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                client.Dispose();
                throw;
            }

            var stream = client.GetStream();
            _client = client;
            _writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)
            {
                NewLine = "\n",
                AutoFlush = true,
            };
            _reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetPositionAsync(
        RotatorPosition position,
        CancellationToken cancellationToken = default)
    {
        // rotctld would happily drive a rotator to a negative elevation after a landing.
        var clamped = _limits.Clamp(position);
        await SendAsync(
            string.Create(
                CultureInfo.InvariantCulture,
                $"P {clamped.AzimuthDegrees:F2} {clamped.ElevationDegrees:F2}"),
            cancellationToken).ConfigureAwait(false);
    }

    public Task ParkAsync(CancellationToken cancellationToken = default) =>
        SetPositionAsync(new RotatorPosition(0, 0), cancellationToken);

    private async Task SendAsync(string command, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_writer is null || _reader is null)
            {
                throw new InvalidOperationException("Connect the rotator before sending commands.");
            }

            int code;
            try
            {
                await _writer.WriteLineAsync(command.AsMemory(), cancellationToken).ConfigureAwait(false);
                code = await ReadReplyAsync(_reader, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException
                                           or TimeoutException or OperationCanceledException)
            {
                // The reply stream is now out of step with our commands (or the link is gone),
                // so drop the connection; the caller reconnects with ConnectAsync.
                CloseConnection();
                throw;
            }

            if (code != 0)
            {
                throw new HamlibRotatorException(code, command);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<int> ReadReplyAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_responseTimeout);

        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"rotctld did not reply within {_responseTimeout.TotalSeconds:0.#} s.");
            }

            if (line is null)
            {
                throw new IOException("rotctld closed the connection.");
            }

            line = line.Trim();
            if (!line.StartsWith("RPRT", StringComparison.Ordinal))
            {
                // Not ours to interpret (e.g. stray output); keep reading until the status line.
                continue;
            }

            return int.TryParse(line.AsSpan(4).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)
                ? code
                : throw new IOException($"Unexpected rotctld reply \"{line}\".");
        }
    }

    private void CloseConnection()
    {
        try
        {
            _writer?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Flushing to a dead socket; nothing left to save.
        }

        _reader?.Dispose();
        _client?.Dispose();
        _writer = null;
        _reader = null;
        _client = null;
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            CloseConnection();
        }
        finally
        {
            _gate.Release();
        }
    }
}
