using System.Net.Sockets;

namespace EyeSpike.Core;

public static class StartupErrors
{
    public const string TokenNotConfigured =
        "起動できません。環境変数 EYE_SPIKE_TOKEN が未設定です。";

    public static string GetMessage(Exception exception)
    {
        if (ContainsAddressInUse(exception))
            return "起動できません。API ポート 9877 は使用中です。";
        return "起動できません。サービスの設定と API ポート 9877 を確認してください。";
    }

    private static bool ContainsAddressInUse(Exception? exception)
    {
        if (exception is null) return false;
        if (exception is SocketException socketException &&
            socketException.SocketErrorCode == SocketError.AddressAlreadyInUse)
            return true;
        if (exception is AggregateException aggregate &&
            aggregate.InnerExceptions.Any(ContainsAddressInUse))
            return true;
        return ContainsAddressInUse(exception.InnerException);
    }
}
