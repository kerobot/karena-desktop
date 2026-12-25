using MouthSpike;
using Xunit;

namespace MouthSpike.Tests;

public sealed class SpeechActivityGuardTests
{
    [Fact]
    public async Task Extend_AddsToExistingExpiry_AndLogsEntryAndExit()
    {
        var logs = new List<string>();
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var guard = new SpeechActivityGuard(message =>
        {
            lock (logs)
            {
                logs.Add(message);
            }

            if (message == "speech guard exited")
            {
                exited.TrySetResult();
            }
        });

        guard.Extend(TimeSpan.FromMilliseconds(500));
        var firstExpiry = guard.ExpiresAt;
        guard.Extend(TimeSpan.FromMilliseconds(300));

        Assert.Equal(firstExpiry.AddMilliseconds(300), guard.ExpiresAt);
        Assert.True(guard.IsSpeaking);
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(guard.IsSpeaking);
        Assert.Contains(logs, message => message.StartsWith("speech guard entered", StringComparison.Ordinal));
        Assert.Contains(logs, message => message.StartsWith("speech guard extended", StringComparison.Ordinal));
        Assert.Contains("speech guard exited", logs);
    }
}
