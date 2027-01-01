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
            SingleReader = false,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
    private int _activeStream;

    public ChannelReader<Utterance> Reader => _events.Reader;

    public bool Publish(Utterance utterance) => _events.Writer.TryWrite(utterance);

    public void Clear()
    {
        while (_events.Reader.TryRead(out _)) { }
    }

    public void Complete() => _events.Writer.TryComplete();

    public bool TryBeginStream() => Interlocked.CompareExchange(ref _activeStream, 1, 0) == 0;

    public void EndStream() => Volatile.Write(ref _activeStream, 0);
}

public sealed class EarEventApiService
{
    private static readonly TimeSpan Freshness = TimeSpan.FromSeconds(60);
    private const int MaximumChatCharacters = 4000;
    private static readonly HashSet<string> ImageFileNames =
    [
        "room.png", "karena.png",
        "face-happy.png", "face-blushing.png", "face-watery.png",
        "mouth-small.png", "mouth-open.png",
        "blink-normal.png", "blink-happy.png", "blink-blushing.png", "blink-watery.png"
    ];
    private readonly EarEventHub hub;
    private readonly string token;
    private readonly ChatConversationService? conversation;
    private readonly TimeProvider _clock;
    private readonly string _imageDirectory;

    public EarEventApiService(EarEventHub hub, string token, TimeProvider? clock = null,
        string? imageDirectory = null)
        : this(hub, token, null, clock, imageDirectory)
    {
    }

    public EarEventApiService(EarEventHub hub, string token, ChatConversationService? conversation,
        TimeProvider? clock, string? imageDirectory = null)
    {
        this.hub = hub;
        this.token = token;
        this.conversation = conversation;
        _clock = clock ?? TimeProvider.System;
        _imageDirectory = imageDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "karena-desktop", "images");
    }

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

    public async Task HandleChatAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!IsAuthorized(context, token))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (conversation is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        if (!context.Request.HasJsonContentType())
        {
            context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
            return;
        }

        ChatRequest? request;
        try
        {
            request = await context.Request.ReadFromJsonAsync<ChatRequest>(
                cancellationToken: context.RequestAborted);
        }
        catch (JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        if (request is null || string.IsNullOrWhiteSpace(request.Text) ||
            request.Text.Length > MaximumChatCharacters)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        try
        {
            await conversation.SubmitTextAsync(request.Text, context.RequestAborted);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (ArgumentOutOfRangeException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
        }
    }

    public async Task HandleStatusAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!IsAuthorized(context, token))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (conversation is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        try
        {
            await context.Response.WriteAsJsonAsync(
                await conversation.GetStatusAsync(context.RequestAborted), context.RequestAborted);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        }
    }

    public async Task HandleResetAsync(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!IsAuthorized(context, token))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (conversation is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        try
        {
            await conversation.ResetMemoryAsync(context.RequestAborted);
            hub.Clear();
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        }
    }

    public async Task HandleImageAsync(HttpContext context, string fileName)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!IsAuthorized(context, token))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (!ImageFileNames.Contains(fileName))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var imagePath = Path.Combine(_imageDirectory, fileName);
        if (!File.Exists(imagePath))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Response.ContentType = "image/png";
        await context.Response.SendFileAsync(imagePath, context.RequestAborted);
    }

    private static bool IsAuthorized(HttpContext context, string expectedToken)
    {
        var supplied = context.Request.Headers.Authorization.ToString();
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(supplied)),
            SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat("Bearer ", expectedToken))));
    }

    private sealed record ChatRequest(string Text);
}

public sealed class EarEventServer : IAsyncDisposable
{
    private readonly EarEventHub _hub = new();
    private readonly EarEventApiService _service;
    private WebApplication? _app;

    public EarEventServer(string token, IConversationStreamingResponseGenerator? generator = null,
        MouthClient? mouth = null, PersonalityMemory? memory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        if (generator is not null && (mouth is null || memory is null))
            throw new ArgumentException("Chat services require the mouth client and personality memory.");
        var conversation = generator is null ? null :
            new ChatConversationService(generator, mouth!, memory!, utterance => _hub.Publish(utterance));
        _service = conversation is null
            ? new EarEventApiService(_hub, token)
            : new EarEventApiService(_hub, token, conversation, null);
    }

    public bool Publish(Utterance utterance) => _hub.Publish(utterance);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_app is not null)
            throw new InvalidOperationException("The ear event server is already started.");

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 9879);
            options.Limits.MaxRequestBodySize = 16 * 1024;
            options.Limits.MaxConcurrentConnections = 8;
        });
        _app = builder.Build();
        _app.UseDefaultFiles();
        _app.UseStaticFiles();
        _app.MapGet("/events", (HttpContext context) => _service.HandleEventsAsync(context));
        _app.MapPost("/chat", (HttpContext context) => _service.HandleChatAsync(context));
        _app.MapPost("/memory/reset", (HttpContext context) => _service.HandleResetAsync(context));
        _app.MapGet("/status", (HttpContext context) => _service.HandleStatusAsync(context));
        _app.MapGet("/images/{fileName}", (HttpContext context, string fileName) =>
            _service.HandleImageAsync(context, fileName));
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
