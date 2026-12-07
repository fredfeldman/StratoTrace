using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StratoTrace.Core;

namespace StratoTrace.Decoders;

/// <summary>
/// Runs one rs1729 decoder as a child process: IQ in on stdin, JSON telemetry out on stdout.
/// The process is isolated so a decoder crash cannot take down the UI, and is restarted
/// automatically without losing the stream.
/// </summary>
/// <remarks>
/// LICENSING BOUNDARY. The rs1729 decoders are GPL-3.0. This type is the only seam between
/// StratoTrace and them, and it must stay arm's-length: separate process, data-only exchange over
/// stdio. Never link, DllImport or otherwise call decoder code in-process - doing so would make
/// the whole application a derivative work. See THIRD-PARTY-NOTICES.txt.
/// </remarks>
public sealed class DecoderProcessHost : IAsyncDisposable
{
    private readonly DecoderProcessOptions _options;
    private readonly ILogger _logger;
    private readonly Channel<SondeTelemetry> _telemetry;
    private readonly Lock _gate = new();
    private readonly RestartBudget _restartBudget;

    private DecoderRun? _run;
    private long _launchTimestamp;
    private Task _restartTask = Task.CompletedTask;
    private CancellationTokenSource? _cts;
    private int _disposed;

    public DecoderProcessHost(DecoderProcessOptions options, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;
        _logger = logger ?? NullLogger.Instance;
        _restartBudget = new RestartBudget(options.MaxRestarts, options.StableRunTime);

        _telemetry = Channel.CreateBounded<SondeTelemetry>(
            new BoundedChannelOptions(256)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = false,
                SingleWriter = true,
            });
    }

    public ChannelReader<SondeTelemetry> Telemetry => _telemetry.Reader;

    /// <summary>Total restarts over the host's lifetime, for diagnostics.</summary>
    public int RestartCount { get; private set; }

    public int FramesDecoded { get; private set; }

    private int _gaveUp;

    /// <summary>True once the decoder crashed too often in a row and is no longer restarted.</summary>
    public bool HasGivenUp => Volatile.Read(ref _gaveUp) != 0;

    /// <summary>Lines the decoder wrote to stderr that could not be parsed, for diagnostics.</summary>
    public event EventHandler<string>? DiagnosticReceived;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _run?.Process is { HasExited: false };
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        if (!File.Exists(_options.ExecutablePath))
        {
            throw new FileNotFoundException(
                $"Decoder for {_options.SondeType} not found. Build the rs1729 decoders into native/bin.",
                _options.ExecutablePath);
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Launch(_cts.Token);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Feeds IQ to the decoder. Samples are written as interleaved float32, matching the
    /// <c>- &lt;rate&gt; 32</c> arguments the process was started with.
    /// </summary>
    public async ValueTask WriteAsync(ReadOnlyMemory<Complex32> samples, CancellationToken cancellationToken = default)
    {
        var process = GetLiveProcess();
        if (process is null)
        {
            return;
        }

        var bytes = MemoryMarshal.AsBytes(samples.Span).ToArray();

        try
        {
            await process.StandardInput.BaseStream
                .WriteAsync(bytes, cancellationToken)
                .ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The decoder died mid-write; the exit handler restarts it.
            _logger.LogWarning("Lost stdin to {Type} decoder: {Message}", _options.SondeType, ex.Message);
        }
    }

    public async Task StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
            cts.Dispose();
        }

        // A pending restart (or the retirement of a crashed run) must finish before we look at
        // _run: it is cancelled above, so this is quick, and afterwards nothing launches again.
        await WaitBounded(_restartTask).ConfigureAwait(false);

        DecoderRun? run;
        lock (_gate)
        {
            run = _run;
            _run = null;
        }

        if (run is null)
        {
            // An exit handler that raced the cancellation may have queued one last retirement.
            await WaitBounded(_restartTask).ConfigureAwait(false);
            return;
        }

        var process = run.Process;
        try
        {
            if (!process.HasExited)
            {
                // Closing stdin lets the decoder flush and exit cleanly.
                process.StandardInput.Close();
                if (!process.WaitForExit(2000))
                {
                    process.Kill(entireProcessTree: true);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
        }

        await RetireAsync(run).ConfigureAwait(false);
        await WaitBounded(_restartTask).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        _telemetry.Writer.TryComplete();
    }

    private Process? GetLiveProcess()
    {
        lock (_gate)
        {
            return _run?.Process is { HasExited: false } process ? process : null;
        }
    }

    private void Launch(CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            return;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = _options.ExecutablePath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(_options.ExecutablePath) ?? Environment.CurrentDirectory,
        };

        foreach (var argument in _options.BuildArguments())
        {
            startInfo.ArgumentList.Add(argument);
        }

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.Exited += OnProcessExited;

        // Stamp before Start: a decoder that dies instantly can raise Exited before Start returns.
        Interlocked.Exchange(ref _launchTimestamp, Stopwatch.GetTimestamp());
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start {_options.ExecutablePath}.");
        }

        // Tie the decoder's lifetime to ours, so a crash or hard kill of the app cannot orphan it.
        ChildProcessJob.TryAssign(process);

        DecoderRun? previous;
        lock (_gate)
        {
            // StopAsync may have run while the process was starting; it would never see this one.
            if (token.IsCancellationRequested)
            {
                process.Exited -= OnProcessExited;
                KillQuietly(process);
                process.Dispose();
                return;
            }

            // Normally the restart path has already retired the dead run. A decoder that died
            // before its own Launch reached this lock is still here, though; retire it now.
            previous = _run;
            _run = new DecoderRun(
                process,
                Task.Run(() => PumpStandardOutputAsync(process, token), CancellationToken.None),
                Task.Run(() => PumpStandardErrorAsync(process, token), CancellationToken.None));
        }

        if (previous is not null)
        {
            _ = RetireAsync(previous);
        }

        _logger.LogInformation(
            "Started {Type} decoder: {Executable} {Arguments}",
            _options.SondeType,
            Path.GetFileName(_options.ExecutablePath),
            string.Join(' ', _options.BuildArguments()));
    }

    private async Task PumpStandardOutputAsync(Process process, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await process.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (!SondeJsonParser.TryParse(line, out var telemetry) || telemetry is null)
                {
                    continue;
                }

                FramesDecoded++;
                _telemetry.Writer.TryWrite(telemetry);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Decoder stdout pump failed for {Type}", _options.SondeType);
        }
    }

    private async Task PumpStandardErrorAsync(Process process, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var line = await process.StandardError.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(line))
                {
                    DiagnosticReceived?.Invoke(this, line);
                    _logger.LogDebug("{Type} decoder: {Line}", _options.SondeType, line);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The pipe went away under us (process retired after the drain timeout).
        }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        // Read once: StopAsync nulls and disposes _cts concurrently.
        var cts = _cts;
        CancellationToken token;
        try
        {
            if (_disposed != 0 || cts is null || cts.IsCancellationRequested)
            {
                return;
            }

            token = cts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        var exited = sender as Process;
        var exitCode = exited?.ExitCode ?? -1;
        _logger.LogWarning("{Type} decoder exited with code {ExitCode}", _options.SondeType, exitCode);
        DiagnosticReceived?.Invoke(this, $"process exited with code {exitCode}");

        // Only a crash loop should exhaust the budget: a run that stayed up resets it.
        var uptime = Stopwatch.GetElapsedTime(Interlocked.Read(ref _launchTimestamp));
        if (!_restartBudget.TryConsume(uptime))
        {
            _logger.LogError(
                "{Type} decoder failed {Max} times in a row; giving up", _options.SondeType, _options.MaxRestarts);
            Volatile.Write(ref _gaveUp, 1);

            // Let the readers drain what the decoder wrote before it died, then complete.
            _restartTask = Task.Run(async () =>
            {
                await RetireExitedRunAsync(exited).ConfigureAwait(false);
                _telemetry.Writer.TryComplete();
            });
            return;
        }

        RestartCount++;
        _restartTask = Task.Run(async () =>
        {
            try
            {
                // Retire the dead run before launching its replacement, so Process objects and
                // reader tasks do not pile up across restarts.
                await RetireExitedRunAsync(exited).ConfigureAwait(false);
                await Task.Delay(_options.RestartDelay, token).ConfigureAwait(false);
                Launch(token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to restart {Type} decoder", _options.SondeType);
            }
        });
    }

    /// <summary>Detaches and retires the current run if it belongs to the exited process.</summary>
    private Task RetireExitedRunAsync(Process? exited)
    {
        DecoderRun? run;
        lock (_gate)
        {
            run = _run;
            if (run is null || exited is null || !ReferenceEquals(run.Process, exited))
            {
                // Not stored yet (it died before Launch reached its lock); Launch retires it.
                return Task.CompletedTask;
            }

            _run = null;
        }

        return RetireAsync(run);
    }

    /// <summary>
    /// Waits (bounded) for a run's readers to drain, then disposes its process. The process must
    /// already have exited or been killed.
    /// </summary>
    private async Task RetireAsync(DecoderRun run)
    {
        await WaitBounded(Task.WhenAll(run.StandardOutput, run.StandardError)).ConfigureAwait(false);
        run.Process.Exited -= OnProcessExited;
        run.Process.Dispose();
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static async Task WaitBounded(Task task)
    {
        // The pumps and the restart task swallow their own exceptions; WhenAny never throws.
        await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
    }

    /// <summary>One launched decoder process and the tasks pumping its stdout and stderr.</summary>
    private sealed record DecoderRun(Process Process, Task StandardOutput, Task StandardError);
}
