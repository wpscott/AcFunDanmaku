using AcFunDanmu;
using AcFunDanmu.Enums;
using Google.Protobuf;
using ImcMessageType = AcFunDanmu.Im.Cloud.Message.ImcMessageType;
using CloudCustom = AcFunDanmu.Im.Cloud.Message.Custom;
using CloudText = AcFunDanmu.Im.Cloud.Message.Text;
using Microsoft.Extensions.Logging;
using Serilog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Timer = System.Timers.Timer;

namespace AcFunDanmuConsole;

internal partial class Program
{
    /// <summary>
    /// Opens the private-message socket, reusing a saved login when it still works and showing a QR code otherwise.
    /// </summary>
    /// <remarks>
    /// The login exchange trades the saved cookies for an app token; rejected cookies yield a visitor token,
    /// a mailbox. A terminal cannot render the code, so the QR also goes to a PNG.
    /// </remarks>
    private static async Task RunPrivateMessageAsync(PmOptions options)
    {
        using var loggerFactory = new LoggerFactory().AddSerilog();
        await using var client = new Client(loggerFactory.CreateLogger<Client>());

        var identity = await ResolveLoginAsync(client, options.ImagePath, allowQr: true);

        if (identity is null)
        {
            Log.Warning("QR login did not complete");
            return;
        }

        using var cards = new UserCardClient(identity.Cookies, loggerFactory.CreateLogger<UserCardClient>());
        var directory = new UserDirectory(cards);

        await using var im = new ImClient(identity, loggerFactory.CreateLogger<ImClient>())
        {
            PullOnConnect = options.Targets,
            BackfillOnConnect = options.Backfill,
        };

        if (!options.Stream && options.Backfill)
        {
            await RunGroupedAsync(im, identity.UserId, options.Anonymous, directory).ConfigureAwait(false);
            return;
        }

        if (!options.Stream)
        {
            // This mode asks for no history: let the session list arrive, then exit.
            _ = im.RunAsync();
            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            return;
        }

        using var lookups = new CancellationTokenSource();
        var queue = new UserLookupQueue(directory);
        _ = queue.RunAsync(lookups.Token);

        im.SessionsReceived += (_, sessions) =>
        {
            if (options.Anonymous is PmAnonymousLevel.Someone or PmAnonymousLevel.ContentOnly) return;

            var ids = sessions.Select(session => session.Target?.Uid ?? 0).Where(id => id > 0).ToArray();

            directory.ResolveAsync(ids).GetAwaiter().GetResult();
        };


        Subscribe(im, identity.UserId, options.Anonymous, directory, queue);

        await im.RunAsync();

        await lookups.CancelAsync();
    }


    private static void Subscribe(ImClient im, long selfUid, PmAnonymousLevel? anonymous = null,
        UserDirectory? directory = null, UserLookupQueue? lookups = null)
    {
        im.MessageReceived += (sender, message) =>
        {
            if (anonymous is not null)
            {
                if (anonymous is PmAnonymousLevel.Sender or PmAnonymousLevel.Recipient or PmAnonymousLevel.Content)
                {
                    lookups?.Enqueue(message.FromUid);

                    if (anonymous == PmAnonymousLevel.Recipient) lookups?.Enqueue(message.ToUid);
                }

                LogAnonymousMessage(message, selfUid, anonymous.Value, directory);
                return;
            }

            lookups?.Enqueue(message.FromUid);

            Log.Information("IM {Time} {Sender} -> {TargetId} {Type}: {Body}", FormatTime(message.TimestampMs),
                SenderLabel(message.FromUid, selfUid, directory), message.TargetId, message.ContentType, Body(message));
        };

        im.UnknownContentType += (_, message) =>
            Log.Information("IM {TargetId} unknown contentType {RawContentType}: {Length} bytes", message.TargetId,
                message.RawContentType, message.Content.Length);

        im.PushUnhandled += (_, push) => Log.Debug("IM unhandled push {Command}", push.Command);
    }

    /// <summary>Prints one private message at the requested disclosure level.</summary>
    private static void LogAnonymousMessage(ImMessage message, long selfUid, PmAnonymousLevel level,
        UserDirectory? directory)
    {
        var time = FormatTime(message.TimestampMs);
        var sender = SenderLabel(message.FromUid, selfUid, directory);
        var recipient = message.ToUid == selfUid ? "me" : SenderLabel(message.ToUid, selfUid, directory);

        switch (level)
        {
            case PmAnonymousLevel.Someone:
                Log.Information("IM {Time} someone sent a message", time);
                break;
            case PmAnonymousLevel.ContentOnly:
                Log.Information("IM {Time} someone sent {Body}", time, Body(message));
                break;
            case PmAnonymousLevel.Sender:
                Log.Information("IM {Time} {Sender} sent a message", time, sender);
                break;
            case PmAnonymousLevel.Recipient:
                Log.Information("IM {Time} {Sender} sent a message to {Recipient}", time, sender, recipient);
                break;
            default:
                Log.Information("IM {Time} {Sender} sent {Body}", time, sender, Body(message));
                break;
        }
    }
    /// <summary>The conversation a message belongs to: the other party, since pulled messages carry no target id.</summary>
    private static long ConversationOf(ImMessage message, long selfUid) =>
        message.FromUid == selfUid ? message.ToUid : message.FromUid != 0 ? message.FromUid : message.TargetId;

