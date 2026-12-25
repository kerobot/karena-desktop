using System.Text.Json;

namespace IntegrationConsole;

internal static class ConsoleLog
{
    private static readonly object Sync = new();

    public static void Write(string category, string message, ConsoleColor color = ConsoleColor.Gray)
    {
        lock (Sync)
        {
            var previous = Console.ForegroundColor;
            try
            {
                if (!Console.IsErrorRedirected)
                    Console.ForegroundColor = color;
                Console.Error.WriteLine($"{DateTimeOffset.Now:HH:mm:ss.fff zzz} [{category}] {message}");
            }
            finally
            {
                if (!Console.IsErrorRedirected)
                    Console.ForegroundColor = previous;
            }
        }
    }

    public static void Event<T>(T value) =>
        Console.Out.WriteLine(JsonSerializer.Serialize(value));
}
