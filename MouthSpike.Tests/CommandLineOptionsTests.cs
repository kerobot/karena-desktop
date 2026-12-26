using MouthSpike;
using Xunit;

namespace MouthSpike.Tests;

public sealed class CommandLineOptionsTests
{
    [Fact]
    public void TryParse_CliOverridesEnvironmentAndKeepsTextsInOrder()
    {
        var environment = new Dictionary<string, string>
        {
            ["IRODORI_TTS_VOICE_CAPTION"] = "environment voice",
            ["IRODORI_TTS_STYLE_CAPTION"] = "environment style",
            ["IRODORI_TTS_SEED"] = "7"
        };
        string? GetEnvironment(string name) => environment.GetValueOrDefault(name);

        var success = CommandLineOptions.TryParse(
            ["first", "--voice-caption", "cli voice", "--seed", "42",
             "--style-caption", "cli style", "second"],
            GetEnvironment, out var options, out _);

        Assert.True(success);
        Assert.Equal(["first", "second"], options!.Texts);
        Assert.Equal("cli voice", options.VoiceCaption);
        Assert.Equal("cli style", options.StyleCaption);
        Assert.Equal(42UL, options.Seed);
    }

    [Fact]
    public void TryParse_UsesEnvironmentWhenOptionsAreAbsent()
    {
        var environment = new Dictionary<string, string>
        {
            ["IRODORI_TTS_VOICE_CAPTION"] = "environment voice",
            ["IRODORI_TTS_STYLE_CAPTION"] = "environment style",
            ["IRODORI_TTS_SEED"] = "0"
        };

        var success = CommandLineOptions.TryParse(
            ["hello"], environment.GetValueOrDefault, out var options, out _);

        Assert.True(success);
        Assert.Equal("environment voice", options!.VoiceCaption);
        Assert.Equal("environment style", options.StyleCaption);
        Assert.Equal(0UL, options.Seed);
    }

    [Theory]
    [InlineData("--seed", "-1")]
    [InlineData("--seed", "not-a-number")]
    [InlineData("--seed", "18446744073709551616")]
    [InlineData("--voice-caption", "")]
    [InlineData("--style-caption", "--seed")]
    public void TryParse_RejectsInvalidOptions(string option, string value)
    {
        var success = CommandLineOptions.TryParse(
            ["hello", option, value], _ => null, out _, out var error);

        Assert.False(success);
        Assert.NotNull(error);
    }

    [Fact]
    public void TryParse_RejectsInvalidEnvironmentSeed()
    {
        Assert.False(CommandLineOptions.TryParse(
            ["hello"], name => name == "IRODORI_TTS_SEED" ? "-1" : null, out _, out _));
    }

    [Fact]
    public void TryParse_DefaultsToFixedSeedAndSupportsRandomDiscovery()
    {
        Assert.True(CommandLineOptions.TryParse(["hello"], _ => null, out var defaults, out _));
        Assert.Equal(VoiceSettings.DefaultSeed, defaults!.Seed);
        Assert.True(CommandLineOptions.TryParse(["--seed", "random", "hello"], _ => null, out var random, out _));
        Assert.Null(random!.Seed);
        Assert.True(CommandLineOptions.TryParse(["hello"], name =>
            name == "IRODORI_TTS_SEED" ? "random" : null, out var environment, out _));
        Assert.Null(environment!.Seed);
    }
}
