using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using MouthSpike;
using Xunit;

namespace MouthSpike.Tests;

public sealed class MouthApiTests
{
    private const string Token = "test-only-api-token";

    [Fact]
    public async Task Speak_RequiresBearerToken()
    {
        using var guard = new SpeechActivityGuard(_ => { });
        await using var queue = CreateQueue(guard);
        var service = new MouthApiService(queue, guard, Token);
        var context = NewContext(withToken: false);

        await service.HandleSpeakAsync(context);

        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public async Task Speak_QueuesFreshUtteranceAndRejectsDuplicateId()
    {
        using var guard = new SpeechActivityGuard(_ => { });
        await using var queue = CreateQueue(guard);
        var service = new MouthApiService(queue, guard, Token);
        var request = new SpeakRequest(Guid.NewGuid(), DateTimeOffset.UtcNow, "こんにちは");
        var first = NewContext(request);

        await service.HandleSpeakAsync(first);

        Assert.Equal(StatusCodes.Status200OK, first.Response.StatusCode);
        first.Response.Body.Position = 0;
        var result = await JsonSerializer.DeserializeAsync<SpeakResponse>(
            first.Response.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(request.Id, result!.Id);
        Assert.True(guard.IsSpeaking);

        var duplicate = NewContext(request);
        await service.HandleSpeakAsync(duplicate);

        Assert.Equal(StatusCodes.Status409Conflict, duplicate.Response.StatusCode);
    }

    [Fact]
    public async Task Speak_RejectsUtteranceOutsideFreshnessWindow()
    {
        var now = DateTimeOffset.UtcNow;
        using var guard = new SpeechActivityGuard(_ => { });
        await using var queue = CreateQueue(guard);
        var service = new MouthApiService(queue, guard, Token, new FixedTimeProvider(now));
        var stale = NewContext(new SpeakRequest(Guid.NewGuid(), now.AddSeconds(-61), "こんにちは"));

        await service.HandleSpeakAsync(stale);

        Assert.Equal(StatusCodes.Status400BadRequest, stale.Response.StatusCode);
    }

    [Fact]
    public async Task Speak_PreservesPayloadTooLargeStatus()
    {
        using var guard = new SpeechActivityGuard(_ => { });
        await using var queue = CreateQueue(guard);
        var service = new MouthApiService(queue, guard, Token);
        var oversized = NewContext();
        oversized.Request.ContentType = "application/json";
        oversized.Request.Body = new OversizedRequestBody();

        await service.HandleSpeakAsync(oversized);

        Assert.Equal(StatusCodes.Status413PayloadTooLarge, oversized.Response.StatusCode);
    }

    private static SpeechPlaybackQueue CreateQueue(SpeechActivityGuard guard) =>
        new(new FakeTtsClient(), new FakeAudioPlayer(), guard);

    private static DefaultHttpContext NewContext(SpeakRequest? request = null, bool withToken = true)
    {
        var context = new DefaultHttpContext();
        if (withToken)
            context.Request.Headers.Authorization = string.Concat("Bearer ", Token);
        if (request is not null)
        {
            context.Request.ContentType = "application/json";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request)));
        }
        context.Response.Body = new MemoryStream();
        return context;
    }

    private sealed class FakeTtsClient : ITextToSpeechClient
    {
        public Task<byte[]> SynthesizeAsync(string text, CancellationToken cancellationToken = default) =>
            Task.FromResult(new byte[] { 1, 2, 3 });
    }

    private sealed class FakeAudioPlayer : IAudioPlayer
    {
        public TimeSpan GetDuration(ReadOnlyMemory<byte> wavAudio) => TimeSpan.FromMilliseconds(100);
        public Task PlayAsync(ReadOnlyMemory<byte> wavAudio, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class OversizedRequestBody : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) =>
            throw new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(
                new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromException<int>(
                new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
