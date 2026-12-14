using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AcFunDanmu;

/// <summary>A category change with the items that caused it.</summary>
public sealed record NotifyBatch(NotifyCategory Category, int TotalCount, IReadOnlyList<NotifyItem> Items);

/// <summary>
/// Polls notification categories, publishes the items that are new since the last pass, and keeps a
/// watermark per category.
/// </summary>
/// <remarks>
/// Each pass fetches categories concurrently, capped at three in flight, so one slow category does not
/// hold up the others. The first pass of a fresh store records marks only; later passes publish items
/// newer than those marks. The caller owns the <see cref="NotifyClient"/> and disposes it.
/// </remarks>
public sealed class BadgePoller : IAsyncDisposable
{
    private const int MaxPagesPerCategory = 3;

    private readonly NotifyClient _client;
    private readonly BadgeStateStore? _store;
    private readonly ILogger<BadgePoller> _logger;
    private readonly IReadOnlyList<NotifyCategory> _categories;
    private readonly TimeSpan _interval;
    private readonly SemaphoreSlim _inFlight = new(3);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<NotifyCategory, BadgeWatermark> _marks;
    private readonly object _sync = new();
    private Task? _loop;

    public BadgePoller(NotifyClient client, BadgeStateStore? store = null, TimeSpan? interval = null,
        IReadOnlyCollection<NotifyCategory>? categories = null, ILogger<BadgePoller>? logger = null)
    {
        _client = client;
        _store = store;
        _logger = logger ?? NullLogger<BadgePoller>.Instance;
        _categories = categories?.ToArray() ?? (NotifyCategory[])Enum.GetValues(typeof(NotifyCategory));
        _interval = interval ?? TimeSpan.FromSeconds(120);
        _marks = store is null
            ? new Dictionary<NotifyCategory, BadgeWatermark>()
            : new Dictionary<NotifyCategory, BadgeWatermark>(store.Load());
    }

    /// <summary>When set, published items carry no sender identity.</summary>
    /// <remarks>Use this to log or forward notifications without exposing who triggered them.</remarks>
    public bool Redact { get; init; }

    /// <summary>Raised once per category per pass that finds new items.</summary>
    public event Action<NotifyBatch>? Changed;

    /// <summary>Raised when one category fails; the other categories keep polling.</summary>
    public event Action<NotifyCategory, Exception>? Failed;

    /// <summary>The current watermarks, copied for safe reading.</summary>
    public IReadOnlyDictionary<NotifyCategory, BadgeWatermark> Marks
    {
        get
        {
            lock (_sync) return new Dictionary<NotifyCategory, BadgeWatermark>(_marks);
        }
    }

