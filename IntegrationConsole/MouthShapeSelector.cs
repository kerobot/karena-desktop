namespace IntegrationConsole;

public static class MouthShapeSelector
{
    public const float SmallMouthThreshold = 0.08f;
    public const float OpenMouthThreshold = 0.35f;

    public static string Select(float playbackLevel)
    {
        if (!float.IsFinite(playbackLevel) || playbackLevel < SmallMouthThreshold)
            return "closed";
        return playbackLevel < OpenMouthThreshold ? "small" : "open";
    }
}
