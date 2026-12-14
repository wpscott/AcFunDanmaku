using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AcFunDanmu;
using Microsoft.Extensions.Logging;
using Serilog;

namespace AcFunDanmuConsole;

internal partial class Program
{
    /// <summary>
    /// Runs the live danmaku, private-message and notification monitors side by side until the user cancels.
    /// </summary>
    /// <remarks>
    /// Each monitor owns its own cancellation token linked to one source, so a failure in one leaves the
    /// other two running. The badge monitor stores its watermarks under the local application data folder.
    /// </remarks>
    private static async Task RunWatchAsync(long roomId, bool anonymous)
    {
        using var loggerFactory = new LoggerFactory().AddSerilog();
        using var stop = new CancellationTokenSource();

        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            stop.Cancel();
        };

        await using var client = new Client(loggerFactory.CreateLogger<Client>());

        var identity = await ResolveLoginAsync(client, "qr.png", allowQr: true).ConfigureAwait(false);

        if (identity is null)
        {
            Log.Warning("QR login did not complete");
            return;
        }

        using var cards = new UserCardClient(identity.Cookies, loggerFactory.CreateLogger<UserCardClient>());
        var directory = new UserDirectory(cards);

        var live = WatchAsync("live", token => client.StartAsync(roomId, token), stop.Token);
        var messages = WatchMessagesAsync(identity, directory, anonymous, loggerFactory, stop.Token);
        var badges = WatchBadgesAsync(identity, anonymous, loggerFactory, stop.Token);

        Log.Information("Watching room {RoomId}, private messages and notifications; press Ctrl+C to stop", roomId);

        await Task.WhenAll(live, messages, badges).ConfigureAwait(false);
    }

    private static async Task WatchMessagesAsync(LinkIdentity identity, UserDirectory directory, bool anonymous,
        ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        await using var im = new ImClient(identity, loggerFactory.CreateLogger<ImClient>())
        {
            BackfillOnConnect = true,
        };

        using var lookups = new CancellationTokenSource();

        im.SessionsReceived += (_, sessions) =>
        {
            if (anonymous) return;

            var ids = sessions.Select(session => session.Target?.Uid ?? 0).Where(id => id > 0).ToArray();

            directory.ResolveAsync(ids).GetAwaiter().GetResult();
        };

        var queue = new UserLookupQueue(directory);
        _ = queue.RunAsync(lookups.Token);

        Subscribe(im, identity.UserId, anonymous, directory, queue);

        try
        {
            await im.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The caller stopped the watch.
        }
        catch (Exception exception)
        {
            Log.Error(exception, "The private-message monitor stopped");
        }
    }

    private static async Task WatchBadgesAsync(LinkIdentity identity, bool anonymous, ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        using var notify = new NotifyClient(identity, loggerFactory.CreateLogger<NotifyClient>());
        await using var poller = new BadgePoller(notify, new BadgeStateStore(),
            logger: loggerFactory.CreateLogger<BadgePoller>());

        poller.Changed += batch => PrintNotifications(batch, anonymous);
        poller.Failed += (category, error) => Log.Warning(error, "The notification monitor could not read {Category}", category);

        try
        {
            await poller.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The caller stopped the watch.
        }
        catch (Exception exception)
        {
            Log.Error(exception, "The notification monitor stopped");
        }
    }

    private static void PrintNotifications(NotifyBatch batch, bool anonymous)
    {
        if (anonymous)
        {
            Log.Information("NOTIFY {Category}: {Count} new, {Total} total", batch.Category, batch.Items.Count,
                batch.TotalCount);
            return;
        }

        foreach (var item in batch.Items)
        {
            Log.Information("NOTIFY {Category} {Time} {Sender}: {Text}", batch.Category, FormatTime(item.Timestamp),
                string.IsNullOrEmpty(item.UserName) ? item.UserId.ToString() : item.UserName, item.Text);
        }
    }

    private static async Task WatchAsync(string name, Func<CancellationToken, Task> monitor,
        CancellationToken cancellationToken)
    {
        try
        {
            await monitor(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The caller stopped the watch.
        }
        catch (Exception exception)
        {
            Log.Error(exception, "The {Name} monitor stopped", name);
        }
    }
}
