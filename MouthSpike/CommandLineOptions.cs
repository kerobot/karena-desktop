using System.Globalization;

namespace MouthSpike;

public sealed record CommandLineOptions(
    IReadOnlyList<string> Texts, string? VoiceCaption, string? StyleCaption, ulong? Seed)
{
    public static bool TryParse(
        string[] args, Func<string, string?> getEnvironmentVariable,
        out CommandLineOptions? options, out string? error)
    {
        var texts = new List<string>();
        string? voiceCaption = null;
        string? styleCaption = null;
        string? seedText = null;
        var endOfOptions = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!endOfOptions && arg == "--")
            {
                endOfOptions = true;
                continue;
            }

            if (!endOfOptions && arg.StartsWith("--", StringComparison.Ordinal))
            {
                if (arg is not ("--voice-caption" or "--style-caption" or "--seed"))
                {
                    options = null;
                    error = $"Unknown option: {arg}";
                    return false;
                }

                if (++i == args.Length || string.IsNullOrWhiteSpace(args[i]) ||
                    args[i].StartsWith("--", StringComparison.Ordinal))
                {
                    options = null;
                    error = $"Option {arg} requires a value.";
                    return false;
                }

                switch (arg)
                {
                    case "--voice-caption": voiceCaption = args[i]; break;
                    case "--style-caption": styleCaption = args[i]; break;
                    case "--seed": seedText = args[i]; break;
                }
            }
            else if (string.IsNullOrWhiteSpace(arg))
            {
                options = null;
                error = "Speech text must not be empty.";
                return false;
            }
            else
            {
                texts.Add(arg);
            }
        }

        voiceCaption ??= NonEmpty(getEnvironmentVariable("IRODORI_TTS_VOICE_CAPTION"));
        styleCaption ??= NonEmpty(getEnvironmentVariable("IRODORI_TTS_STYLE_CAPTION"));
        seedText ??= NonEmpty(getEnvironmentVariable("IRODORI_TTS_SEED"));
        ulong? seed = VoiceSettings.DefaultSeed;
        if (string.Equals(seedText, "random", StringComparison.OrdinalIgnoreCase))
        {
            seed = null;
        }
        else if (seedText is not null)
        {
            if (!ulong.TryParse(seedText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                options = null;
                error = "Seed must be an unsigned 64-bit integer or 'random'.";
                return false;
            }

            seed = parsed;
        }

        if (texts.Count == 0)
        {
            options = null;
            error = "Provide at least one text to speak.";
            return false;
        }

        options = new CommandLineOptions(texts, voiceCaption, styleCaption, seed);
        error = null;
        return true;
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
