using System.Threading.Channels;
using Bridge;
using MouthSpike;

namespace IntegrationConsole;

public sealed record ChatStatus(int Intimacy, string HumidityLevel, int SceneStrength,
    string Expression, bool IsSpeaking, int HumidityIndex, float PlaybackLevel, string MouthShape);

public sealed class ChatConversationService(
    IConversationStreamingResponseGenerator generator,
    MouthClient mouth,
    PersonalityMemory memory,
    Action<Utterance> publish)
{
    private readonly SemaphoreSlim _turn = new(1, 1);

    public async Task ResetMemoryAsync(CancellationToken cancellationToken)
    {
        if (generator is not IMemoryResettable resettable)
            throw new InvalidOperationException("Memory reset is unavailable.");
        await _turn.WaitAsync(cancellationToken);
        try
        {
            await resettable.ResetMemoryAsync(cancellationToken);
        }
        finally
        {
            _turn.Release();
        }
    }

    public async Task SubmitTextAsync(string text, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (text.Length > 4000)
            throw new ArgumentOutOfRangeException(nameof(text), "Text must be 4000 characters or fewer.");

        await _turn.WaitAsync(cancellationToken);
        try
        {
            var incoming = new Utterance
            {
                Id = Guid.NewGuid(),
                Timestamp = DateTimeOffset.UtcNow,
                Direction = "ear",
                Text = text.Trim()
            };
            publish(incoming);

            var sentences = Channel.CreateUnbounded<string>();
            var playback = mouth.SpeakStreamingAsync(incoming.Id,
                sentences.Reader.ReadAllAsync(cancellationToken), cancellationToken);
            try
            {
                await generator.GenerateConversationStreamingAsync(incoming,
                    (narration, _) =>
                    {
                        Publish(incoming, "narration", narration);
                        return Task.CompletedTask;
                    },
                    (sentence, token) =>
                    {
                        Publish(incoming, "mouth", sentence);
                        return sentences.Writer.WriteAsync(sentence, token).AsTask();
                    }, cancellationToken);
                sentences.Writer.TryComplete();
                await playback;
            }
            catch
            {
                sentences.Writer.TryComplete();
                try { await playback; }
                catch { }
                throw;
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    public async Task<ChatStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var guard = await mouth.GetStatusAsync(cancellationToken);
        var humidity = memory.CurrentHumidityLevel;
        var expression = KarenaExpressionClassifier.Classify(memory.CurrentHumidityIndex,
                memory.CurrentSceneStrength, memory.CurrentResponseTags)
            .ToString().ToLowerInvariant();
        return new ChatStatus(memory.State.Intimacy, humidity, memory.CurrentSceneStrength,
            expression, guard.IsPlaybackActive, memory.CurrentHumidityIndex, guard.PlaybackLevel,
            MouthShapeSelector.Select(guard.PlaybackLevel));
    }

    private void Publish(Utterance incoming, string direction, string text) =>
        publish(new Utterance
        {
            Id = incoming.Id,
            Timestamp = DateTimeOffset.UtcNow,
            Direction = direction,
            Text = text
        });
}
