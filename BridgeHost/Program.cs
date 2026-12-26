using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Bridge;

var utf8 = new UTF8Encoding(false, true);
Console.InputEncoding = utf8;
Console.OutputEncoding = utf8;
Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });

var hookPath = Environment.GetEnvironmentVariable("MUSE_BRIDGE_HOOK");
if (string.IsNullOrWhiteSpace(hookPath) || !Path.IsPathFullyQualified(hookPath) || !File.Exists(hookPath))
{
    Console.Error.WriteLine("MUSE_BRIDGE_HOOK must name an existing absolute executable path.");
    return 2;
}

var lockPath = Environment.GetEnvironmentVariable("BRIDGE_LOCK_PATH") ??
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "karena-desktop", "bridge.lock");
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(lockPath))!);

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    shutdown.Cancel();
};

using var transport = new Utf8LineTransport(Console.OpenStandardInput(), Console.OpenStandardOutput());
try
{
    using var session = new BridgeSession(lockPath, transport, incomingDirection: "ear");
    await BridgeEndpoint.RunAsync(session, async (request, cancellationToken) =>
    {
        using var hookTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        hookTimeout.CancelAfter(TimeSpan.FromMinutes(2));
        var hookCancellation = hookTimeout.Token;
        var startInfo = new ProcessStartInfo(hookPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
            CreateNoWindow = true
        };
        using var hook = new Process { StartInfo = startInfo };
        if (!hook.Start())
            throw new InvalidOperationException("Muse bridge hook could not be started.");

        var discardErrors = DiscardStandardErrorAsync(hook.StandardError.BaseStream, hookCancellation);
        try
        {
            await hook.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), hookCancellation);
            hook.StandardInput.Close();
            var output = await ReadHookOutputAsync(hook.StandardOutput, hookCancellation);
            await hook.WaitForExitAsync(hookCancellation);
            await discardErrors;
            if (hook.ExitCode != 0)
                throw new InvalidOperationException($"Muse bridge hook failed with exit code {hook.ExitCode}.");

            using var document = JsonDocument.Parse(output);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("text", out var text) ||
                text.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Muse bridge hook must return a JSON object with a text field.");
            return text.GetString() ?? "";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Muse bridge hook exceeded its two-minute timeout.");
        }
        finally
        {
            try
            {
                hook.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
            try
            {
                await hook.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (TimeoutException)
            {
            }
            catch (InvalidOperationException)
            {
            }
            hook.StandardOutput.Dispose();
            hook.StandardError.Dispose();
            try
            {
                await discardErrors.WaitAsync(TimeSpan.FromSeconds(1));
            }
            catch (TimeoutException)
            {
            }
            catch (OperationCanceledException)
            {
            }
        }
    }, shutdown.Token);
    return 0;
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
{
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"Bridge host stopped ({exception.GetType().Name}).");
    return 1;
}

static async Task<string> ReadHookOutputAsync(StreamReader reader, CancellationToken cancellationToken)
{
    const int maximumOutputCharacters = 16384;
    var result = new StringBuilder();
    var buffer = new char[1024];
    int count;
    while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) != 0)
    {
        if (result.Length + count > maximumOutputCharacters)
            throw new InvalidDataException("Muse bridge hook output exceeded the size limit.");
        result.Append(buffer, 0, count);
    }
    return result.ToString();
}

static async Task DiscardStandardErrorAsync(Stream standardError, CancellationToken cancellationToken)
{
    try
    {
        await standardError.CopyToAsync(Stream.Null, cancellationToken);
    }
    catch (IOException)
    {
    }
    catch (ObjectDisposedException)
    {
    }
}
