namespace MouthSpike;

public sealed record VoiceSettings(string? VoiceCaption = null, string? StyleCaption = null,
    ulong? Seed = null, bool RandomSeed = false)
{
    public const string DefaultVoiceCaption = "女の子の声。元気で明るく、少し高めだが高すぎない。柔らかく澄んだ音色で、ほのかな色っぽさがある。";
    public const string DefaultStyleCaption = "明るく元気に、親しみを込めて話す。好きな人と話すときは少し甘く、照れたような柔らかさが混じる。";
    public const ulong DefaultSeed = 60;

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
