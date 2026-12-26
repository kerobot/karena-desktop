namespace Bridge;

public static class BridgeEndpoint
{
    public static async Task RunAsync(
        BridgeSession session,
        Func<Utterance, CancellationToken, Task<string>> respondAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(respondAsync);

        while (await session.ReceiveAsync(cancellationToken) is { } request)
        {
            var text = await respondAsync(request, cancellationToken);
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidDataException("The bridge response must contain text.");

            await session.SendAsync(new Utterance
            {
                Id = request.Id,
                Timestamp = DateTimeOffset.UtcNow,
                Direction = "mouth",
                Text = text
            }, cancellationToken);
        }
    }
}
