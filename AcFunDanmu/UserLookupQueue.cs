using System.Collections.Concurrent;

namespace AcFunDanmu;

/// <summary>
/// Collects account ids the directory lacks and resolves them in batches away from the socket thread.
/// </summary>
/// <remarks>
/// The socket raises messages on its receive loop, so a lookup there would stall dispatch for a round trip.
/// <see cref="Enqueue"/> only records the id; <see cref="RunAsync"/> drains the queue once per window.
/// </remarks>
public sealed class UserLookupQueue
{
    private readonly UserDirectory _directory;
    private readonly ConcurrentQueue<long> _pending = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly TimeSpan _window;

    public UserLookupQueue(UserDirectory directory, TimeSpan? batchWindow = null)
    {
        _directory = directory;
        _window = batchWindow ?? TimeSpan.FromMilliseconds(250);
    }

    /// <summary>Queues an id the directory does not know yet; this call makes no request.</summary>
    public void Enqueue(long userId)
    {
        if (userId <= 0 || _directory.TryGet(userId, out _)) return;

        _pending.Enqueue(userId);
        _signal.Release();
    }

    /// <summary>Resolves queued ids until the token fires, sending one batch per window.</summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
                await Task.Delay(_window, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            var batch = new HashSet<long>();
            while (_pending.TryDequeue(out var id)) batch.Add(id);
            if (batch.Count == 0) continue;

            try
            {
                await _directory.ResolveAsync(batch, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
