using System.Globalization;
using MouthSpike;

namespace IntegrationConsole;

public sealed record SpeechFilterOptions(
    int MinimumSpeechMs,
    float NoSpeechThreshold,
    float VadThreshold = 0.65f,
    int MinimumWakeOnlySpeechMs = 900)
{
    public static SpeechFilterOptions FromEnvironment(Func<string, string?> get)
    {
        var minimum = get("EAR_MIN_SPEECH_MS");
        var threshold = get("EAR_NO_SPEECH_THRESHOLD");
        var vadThreshold = get("EAR_VAD_THRESHOLD");
        var wakeOnlyMinimum = get("EAR_MIN_WAKE_ONLY_SPEECH_MS");
        if (minimum is not null &&
            (!int.TryParse(minimum, NumberStyles.None, CultureInfo.InvariantCulture, out var ms) ||
             ms is < 0 or > 60000))
            throw new ArgumentException("EAR_MIN_SPEECH_MS must be an integer between 0 and 60000.");
        if (wakeOnlyMinimum is not null &&
            (!int.TryParse(wakeOnlyMinimum, NumberStyles.None, CultureInfo.InvariantCulture, out var wakeMs) ||
             wakeMs is < 0 or > 60000))
            throw new ArgumentException("EAR_MIN_WAKE_ONLY_SPEECH_MS must be an integer between 0 and 60000.");
        if (threshold is not null &&
            (!float.TryParse(threshold, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
             !float.IsFinite(value) || value is < 0 or > 1))
            throw new ArgumentException("EAR_NO_SPEECH_THRESHOLD must be a number between 0 and 1.");
        if (vadThreshold is not null &&
            (!float.TryParse(vadThreshold, NumberStyles.Float, CultureInfo.InvariantCulture, out var vadValue) ||
             !float.IsFinite(vadValue) || vadValue is < 0 or > 1))
            throw new ArgumentException("EAR_VAD_THRESHOLD must be a number between 0 and 1.");
        return new SpeechFilterOptions(
            minimum is null ? 450 : int.Parse(minimum, CultureInfo.InvariantCulture),
            threshold is null ? 0.35f : float.Parse(threshold, CultureInfo.InvariantCulture),
            vadThreshold is null ? 0.65f : float.Parse(vadThreshold, CultureInfo.InvariantCulture),
            wakeOnlyMinimum is null ? 900 : int.Parse(wakeOnlyMinimum, CultureInfo.InvariantCulture));
    }
}

public static class SpeechFilter
{
    public static bool IsTooShort(int speechSamples, int minimumMilliseconds) =>
        speechSamples < minimumMilliseconds * 16;

    public static bool IsNoSpeech(float probability, float threshold) =>
        !float.IsFinite(probability) || probability >= threshold;

    public static bool IsWakeWordOnly(string text)
    {
        var remaining = new string(text.Where(char.IsLetterOrDigit).ToArray());
        var hadWakeWord = remaining.Contains("カレナ", StringComparison.Ordinal) ||
            remaining.Contains("かれな", StringComparison.Ordinal);
        foreach (var wakeWord in new[] { "カレナちゃん", "カレナさん", "カレナ", "かれなちゃん", "かれなさん", "かれな" })
            remaining = remaining.Replace(wakeWord, "", StringComparison.Ordinal);
        return hadWakeWord && remaining.Length == 0;
    }

    public static bool IsShortWakeWordOnly(string text, int speechSamples, int minimumMilliseconds) =>
        IsWakeWordOnly(text) && IsTooShort(speechSamples, minimumMilliseconds);

    public static bool OverlapsGuard(DateTimeOffset start, DateTimeOffset end, GuardSnapshot snapshot) =>
        start < snapshot.HistorySince ||
        snapshot.Intervals.Any(interval => start <= interval.End && end >= interval.Start);

    public static bool CanContinueAfterDisconnect(DateTimeOffset segmentStart, DateTimeOffset detectedAt,
        DateTimeOffset lastExpiry) =>
        segmentStart > lastExpiry && segmentStart > detectedAt.AddSeconds(60);
}
