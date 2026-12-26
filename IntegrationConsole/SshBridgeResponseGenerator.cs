using System.Diagnostics;
using Bridge;

namespace IntegrationConsole;

public sealed class SshBridgeResponseGenerator : IResponseGenerator, IDisposable
{
    private readonly SshBridgeOptions _options;
    private readonly string _lockPath;
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly CancellationTokenSource _monitorShutdown = new();
    private readonly Task _connectionMonitor;
    private Process? _process;
    private Utf8LineTransport? _transport;
    private BridgeSession? _session;
    private bool _disposed;

    public SshBridgeResponseGenerator(SshBridgeOptions options, string lockPath)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        ArgumentException.ThrowIfNullOrWhiteSpace(lockPath);
        _lockPath = Path.GetFullPath(lockPath);
        Directory.CreateDirectory(Path.GetDirectoryName(_lockPath)!);
        try
        {
            EnsureConnected();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            ResetConnection();
        }
        _connectionMonitor = MaintainConnectionAsync(_monitorShutdown.Token);
    }

    public async Task<Utterance> GenerateAsync(Utterance incoming, CancellationToken cancellationToken)
    {
        await _operation.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                EnsureConnected();
                await _session!.SendAsync(incoming, cancellationToken);
                var response = await _session.ReceiveAsync(cancellationToken)
                    ?? throw new EndOfStreamException("The SSH bridge closed before returning a response.");
                if (response.Id != incoming.Id)
                    throw new InvalidDataException("The SSH bridge returned a mismatched utterance ID.");
                return response;
            }
            catch
            {
                ResetConnection();
                throw;
            }
        }
        finally
        {
            _operation.Release();
        }
    }

    public void Dispose()
    {
        _operation.Wait();
        try
        {
            if (_disposed)
                return;
            _disposed = true;
            _monitorShutdown.Cancel();
            ResetConnection();
        }
        finally
        {
            _operation.Release();
        }
        try
        {
            _connectionMonitor.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
        }
        _monitorShutdown.Dispose();
    }

    private void EnsureConnected()
    {
        if (_process is { HasExited: false })
            return;
        ResetConnection();

        var startInfo = new ProcessStartInfo("ssh")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in _options.CreateArguments())
            startInfo.ArgumentList.Add(argument);

        var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("The SSH bridge process could not be started.");
        }
        _process = process;
        _ = DiscardStandardErrorAsync(process.StandardError.BaseStream);
        _transport = new Utf8LineTransport(process.StandardOutput.BaseStream, process.StandardInput.BaseStream);
        try
        {
            _session = new BridgeSession(_lockPath, _transport, incomingDirection: "mouth");
        }
        catch
        {
            ResetConnection();
            throw;
        }
    }

    private async Task MaintainConnectionAsync(CancellationToken cancellationToken)
    {
        var reconnectDelay = TimeSpan.FromSeconds(3);
        while (!cancellationToken.IsCancellationRequested)
        {
            Process? process = null;
            await _operation.WaitAsync(cancellationToken);
            try
            {
                if (!_disposed)
                {
                    if (_process is null || _process.HasExited)
                        EnsureConnected();
                    process = _process;
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                ResetConnection();
            }
            finally
            {
                _operation.Release();
            }

            try
            {
                var startedAt = Stopwatch.GetTimestamp();
                if (process is not null)
                {
                    await process.WaitForExitAsync(cancellationToken);
                    if (Stopwatch.GetElapsedTime(startedAt) >= TimeSpan.FromSeconds(30))
                        reconnectDelay = TimeSpan.FromSeconds(3);
                }
                await Task.Delay(reconnectDelay, cancellationToken);
                reconnectDelay = TimeSpan.FromSeconds(Math.Min(60, reconnectDelay.TotalSeconds * 2));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    private void ResetConnection()
    {
        _session?.Dispose();
        _session = null;
        _transport?.Dispose();
        _transport = null;
        if (_process is not null)
        {
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
            _process.Dispose();
            _process = null;
        }
    }

    private static async Task DiscardStandardErrorAsync(Stream standardError)
    {
        try
        {
            await standardError.CopyToAsync(Stream.Null);
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
