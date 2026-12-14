using System.Text.Json.Serialization;

namespace AcFunDanmu.Models.Client
{
    /// <summary>One cookie, in the form the login store writes it.</summary>
    public sealed class StoredCookie
    {
        [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;

        [JsonPropertyName("value")] public string Value { get; set; } = string.Empty;

        [JsonPropertyName("domain")] public string Domain { get; set; } = string.Empty;

        [JsonPropertyName("path")] public string Path { get; set; } = "/";

        /// <summary>Expiry as a Unix millisecond timestamp; 0 for a session cookie.</summary>
        [JsonPropertyName("expires")] public long Expires { get; set; }

        [JsonPropertyName("secure")] public bool Secure { get; set; }
    }

    /// <summary>The saved login: the account id plus the cookies that mint app tokens.</summary>
    public sealed class StoredLogin
    {
        [JsonPropertyName("userId")] public long UserId { get; set; }

        [JsonPropertyName("savedAt")] public long SavedAt { get; set; }

        [JsonPropertyName("cookies")] public List<StoredCookie> Cookies { get; set; } = [];
    }
}
