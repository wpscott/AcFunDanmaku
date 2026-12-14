using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AcFunDanmu;

/// <summary>Notification categories the site groups content into.</summary>
/// <remarks>The numbers come from the app's request type values; each maps to one message-centre tab.</remarks>
public enum NotifyCategory
{
    /// <summary>Site announcements.</summary>
    Announcement = 1,

    /// <summary>Replies to comments and works.</summary>
    Comment = 2,

    /// <summary>Likes on comments, works and moments.</summary>
    Like = 3,

    /// <summary>Mentions.</summary>
    At = 4,

    /// <summary>Gifts and support (bananas).</summary>
    Gift = 8,

    /// <summary>System notices.</summary>
    System = 9,

    /// <summary>Reactions on moments.</summary>
    MomentReaction = 14,
}

/// <summary>One notification, from either wire shape the endpoint returns.</summary>
public sealed record NotifyItem(
    long NotifyId,
    int NotifyType,
    long Timestamp,
    long UserId,
    string UserName,
    string Avatar,
    long ResourceId,
    int ResourceType,
    string Text,
    int GiftCount = 0,
    string GiftId = "")
{
    /// <summary>A copy that keeps the type, time and wording but drops the sender identity.</summary>
    /// <remarks>Text still describes the action, so a caller can print "someone liked …" without the name.</remarks>
    public NotifyItem Redacted() => this with
    {
        UserId = 0,
        UserName = string.Empty,
        Avatar = string.Empty,
    };
}

/// <summary>One page of a category, with the total the badge would show.</summary>
public sealed record NotifyPage(int TotalCount, string? Cursor, IReadOnlyList<NotifyItem> Items);

/// <summary>Raised when the server rejects the saved cookies.</summary>
public sealed class NotifyAuthRequiredException : Exception
{
    public NotifyAuthRequiredException()
        : base("The notification endpoint rejected the saved cookies.")
    {
    }
}

/// <summary>
/// Reads notification pages from the site's app API; the login cookies authenticate it.
/// </summary>
/// <remarks>
/// Each page carries both the category total and the items, so a poller reads the number and its
/// content from one request. Responses mix two shapes: <c>customNotifies</c> is rich, <c>notifies</c> is older.
/// </remarks>
public sealed class NotifyClient : IDisposable
{
    /// <summary>Endpoint that answers with a notification page for one category.</summary>
    public const string Endpoint = "https://api-new.app.acfun.cn/rest/app/notify/load";

    private readonly HttpClient _http;
    private readonly ILogger<NotifyClient> _logger;

    public NotifyClient(LinkIdentity identity, ILogger<NotifyClient>? logger = null)
        : this(new HttpClient(new HttpClientHandler { CookieContainer = identity.Cookies }), logger)
    {
    }

    internal NotifyClient(HttpClient http, ILogger<NotifyClient>? logger = null)
    {
        _http = http;
        _logger = logger ?? NullLogger<NotifyClient>.Instance;
    }

    /// <summary>Fetches one page of a category; null <paramref name="cursor"/> asks for the first page.</summary>
    public async Task<NotifyPage> GetPageAsync(NotifyCategory category, string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var url = $"{Endpoint}?type={(int)category}&pCursor={Uri.EscapeDataString(cursor ?? string.Empty)}";

        using var response = await _http.GetAsync(url, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new NotifyAuthRequiredException();

        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);

        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var root = document.RootElement;
        var total = root.TryGetProperty("totalCount", out var totalElement) && totalElement.TryGetInt32(out var value)
            ? value
            : 0;

        var next = root.TryGetProperty("pCursor", out var cursorElement) &&
                   cursorElement.ValueKind == JsonValueKind.String
            ? cursorElement.GetString()
            : null;

        var items = new List<NotifyItem>();

        if (root.TryGetProperty("customNotifies", out var reminders) && reminders.ValueKind == JsonValueKind.Array)
        {
            foreach (var reminder in reminders.EnumerateArray())
            {
                if (reminder.TryGetProperty("content", out var content)) AddRich(items, content);
            }
        }

        if (root.TryGetProperty("notifies", out var olds) && olds.ValueKind == JsonValueKind.Array)
        {
            foreach (var old in olds.EnumerateArray()) AddOld(items, old);
        }

        var page = items
            .GroupBy(item => item.NotifyId != 0 ? item.NotifyId : item.Timestamp)
            .Select(group => group.First())
            .OrderByDescending(item => item.NotifyId)
            .ThenByDescending(item => item.Timestamp)
            .ToArray();

        _logger.LogDebug("Notification page {Category}: total {Total}, {Count} item(s)", category, total, page.Length);

        var end = string.IsNullOrEmpty(next) || next == "no_more";

        return new NotifyPage(total, end ? null : next, page);
    }

    private static void AddRich(List<NotifyItem> items, JsonElement content)
    {
        var text = string.Empty;

        if (content.TryGetProperty("extData", out var ext))
        {
            text = Text(ext, "text");

            if (string.IsNullOrEmpty(text)) text = Text(ext, "commentContent");
            if (string.IsNullOrEmpty(text)) text = Text(ext, "replyCommentContent");
        }

        // Banana and other display-type items carry their text as segments instead of extData.
        if (string.IsNullOrEmpty(text) && content.TryGetProperty("contentData", out var segments) &&
            segments.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();

            foreach (var segment in segments.EnumerateArray())
            {
                var part = Text(segment, "content");
                if (!string.IsNullOrEmpty(part)) parts.Add(part);
            }

            text = string.Join(" ", parts);
        }

        items.Add(new NotifyItem(
            Number(content, "notifyId"),
            (int)Number(content, "notifyType"),
            Number(content, "timestamp"),
            Number(content, "userId"),
            Text(content, "userName"),
            Text(content, "userImg"),
            Number(content, "resourceId"),
            (int)Number(content, "resourceType"),
            text));
    }

    private static void AddOld(List<NotifyItem> items, JsonElement content)
    {
        var text = Text(content, "notifyContent");
        if (string.IsNullOrEmpty(text)) text = Text(content, "commentContent");
        if (string.IsNullOrEmpty(text)) text = Text(content, "body");
        if (string.IsNullOrEmpty(text)) text = Text(content, "title");

        var count = Number(content, "giftCount");
        if (count == 0) count = Number(content, "bananaCount");
        if (count == 0) count = Number(content, "count");

        items.Add(new NotifyItem(
            Number(content, "notifyId"),
            (int)Number(content, "notifyType"),
            Number(content, "timestamp"),
            Number(content, "userId"),
            Text(content, "userName"),
            Text(content, "userImg"),
            Number(content, "resourceId"),
            (int)Number(content, "resourceType"),
            text,
            (int)count,
            Text(content, "giftId")));
    }

    private static long Number(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.TryGetInt64(out var number) ? number : 0;

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    public void Dispose() => _http.Dispose();
}
