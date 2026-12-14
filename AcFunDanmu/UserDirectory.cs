using System.Collections.Concurrent;

namespace AcFunDanmu;

/// <summary>Display information for one account, from the live socket or the web card API.</summary>
public sealed record UserProfile(long UserId, string Name, string HeadUrl);

/// <summary>
/// One directory of account display information, shared by every socket in a process.
/// </summary>
/// <remarks>
/// Live action signals carry a nickname for free, so the danmaku side seeds names without any request.
/// Ids without a name resolve through <see cref="UserCardClient"/> once and stay cached until
/// <see cref="RefreshAfter"/> elapses, after which the next lookup fetches them again.
/// </remarks>
public sealed class UserDirectory
{
    private readonly ConcurrentDictionary<long, Entry> _profiles = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly UserCardClient? _cards;

    public UserDirectory(UserCardClient? cards = null, TimeSpan? refreshAfter = null)
    {
        _cards = cards;
        RefreshAfter = refreshAfter ?? TimeSpan.FromHours(1);
    }

    /// <summary>How long a resolved profile stays current before the next lookup fetches it again.</summary>
    public TimeSpan RefreshAfter { get; }

    /// <summary>Accounts with a resolved name.</summary>
    public IReadOnlyCollection<UserProfile> Known => _profiles.Values.Select(entry => entry.Profile).ToArray();

    public bool TryGet(long userId, out UserProfile profile)
    {
        if (_profiles.TryGetValue(userId, out var entry) && !string.IsNullOrEmpty(entry.Profile.Name))
        {
            profile = entry.Profile;
            return true;
        }

        profile = null!;
        return false;
    }

    /// <summary>The display name, or the id when the directory has nothing yet.</summary>
    public string Label(long userId) => TryGet(userId, out var profile) ? profile.Name : userId.ToString();

    /// <summary>Records what a push reported, without any request. A name-only report keeps the known avatar.</summary>
    public void Remember(long userId, string name, string headUrl = "")
    {
        if (userId <= 0 || string.IsNullOrEmpty(name)) return;

        var avatar = headUrl;
        if (string.IsNullOrEmpty(avatar) && _profiles.TryGetValue(userId, out var existing)) avatar = existing.Profile.HeadUrl;

        _profiles[userId] = new Entry(new UserProfile(userId, name, avatar), DateTimeOffset.UtcNow);
    }

    /// <summary>Returns the known profiles for <paramref name="userIds"/>, resolving the rest in one batch.</summary>
    /// <remarks>An entry older than <see cref="RefreshAfter"/> counts as missing here, so the next lookup reads a changed name.</remarks>
    public async Task<IReadOnlyDictionary<long, UserProfile>> ResolveAsync(IEnumerable<long> userIds,
        CancellationToken cancellationToken = default)
    {
        var wanted = userIds.Where(id => id > 0).Distinct().ToArray();
        var resolved = new Dictionary<long, UserProfile>();

        foreach (var id in wanted)
        {
            if (TryGet(id, out var known)) resolved[id] = known;
        }

        var missing = wanted.Where(id => !resolved.ContainsKey(id) || IsStale(id)).ToArray();

        if (missing.Length == 0 || _cards is null) return resolved;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A concurrent caller may have filled the gap while this one waited for the gate.
            missing = missing.Where(id => !resolved.ContainsKey(id) || IsStale(id)).ToArray();
            if (missing.Length == 0) return resolved;

            foreach (var (id, card) in await _cards.GetAsync(missing, cancellationToken).ConfigureAwait(false))
            {
                // The response can carry accounts this call did not ask for; those must not replace known names.
                if (!missing.Contains(id)) continue;

                var profile = new UserProfile(id, card.Name, card.HeadUrl);
                _profiles[id] = new Entry(profile, DateTimeOffset.UtcNow);
                resolved[id] = profile;
            }
        }
        finally
        {
            _gate.Release();
        }

        return resolved;
    }

    private bool IsStale(long userId) =>
        _profiles.TryGetValue(userId, out var entry) && DateTimeOffset.UtcNow - entry.FetchedAt > RefreshAfter;

    private sealed record Entry(UserProfile Profile, DateTimeOffset FetchedAt);
}
