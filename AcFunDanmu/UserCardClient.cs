using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AcFunDanmu;

/// <summary>Display information for one account.</summary>
/// <param name="UserId">The account id the IM envelope carries.</param>
/// <param name="Name">The display name, which the IM envelope never carries.</param>
/// <param name="HeadUrl">Avatar image address.</param>
/// <param name="VerifiedType">Verification badge the account holds, 0 when unverified.</param>
/// <param name="Signature">Profile description.</param>
public sealed record UserCard(long UserId, string Name, string HeadUrl, int VerifiedType, string Signature);

/// <summary>
/// Resolves account ids to display names through the web API the site itself calls.
/// </summary>
/// <remarks>
/// The form post carries comma-joined user ids in its <c>ids</c> field, and the login cookies authenticate it.
/// Requests chunk at 100 ids.
/// </remarks>
public sealed class UserCardClient : IDisposable
{
    /// <summary>Endpoint that answers with a user list for a batch of ids.</summary>
    public const string Endpoint = "https://www.acfun.cn/rest/pc-direct/user/getUserCardList";

    private const int BatchSize = 100;

    private readonly HttpClient _http;
    private readonly ILogger<UserCardClient> _logger;

    public UserCardClient(CookieContainer cookies, ILogger<UserCardClient>? logger = null)
        : this(new HttpClient(new HttpClientHandler { CookieContainer = cookies })
            {
                BaseAddress = new Uri("https://www.acfun.cn"),
            }, logger)
    {
    }

    internal UserCardClient(HttpClient http, ILogger<UserCardClient>? logger = null)
    {
        _http = http;
        _logger = logger ?? NullLogger<UserCardClient>.Instance;
    }

    /// <summary>Looks up the cards for the given ids; ids the server omits are absent from the result.</summary>
    public async Task<Dictionary<long, UserCard>> GetAsync(IEnumerable<long> userIds,
        CancellationToken cancellationToken = default)
    {
        var ids = userIds.Where(id => id > 0).Distinct().ToArray();
        var cards = new Dictionary<long, UserCard>();

          for (var start = 0; start < ids.Length; start += BatchSize)
          {
              var batch = ids.Skip(start).Take(Math.Min(BatchSize, ids.Length - start)).ToArray();
              try
              {
                using var content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["ids"] = string.Join(',', batch),
                });

                using var response = await _http.PostAsync(Endpoint, content, cancellationToken)
                    .ConfigureAwait(false);

                response.EnsureSuccessStatusCode();

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken)
                    .ConfigureAwait(false);

                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                if (!document.RootElement.TryGetProperty("users", out var users)) continue;

                foreach (var user in users.EnumerateArray()) Add(cards, user);
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(ex, "Could not resolve {Count} user card(s)", batch.Length);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "User card response did not parse for {Count} id(s)", batch.Length);
            }
        }

        return cards;
    }

    private static void Add(Dictionary<long, UserCard> cards, JsonElement user)
    {
        if (!user.TryGetProperty("id", out var id) || !id.TryGetInt64(out var userId)) return;

        cards[userId] = new UserCard(
            userId,
            Text(user, "name"),
            Text(user, "headUrl"),
            user.TryGetProperty("verifiedType", out var verified) && verified.TryGetInt32(out var kind) ? kind : 0,
            Text(user, "signature"));
    }

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    public void Dispose() => _http.Dispose();
}
