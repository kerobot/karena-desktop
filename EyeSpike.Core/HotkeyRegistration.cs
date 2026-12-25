using System.ComponentModel;

namespace EyeSpike.Core;

public static class HotkeyRegistration
{
    public static bool TryRegister(Func<bool> register)
    {
        try { return register(); }
        catch (Win32Exception) { return false; }
    }

    public static string GetStatusMessage(bool available) => available
        ? "グローバルホットキー: Ctrl + Shift + F8"
        : "ホットキー利用不可（画面ボタンのみ）";
}
