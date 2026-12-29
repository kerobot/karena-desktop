namespace MouthSpike;

public sealed record VoiceSettings(string? VoiceCaption = null, string? StyleCaption = null,
    ulong? Seed = null, bool RandomSeed = false)
{
    internal bool RandomVoice { get; init; }

    public const string DefaultVoiceCaption = "アニメっぽい元気で明るい女の子の声。少し高めだが高すぎない。";
    public const string DefaultStyleCaption = "明るく元気に、親しみを込めて話す。好きな人と話すときは少し甘く、照れたような柔らかさが混じる。";
    public const ulong DefaultSeed = 371262051296519782;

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
