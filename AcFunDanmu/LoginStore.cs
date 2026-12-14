using AcFunDanmu.Models.Client;
using System.Net;
using System.Text.Json;

namespace AcFunDanmu;

/// <summary>
/// Keeps the login cookies between runs so the QR code is only needed once.
/// </summary>
/// <remarks>
/// The cookies are the durable credential: <c>id.app.acfun.cn/rest/app/token/get</c> exchanges them for an app
/// token on every start, so a stale token is never stored or trusted. The file lives under the user's local
/// application data, never in the working directory, and holds plain text; treat it as a password.
/// </remarks>
public static class LoginStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>
    /// <c>%LOCALAPPDATA%\AcFunDanmaku\login.json</c>, or the path in <c>ACFUN_LOGIN_PATH</c> when that is set.
    /// </summary>
    /// <remarks>The override keeps the file inside a workspace for tests and for hosts that confine writes elsewhere.</remarks>
    public static string DefaultPath
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable("ACFUN_LOGIN_PATH");
            if (!string.IsNullOrWhiteSpace(overridden)) return overridden;

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AcFunDanmaku", "login.json");
        }
    }

    /// <summary>Reads the saved login, or null when there is none or it cannot be parsed.</summary>
    public static StoredLogin? Load(string? path = null)
    {
        var file = path ?? DefaultPath;

        try
        {
            if (!File.Exists(file)) return null;

            var stored = JsonSerializer.Deserialize(File.ReadAllBytes(file), ClientModelsContext.Default.StoredLogin);
            return stored?.Cookies.Count > 0 ? stored : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes the cookies and the account id, creating the directory when needed.
    /// </summary>
    /// <returns>
    /// False when the store cannot write the file, which happens when the folder denies access or carries an integrity
    /// label the process cannot write through. A failed save still leaves a usable session, so it never throws.
    /// </returns>
    /// <remarks>Save skips the write when the container matches the saved cookies.</remarks>
    public static bool Save(CookieContainer cookies, long userId, string? path = null)
    {
        if (cookies is null) throw new ArgumentNullException(nameof(cookies));

        var file = path ?? DefaultPath;
        var stored = new StoredLogin
        {
            UserId = userId,
            SavedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Cookies = Normalise(CookieCompat.GetAllCookies(cookies).Select(ToStored)),
        };

        if (MatchesSaved(file, stored)) return true;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file,
                JsonSerializer.SerializeToUtf8Bytes(stored, ClientModelsContext.Default.StoredLogin));
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static List<StoredCookie> Normalise(IEnumerable<StoredCookie> cookies) =>
        cookies
            .OrderBy(cookie => cookie.Name, StringComparer.Ordinal)
            .ThenBy(cookie => cookie.Domain, StringComparer.Ordinal)
            .ThenBy(cookie => cookie.Path, StringComparer.Ordinal)
            .ToList();

    private static bool MatchesSaved(string file, StoredLogin current)
    {
        try
        {
            if (!File.Exists(file)) return false;

            var saved = JsonSerializer.Deserialize(File.ReadAllBytes(file),
                ClientModelsContext.Default.StoredLogin);

            if (saved is null || saved.UserId != current.UserId) return false;

            return Normalise(saved.Cookies).SequenceEqual(current.Cookies, StoredCookieComparer.Instance);
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed class StoredCookieComparer : IEqualityComparer<StoredCookie>
    {
        public static readonly StoredCookieComparer Instance = new();

        public bool Equals(StoredCookie? left, StoredCookie? right) =>
            left is not null && right is not null &&
            left.Name == right.Name &&
            left.Value == right.Value &&
            left.Domain == right.Domain &&
            left.Path == right.Path &&
            left.Expires == right.Expires &&
            left.Secure == right.Secure;

        public int GetHashCode(StoredCookie cookie) =>
            StringComparer.Ordinal.GetHashCode(cookie.Name) ^
            StringComparer.Ordinal.GetHashCode(cookie.Domain) ^
            StringComparer.Ordinal.GetHashCode(cookie.Path);
    }

    /// <summary>Deletes the saved login. Missing files are not an error.</summary>
    public static void Clear(string? path = null)
    {
        var file = path ?? DefaultPath;
        if (File.Exists(file)) File.Delete(file);
    }

    /// <summary>Rebuilds a cookie container from a stored login.</summary>
    public static CookieContainer ToContainer(StoredLogin stored)
    {
        if (stored is null) throw new ArgumentNullException(nameof(stored));

        var container = new CookieContainer();
        foreach (var cookie in stored.Cookies) container.Add(ToCookie(cookie));
        return container;
    }

    /// <summary>The stored cookies as live <see cref="Cookie"/> instances.</summary>
    public static IEnumerable<Cookie> ToCookies(StoredLogin stored)
    {
        foreach (var cookie in stored.Cookies) yield return ToCookie(cookie);
    }

    private static StoredCookie ToStored(Cookie cookie) => new()
    {
        Name = cookie.Name,
        Value = cookie.Value,
        Domain = cookie.Domain,
        Path = cookie.Path,
        Expires = cookie.Expires == DateTime.MinValue
            ? 0
            : new DateTimeOffset(cookie.Expires.ToUniversalTime()).ToUnixTimeMilliseconds(),
        Secure = cookie.Secure,
    };

    private static Cookie ToCookie(StoredCookie stored)
    {
        var cookie = new Cookie(stored.Name, stored.Value, stored.Path, stored.Domain)
        {
            Secure = stored.Secure,
        };

        if (stored.Expires > 0) cookie.Expires = DateTimeOffset.FromUnixTimeMilliseconds(stored.Expires).UtcDateTime;

        return cookie;
    }
}