    /// <summary>Runs the polling loop until the token fires or the poller is disposed.</summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        _loop ??= RunAsync(cancellationToken);
        return _loop;
    }

    /// <summary>Runs one pass now and publishes any new items.</summary>
    public Task PollOnceAsync(CancellationToken cancellationToken = default) =>
        PollAsync(baseline: false, cancellationToken);

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);

        // A fresh store only records where each category starts; known marks publish what changed offline.
        await PollAsync(Marks.Count == 0, linked.Token).ConfigureAwait(false);

        try
        {
            while (true)
            {
                await Task.Delay(_interval, linked.Token).ConfigureAwait(false);
                await PollAsync(baseline: false, linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The caller or DisposeAsync stopped the loop.
        }
    }

    private async Task PollAsync(bool baseline, CancellationToken cancellationToken)
    {
        var passes = _categories.Select(category => PollCategoryAsync(category, baseline, cancellationToken));

        await Task.WhenAll(passes).ConfigureAwait(false);

        Persist();
    }

    private async Task PollCategoryAsync(NotifyCategory category, bool baseline, CancellationToken cancellationToken)
    {
        await _inFlight.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var page = await _client.GetPageAsync(category, null, cancellationToken).ConfigureAwait(false);
            var mark = ReadMark(category);

            var items = new List<NotifyItem>(page.Items);

            // When the whole first page is unseen, older unseen items may follow; walk the cursor.
            if (mark is not null && page.Cursor is not null && page.Items.Count > 0 &&
                page.Items.All(item => IsFresh(item, mark)))
            {
                var cursor = page.Cursor;

                for (var pageNumber = 1; pageNumber < MaxPagesPerCategory && cursor is not null; pageNumber++)
                {
                    var next = await _client.GetPageAsync(category, cursor, cancellationToken).ConfigureAwait(false);
                    if (next.Items.Count == 0) break;

                    items.AddRange(next.Items);
                    cursor = next.Cursor;

                    if (!next.Items.All(item => IsFresh(item, mark))) break;
                }
            }

            var (newestId, newestTimestamp) = Newest(items);

            WriteMark(category, new BadgeWatermark(page.TotalCount, newestId, newestTimestamp));

            if (baseline || mark is null) return;

            var fresh = items.Where(item => IsFresh(item, mark)).ToArray();
            if (fresh.Length == 0) return;

            _logger.LogInformation("Notifications {Category}: {Count} new of {Total}", category, fresh.Length,
                page.TotalCount);

            var published = Redact ? fresh.Select(item => item.Redacted()).ToArray() : fresh;

            Notify(Changed, new NotifyBatch(category, page.TotalCount, published));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or NotifyAuthRequiredException
                                              or JsonException)
        {
            _logger.LogWarning(exception, "Could not poll notifications for {Category}", category);
            Notify(Failed, category, exception);
        }
        finally
        {
            _inFlight.Release();
        }
    }

    private static bool IsFresh(NotifyItem item, BadgeWatermark mark) =>
        item.NotifyId != 0 ? item.NotifyId > mark.LastNotifyId : item.Timestamp > mark.LastTimestamp;

    private static (long NotifyId, long Timestamp) Newest(IEnumerable<NotifyItem> items)
    {
        long newestId = 0;
        long newestTimestamp = 0;

        foreach (var item in items)
        {
            if (item.NotifyId > newestId) newestId = item.NotifyId;
            if (item.Timestamp > newestTimestamp) newestTimestamp = item.Timestamp;
        }

        return (newestId, newestTimestamp);
    }

    private BadgeWatermark? ReadMark(NotifyCategory category)
    {
        lock (_sync) return _marks.TryGetValue(category, out var mark) ? mark : null;
    }

    private void WriteMark(NotifyCategory category, BadgeWatermark mark)
    {
        lock (_sync)
        {
            if (_marks.TryGetValue(category, out var existing))
            {
                mark = mark with
                {
                    LastNotifyId = Math.Max(existing.LastNotifyId, mark.LastNotifyId),
                    LastTimestamp = Math.Max(existing.LastTimestamp, mark.LastTimestamp),
                };
            }

            _marks[category] = mark;
        }
    }

    private void Persist()
    {
        if (_store is null) return;

        IReadOnlyDictionary<NotifyCategory, BadgeWatermark> marks;
        lock (_sync) marks = new Dictionary<NotifyCategory, BadgeWatermark>(_marks);

        try
        {
            if (!_store.Save(marks)) _logger.LogWarning("Could not save badge watermarks to {Path}", BadgeStateStore.DefaultPath);
        }
        catch (Exception exception)
        {
            // A failed write must not stop the polling loop.
            _logger.LogWarning(exception, "Could not save badge watermarks to {Path}", BadgeStateStore.DefaultPath);
        }
    }

    private void Notify<T>(Action<T>? handler, T argument)
    {
        try
        {
            handler?.Invoke(argument);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "A notification handler threw");
        }
    }

    private void Notify(Action<NotifyCategory, Exception>? handler, NotifyCategory category, Exception exception)
    {
        try
        {
            handler?.Invoke(category, exception);
        }
        catch (Exception handlerException)
        {
            _logger.LogError(handlerException, "A failure handler threw");
        }
    }

    /// <summary>Stops the polling loop; the client stays with the caller.</summary>
    public async ValueTask DisposeAsync()
    {
#if NET8_0_OR_GREATER
        await _lifetime.CancelAsync().ConfigureAwait(false);
#else
        _lifetime.Cancel();
#endif

        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when the loop ends through cancellation.
            }
        }

        _inFlight.Dispose();
        _lifetime.Dispose();
    }
}
