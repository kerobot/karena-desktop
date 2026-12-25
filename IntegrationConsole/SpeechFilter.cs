using System.Globalization;
using MouthSpike;

namespace IntegrationConsole;

public sealed record SpeechFilterOptions(int MinimumSpeechMs, float NoSpeechThreshold)
{
    public static SpeechFilterOptions FromEnvironment(Func<string, string?> get)
    {
        var minimum = get("EAR_MIN_SPEECH_MS");
        var threshold = get("EAR_NO_SPEECH_THRESHOLD");
        if (minimum is not null &&
            (!int.TryParse(minimum, NumberStyles.None, CultureInfo.InvariantCulture, out var ms) ||
             ms is < 0 or > 60000))
            throw new ArgumentException("EAR_MIN_SPEECH_MS must be an integer between 0 and 60000.");
        if (threshold is not null &&
            (!float.TryParse(threshold, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
             !float.IsFinite(value) || value is < 0 or > 1))
            throw new ArgumentException("EAR_NO_SPEECH_THRESHOLD must be a number between 0 and 1.");
        return new SpeechFilterOptions(
            minimum is null ? 500 : int.Parse(minimum, CultureInfo.InvariantCulture),
            threshold is null ? 0.6f : float.Parse(threshold, CultureInfo.InvariantCulture));
    }
}

public static class SpeechFilter
{
    public static bool IsTooShort(int speechSamples, int minimumMilliseconds) =>
        speechSamples < minimumMilliseconds * 16;

    public static bool IsNoSpeech(float probability, float threshold) =>
        !float.IsFinite(probability) || probability >= threshold;

    public static bool OverlapsGuard(DateTimeOffset start, DateTimeOffset end, GuardSnapshot snapshot) =>
        start < snapshot.HistorySince ||
        snapshot.Intervals.Any(interval => start <= interval.End && end >= interval.Start);

    public static bool CanContinueAfterDisconnect(DateTimeOffset segmentStart, DateTimeOffset detectedAt,
        DateTimeOffset lastExpiry) =>
        segmentStart > lastExpiry && segmentStart > detectedAt.AddSeconds(60);
}
