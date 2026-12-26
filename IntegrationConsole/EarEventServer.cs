using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Bridge;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace IntegrationConsole;

public sealed class EarEventHub
{
    private readonly Channel<Utterance> _events = Channel.CreateBounded<Utterance>(
        new BoundedChannelOptions(128)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest
        });
    private int _activeStream;

    public ChannelReader<Utterance> Reader => _events.Reader;

    public bool Publish(Utterance utterance) => _events.Writer.TryWrite(utterance);

    public void Complete() => _events.Writer.TryComplete();

    public bool TryBeginStream() => Interlocked.CompareExchange(ref _activeStream, 1, 0) == 0;

    public void EndStream() => Volatile.Write(ref _activeStream, 0);
}

public sealed class EarEventApiService(EarEventHub hub, string token, TimeProvider? clock = null)
{
    private static readonly TimeSpan Freshness = TimeSpan.FromSeconds(60);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task HandleEventsAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!IsAuthorized(context, token))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (!hub.TryBeginStream())
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }

        context.Response.ContentType = "application/x-ndjson; charset=utf-8";
        try
        {
            await foreach (var utterance in hub.Reader.ReadAllAsync(context.RequestAborted))
            {
                var now = _clock.GetUtcNow();
                if (now - utterance.Timestamp > Freshness || utterance.Timestamp - now > Freshness)
                    continue;
                await context.Response.WriteAsync(JsonSerializer.Serialize(utterance) + "\n",
                    context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        finally
        {
            hub.EndStream();
        }
    }

    private static bool IsAuthorized(HttpContext context, string expectedToken)
    {
        var supplied = context.Request.Headers.Authorization.ToString();
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(supplied)),
            SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat("Bearer ", expectedToken))));
    }
}

public sealed class EarEventServer : IAsyncDisposable
{
    private readonly EarEventHub _hub = new();
    private readonly EarEventApiService _service;
    private WebApplication? _app;

    public EarEventServer(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        _service = new EarEventApiService(_hub, token);
    }

    public bool Publish(Utterance utterance) => _hub.Publish(utterance);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_app is not null)
            throw new InvalidOperationException("The ear event server is already started.");

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 9879);
            options.Limits.MaxRequestBodySize = 0;
            options.Limits.MaxConcurrentConnections = 8;
        });
        _app = builder.Build();
        _app.MapGet("/events", (HttpContext context) => _service.HandleEventsAsync(context));
        try
        {
            await _app.StartAsync(cancellationToken);
        }
        catch
        {
            await _app.DisposeAsync();
            _app = null;
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is null)
            return;
        try
        {
            await _app.StopAsync();
        }
        finally
        {
            await _app.DisposeAsync();
            _app = null;
        }
    }
}
