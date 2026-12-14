using System.Text.Json;

namespace AcFunDanmu.Native;

/// <summary>Client options, read from the JSON string passed to <c>acfun_client_create</c>.</summary>
internal sealed record NativeConfig(long RoomId, bool PrivateMessages, bool Notifications, int PollSeconds, int QueueCapacity)
{
    /// <summary>Parses the options; an empty or null pointer yields the defaults.</summary>
    public static NativeConfig Parse(IntPtr utf8)
    {
        if (utf8 == IntPtr.Zero) return new NativeConfig(0, true, true, 120, 8192);

        var json = System.Runtime.InteropServices.Marshal.PtrToStringUTF8(utf8);
        if (string.IsNullOrWhiteSpace(json)) return new NativeConfig(0, true, true, 120, 8192);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        return new NativeConfig(
            GetInt64(root, "roomId", 0),
            GetBool(root, "privateMessages", true),
            GetBool(root, "notifications", true),
            Math.Clamp((int)GetInt64(root, "pollSeconds", 120), 5, 3600),
            Math.Clamp((int)GetInt64(root, "queueCapacity", 8192), 16, 1_000_000));
    }

    private static long GetInt64(JsonElement root, string name, long fallback) =>
        root.TryGetProperty(name, out var value) && value.TryGetInt64(out var number) ? number : fallback;

    private static bool GetBool(JsonElement root, string name, bool fallback) =>
        root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;
}
