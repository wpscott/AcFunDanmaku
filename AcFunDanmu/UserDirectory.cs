using System.Collections.Concurrent;

namespace AcFunDanmu;

/// <summary>Display information for one account, from the live socket or the web card API.</summary>
public sealed record UserProfile(long UserId, string Name, string HeadUrl);

/// <summary>
/// One directory of account display information, shared by every socket in a process.
/// </summary>
/// <remarks>
/// Live action signals carry a nickname for free, so the danmaku side seeds names without any request.
/// Ids that still lack a name resolve through <see cref="UserCardClient"/> once and stay cached for the process.
/// </remarks>
public sealed class UserDirectory
{
    private readonly ConcurrentDictionary<long, UserProfile> _profiles = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly UserCardClient? _cards;

    public UserDirectory(UserCardClient? cards = null) => _cards = cards;

    /// <summary>Accounts with a resolved name.</summary>
    public IReadOnlyCollection<UserProfile> Known => _profiles.Values.ToArray();

    public bool TryGet(long userId, out UserProfile profile) =>
        _profiles.TryGetValue(userId, out profile!) && !string.IsNullOrEmpty(profile.Name);

    /// <summary>The display name, or the id when the directory has nothing yet.</summary>
    public string Label(long userId) => TryGet(userId, out var profile) ? profile.Name : userId.ToString();

    /// <summary>Records what a push reported, without any request.</summary>
    public void Remember(long userId, string name, string headUrl = "")
    {
        if (userId <= 0 || string.IsNullOrEmpty(name)) return;

        _profiles[userId] = new UserProfile(userId, name, headUrl);
    }

    /// <summary>Returns the known profiles for <paramref name="userIds"/>, resolving the rest in one batch.</summary>
    public async Task<IReadOnlyDictionary<long, UserProfile>> ResolveAsync(IEnumerable<long> userIds,
        CancellationToken cancellationToken = default)
    {
        var wanted = userIds.Where(id => id > 0).Distinct().ToArray();
        var resolved = new Dictionary<long, UserProfile>();

        foreach (var id in wanted) if (TryGet(id, out var known)) resolved[id] = known;

        var missing = wanted.Where(id => !resolved.ContainsKey(id)).ToArray();

        if (missing.Length == 0 || _cards is null) return resolved;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A concurrent caller may have filled the gap while this one waited for the gate.
            missing = missing.Where(id => !TryGet(id, out _)).ToArray();
            if (missing.Length == 0) return resolved;

            foreach (var (id, card) in await _cards.GetAsync(missing, cancellationToken).ConfigureAwait(false))
            {
                // The response can carry accounts this call did not ask for; those must not replace known names.
                if (!missing.Contains(id)) continue;

                var profile = new UserProfile(id, card.Name, card.HeadUrl);
                _profiles[id] = profile;
                resolved[id] = profile;
            }
        }
        finally
        {
            _gate.Release();
        }

        return resolved;
    }
}
