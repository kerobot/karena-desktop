using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bridge;

public sealed record Utterance
{
    [JsonPropertyName("id"), JsonRequired]
    public Guid Id { get; init; }

    [JsonPropertyName("timestamp"), JsonRequired]
    public DateTimeOffset Timestamp { get; init; }

    [JsonPropertyName("direction"), JsonRequired]
    public string Direction { get; init; } = "";

    [JsonPropertyName("text"), JsonRequired]
    public string Text { get; init; } = "";

    [JsonPropertyName("metadata"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Metadata { get; init; }
}