    /// <summary>Content type the server uses for a JSON card with a prologue and resource list.</summary>
    private const int ResourceCardContentType = 10001;

    private static string CustomText(ByteString content)
    {
        try
        {
            return CloudCustom.Parser.ParseFrom(content).Payload;
        }
        catch (InvalidProtocolBufferException)
        {
            return Preview(content);
        }
    }

    private static string ResourceCard(ByteString content)
    {
        try
        {
            using var document = JsonDocument.Parse(content.ToByteArray());
            var root = document.RootElement;

            var prologue = root.TryGetProperty("prologue", out var text) ? text.GetString() : null;
            var resources = root.TryGetProperty("resourceBody", out var body) && body.ValueKind == JsonValueKind.Array
                ? body.GetArrayLength()
                : 0;

            return $"[resource card] {prologue} ({resources} resource(s))";
        }
        catch (JsonException)
        {
            return $"unparsed resource card: {Preview(content)}";
        }
    }

    private static string Preview(ByteString content)
    {
        var text = System.Text.Encoding.UTF8.GetString(content.Span[..Math.Min(160, content.Length)]);
        var escaped = string.Concat(text.Select(c => char.IsControl(c) ? '.' : c));
        return $"[{content.Length} bytes] {escaped}";
    }

    private static string FormatTime(long timestampMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(timestampMs).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");

    private static string Label(long uid, UserDirectory? directory) =>
        directory is not null && directory.TryGet(uid, out var profile) ? profile.Name : uid.ToString();

    private static string SenderLabel(long fromUid, long selfUid, UserDirectory? directory = null) =>
        fromUid == selfUid ? "me"
        : directory is not null && directory.TryGet(fromUid, out var profile) ? profile.Name
        : fromUid == 0 ? "?" : fromUid.ToString(CultureInfo.InvariantCulture);

    private static string Body(ImMessage message) => message.ContentType switch
    {
        ImcMessageType.Text => CloudText.Parser.ParseFrom(message.Content).Text_.ReplaceLineEndings(" "),
        ImcMessageType.Custom => CustomText(message.Content),
        null when message.RawContentType == ResourceCardContentType => ResourceCard(message.Content),
        null => $"unknown contentType {message.RawContentType}: {Preview(message.Content)}",
        _ => $"<{message.ContentType}, {message.Content.Length} bytes>",
    };
    private static async Task RunGroupedAsync(ImClient im, long selfUid, PmAnonymousLevel? anonymous = null,
        UserDirectory? directory = null)
    {
        var collected = new ConcurrentDictionary<long, ConcurrentDictionary<long, List<ImMessage>>>();

        im.MessageReceived += (sender, message) =>
        {
            var bySender = collected.GetOrAdd(ConversationOf(message, selfUid),
                _ => new ConcurrentDictionary<long, List<ImMessage>>());
            var list = bySender.GetOrAdd(message.FromUid, _ => new List<ImMessage>());
            lock (list) list.Add(message);
        };

        im.UnknownContentType += (_, message) =>
            Log.Information("IM unknown contentType {RawContentType}", message.RawContentType);

        im.PushUnhandled += (_, push) => Log.Debug("IM unhandled push {Command}", push.Command);

        _ = im.RunAsync();

        // The backfill answers within a second or two; wait for it to settle before printing one block.
        await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

        var hideNames = anonymous is PmAnonymousLevel.Someone or PmAnonymousLevel.ContentOnly;
        var hideContent = anonymous is PmAnonymousLevel.Someone or PmAnonymousLevel.Sender
            or PmAnonymousLevel.Recipient;

        if (!hideNames && directory is not null)
        {
            await directory.ResolveAsync(collected.Values.SelectMany(senders => senders.Keys).ToArray())
                .ConfigureAwait(false);
        }
        foreach (var (conversation, bySender) in
                 collected.OrderByDescending(pair => pair.Value.Max(sender => sender.Value.Max(m => m.TimestampMs))))
        {
            var total = bySender.Sum(sender => sender.Value.Count);
            Console.WriteLine(hideNames
                ? $"\n=== anonymous: {total} message(s) ==="
                : $"\n=== conversation {Label(conversation, directory)}: {total} message(s) ===");

            foreach (var (fromUid, list) in bySender.OrderBy(pair => pair.Value.Min(m => m.TimestampMs)))
            {
                Console.WriteLine(hideNames
                    ? $"  [hidden] {list.Count} message(s)"
                    : $"  [{SenderLabel(fromUid, selfUid, directory)}] {list.Count} message(s)");

                foreach (var message in list.OrderBy(m => m.TimestampMs).ThenBy(m => m.SeqId))
                    Console.WriteLine(hideContent
                        ? $"    {FormatTime(message.TimestampMs)}  (content hidden)"
                        : $"    {FormatTime(message.TimestampMs)}  {Body(message)}");
            }
        }

        var byType = collected.Values
            .SelectMany(senders => senders.Values)
            .SelectMany(list => list)
            .GroupBy(message => message.ContentType is null ? $"unknown({message.RawContentType})" : message.ContentType.ToString())
            .OrderByDescending(group => group.Count())
            .Select(group => $"{group.Key} x{group.Count()}");

        Console.WriteLine($"\ntypes: {string.Join(", ", byType)}");
    }


}
