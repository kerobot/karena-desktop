using System.Text;
using System.Text.Json;
using Bridge;
using IntegrationConsole;
using Microsoft.AspNetCore.Http;

namespace IntegrationConsole.Tests;

public sealed class IntegrationTests
{
    [Fact]
    public void StreamingSegmenter_ClosesAfterSilenceAndPreservesPadding()
    {
        var segmenter = new StreamingSpeechSegmenter(silenceFrames: 3, paddingFrames: 1);

        Assert.Null(segmenter.AddFrame([0], probability: 0));
        Assert.Null(segmenter.AddFrame([1], probability: 0.8f));
        Assert.Null(segmenter.AddFrame([2], probability: 0));
        Assert.Null(segmenter.AddFrame([3], probability: 0));

        var speech = segmenter.AddFrame([4], probability: 0);

        Assert.Equal(new float[] { 0, 1, 4 }, speech!);
        Assert.Equal("silence timeout", segmenter.LastEndReason);
    }

    [Fact]
    public void StreamingSegmenter_BoundsContinuousSpeech()
    {
        var segmenter = new StreamingSpeechSegmenter(silenceFrames: 10, paddingFrames: 0, maximumSpeechFrames: 2);

        Assert.Null(segmenter.AddFrame([1], probability: 0.8f));
        var speech = segmenter.AddFrame([2], probability: 0.9f);

        Assert.Equal(new float[] { 1, 2 }, speech!);
        Assert.Equal("maximum duration", segmenter.LastEndReason);
    }

    [Fact]
    public void StreamingSentenceBuffer_CombinesShortSentencesAndFlushesFinalRemainder()
    {
        var buffer = new StreamingSentenceBuffer();

        Assert.Empty(buffer.Append("短い。"));
        Assert.Equal(new[] { "短い。これは二十文字を十分に超えるので確定する。" },
            buffer.Append("これは二十文字を十分に超えるので確定する。"));
        Assert.Empty(buffer.Append("最後は区切りがなくても送る"));
        Assert.Equal("最後は区切りがなくても送る", buffer.Complete());
        Assert.Null(buffer.Complete());
    }

    [Fact]
    public void StreamingSentenceBuffer_DropsTagOnlyAndPunctuationOnlyFragments()
    {
        var buffer = new StreamingSentenceBuffer();
        Assert.Empty(buffer.Append("</whisper>"));
        Assert.Null(buffer.Complete());
        Assert.Empty(buffer.Append(new string('！', 20)));
        Assert.Equal(new[] { "これは二十文字を十分に超えるので通常の文章として確定する。" },
            buffer.Append("これは二十文字を十分に超えるので通常の文章として確定する。"));
        Assert.Null(buffer.Complete());
    }

    [Theory]
    [InlineData("カレナ、こんにちは", true)]
    [InlineData("かな、こんにちは", false)]
    [InlineData("カレンダー", false)]
    public void WakeWordDetector_RequiresTheWakeWord(string text, bool expected) =>
        Assert.Equal(expected, WakeWordDetector.ContainsWakeWord(text));

    [Fact]
    public void UtteranceDeduplicator_RejectsDuplicateAndStaleUtterances()
    {
        var deduplicator = new UtteranceDeduplicator();
        var utterance = NewUtterance(DateTimeOffset.UtcNow);

        Assert.True(deduplicator.TryAccept(utterance));
        Assert.False(deduplicator.TryAccept(utterance));
        Assert.False(deduplicator.TryAccept(NewUtterance(DateTimeOffset.UtcNow.AddMinutes(-2))));
    }

    [Fact]
    public async Task EchoResponseGenerator_PreservesCorrelationIdAndUsesMouthDirection()
    {
        var incoming = NewUtterance(DateTimeOffset.UtcNow);

        var response = await new EchoResponseGenerator().GenerateAsync(incoming, CancellationToken.None);

        Assert.Equal(incoming.Id, response.Id);
        Assert.Equal("mouth", response.Direction);
        Assert.Equal(incoming.Text, response.Text);
    }

