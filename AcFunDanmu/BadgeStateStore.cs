using System.Text.Json;

namespace AcFunDanmu;

/// <summary>How far one category has been read, so a restart does not announce old notifications.</summary>
public sealed record BadgeWatermark(int TotalCount, long LastNotifyId, long LastTimestamp);

/// <summary>Keeps one watermark per category in a JSON file beside the saved login.</summary>
public sealed class BadgeStateStore
{
    private readonly string _path;

    public BadgeStateStore(string? path = null) => _path = path ?? DefaultPath;

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AcFunDanmaku",
        "badges.json");

    /// <summary>Loads the stored marks; a missing or unreadable file yields an empty map.</summary>
    public IReadOnlyDictionary<NotifyCategory, BadgeWatermark> Load()
    {
        try
        {
            if (!File.Exists(_path)) return new Dictionary<NotifyCategory, BadgeWatermark>();

            var stored = JsonSerializer.Deserialize(File.ReadAllBytes(_path),
                BadgeJsonContext.Default.DictionaryStringBadgeWatermark);

            if (stored is null) return new Dictionary<NotifyCategory, BadgeWatermark>();

            var marks = new Dictionary<NotifyCategory, BadgeWatermark>();

            foreach (var (name, mark) in stored)
            {
                if (Enum.TryParse<NotifyCategory>(name, ignoreCase: true, out var category)) marks[category] = mark;
            }

            return marks;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return new Dictionary<NotifyCategory, BadgeWatermark>();
        }
    }

    /// <summary>Writes the marks; a failed write reports false instead of throwing.</summary>
    public bool Save(IReadOnlyDictionary<NotifyCategory, BadgeWatermark> marks)
    {
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            var stored = marks.ToDictionary(pair => pair.Key.ToString(), pair => pair.Value);

            File.WriteAllBytes(_path, JsonSerializer.SerializeToUtf8Bytes(stored,
                BadgeJsonContext.Default.DictionaryStringBadgeWatermark));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
