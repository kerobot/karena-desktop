namespace MouthSpike;

public sealed record VoiceSettings(string? VoiceCaption = null, string? StyleCaption = null,
    ulong? Seed = null, bool RandomSeed = false)
{
    internal bool RandomVoice { get; init; }

    public const string DefaultVoiceCaption = "自然な声。";
    public const string DefaultStyleCaption = "自然に話す。";
    public const ulong DefaultSeed = 42;

    public bool IsValid() =>
        (VoiceCaption is null || (!string.IsNullOrWhiteSpace(VoiceCaption) && VoiceCaption.Length <= 4096)) &&
        (StyleCaption is null || (!string.IsNullOrWhiteSpace(StyleCaption) && StyleCaption.Length <= 4096)) &&
        !(RandomSeed && Seed.HasValue);

    public static ulong CreateRandomSeed()
    {
        var bytes = new byte[sizeof(ulong)];
        Random.Shared.NextBytes(bytes);
        return BitConverter.ToUInt64(bytes);
    }
}