    [Fact]
    public async Task EarEventApi_StreamsAuthenticatedBridgeCompatibleNdjson()
    {
        const string apiToken = "unit-test-token";
        var utterance = NewUtterance(DateTimeOffset.UtcNow);
        var hub = new EarEventHub();
        hub.Publish(utterance);
        hub.Complete();
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = string.Concat("Bearer ", apiToken);
        context.Response.Body = new MemoryStream();

        await new EarEventApiService(hub, apiToken).HandleEventsAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("application/x-ndjson; charset=utf-8", context.Response.ContentType);
        context.Response.Body.Position = 0;
        var line = await new StreamReader(context.Response.Body, Encoding.UTF8).ReadToEndAsync();
        var jsonLine = Assert.Single(line.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        using var document = JsonDocument.Parse(jsonLine);
        Assert.Equal(utterance.Id, document.RootElement.GetProperty("id").GetGuid());
        Assert.Equal("ear", document.RootElement.GetProperty("direction").GetString());
    }

    [Fact]
    public async Task EarEventApi_RejectsMissingToken()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        await new EarEventApiService(new EarEventHub(), "unit-test-token").HandleEventsAsync(context);

        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public async Task ChatApi_RequiresAuthorizationBeforeCheckingServiceAvailability()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""{"text":"hello"}"""));
        context.Response.Body = new MemoryStream();

        await new EarEventApiService(new EarEventHub(), "unit-test-token").HandleChatAsync(context);

        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public async Task ChatApi_RejectsTextWhenNoConversationServiceIsConfigured()
    {
        const string apiToken = "unit-test-token";
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.ContentType = "application/json";
        context.Request.Headers.Authorization = string.Concat("Bearer ", apiToken);
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""{"text":"hello"}"""));
        context.Response.Body = new MemoryStream();

        await new EarEventApiService(new EarEventHub(), apiToken).HandleChatAsync(context);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
    }

    [Fact]
    public async Task ImageApi_RequiresAuthorization()
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        await new EarEventApiService(new EarEventHub(), "unit-test-token")
            .HandleImageAsync(context, "face-happy.png");

        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public async Task ImageApi_ServesOnlyConfiguredImageFiles()
    {
        const string apiToken = "unit-test-token";
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var image = new byte[] { 1, 2, 3 };
            await File.WriteAllBytesAsync(Path.Combine(directory, "room.png"), image);
            var context = new DefaultHttpContext();
            context.Request.Headers.Authorization = string.Concat("Bearer ", apiToken);
            context.Response.Body = new MemoryStream();

            await new EarEventApiService(new EarEventHub(), apiToken, imageDirectory: directory)
                .HandleImageAsync(context, "room.png");

            Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
            Assert.Equal("image/png", context.Response.ContentType);
            Assert.Equal(image, ((MemoryStream)context.Response.Body).ToArray());

            var invalid = new DefaultHttpContext();
            invalid.Request.Headers.Authorization = string.Concat("Bearer ", apiToken);
            invalid.Response.Body = new MemoryStream();
            await new EarEventApiService(new EarEventHub(), apiToken, imageDirectory: directory)
                .HandleImageAsync(invalid, "../outside.png");
            Assert.Equal(StatusCodes.Status404NotFound, invalid.Response.StatusCode);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ImageApi_AllowsLayerAssetsAndRejectsLegacyWholeImageNames()
    {
        const string apiToken = "unit-test-token";
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var fileNames = new[]
            {
                "face-happy.png", "face-blushing.png", "face-watery.png",
                "mouth-small.png", "mouth-open.png",
                "blink-normal.png", "blink-happy.png", "blink-blushing.png", "blink-watery.png"
            };
            foreach (var fileName in fileNames)
                await File.WriteAllBytesAsync(Path.Combine(directory, fileName), [1, 2, 3]);

            var api = new EarEventApiService(new EarEventHub(), apiToken, imageDirectory: directory);
            foreach (var fileName in fileNames)
            {
                var context = new DefaultHttpContext();
                context.Request.Headers.Authorization = string.Concat("Bearer ", apiToken);
                context.Response.Body = new MemoryStream();

                await api.HandleImageAsync(context, fileName);

                Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
            }

            foreach (var fileName in new[] { "happy.png", "blushing.png", "wateryeyes.png", "blink.png" })
            {
                var context = new DefaultHttpContext();
                context.Request.Headers.Authorization = string.Concat("Bearer ", apiToken);
                context.Response.Body = new MemoryStream();

                await api.HandleImageAsync(context, fileName);

                Assert.Equal(StatusCodes.Status404NotFound, context.Response.StatusCode);
            }

            foreach (var fileName in new[] { "face-watery.png", "blink-watery.png" })
            {
                File.Delete(Path.Combine(directory, fileName));
                var missingOptionalAsset = new DefaultHttpContext();
                missingOptionalAsset.Request.Headers.Authorization = string.Concat("Bearer ", apiToken);
                missingOptionalAsset.Response.Body = new MemoryStream();
                await api.HandleImageAsync(missingOptionalAsset, fileName);
                Assert.Equal(StatusCodes.Status404NotFound, missingOptionalAsset.Response.StatusCode);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static Utterance NewUtterance(DateTimeOffset timestamp) => new()
    {
        Id = Guid.NewGuid(),
        Timestamp = timestamp,
        Direction = "ear",
        Text = "カレナ"
    };
}
