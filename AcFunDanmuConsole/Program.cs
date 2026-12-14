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
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Timer = System.Timers.Timer;

namespace AcFunDanmuConsole;

internal class Program
{
    private static async Task Main(string[] args)
    {
        Log.Logger = new LoggerConfiguration()
#if DEBUG
            .MinimumLevel.Debug()
#else
            .MinimumLevel.Information()
#endif
            .Enrich.FromLogContext()
            .WriteTo.Console()
            .WriteTo.Debug()
            .CreateLogger();

        await Start(args);
    }

    private static Task Start(string[] args)
    {
        // Usage: AcFunDanmuConsole <userId> [im]     live danmaku, optionally with the private-message socket
        //        AcFunDanmuConsole --qr [png] [uid] sign in, then print the mailbox grouped by sender
        //        AcFunDanmuConsole --logout          delete the saved login
        if (args.Length > 0 && args[0] == "--logout") { LoginStore.Clear(); Log.Information("Saved login cleared"); return Task.CompletedTask; }

        if (args.Length > 0 && args[0] == "--qr")
        {
            var positional = args.Skip(1).Where(arg => !arg.StartsWith("--", StringComparison.Ordinal)).ToArray();
            var imagePath = positional.Length > 0 ? positional[0] : "qr.png";
            var targets = positional.Length > 1 && long.TryParse(positional[1], out var target) ? new[] { target } : [];

            // Grouped output is the default; --stream keeps the socket open and prints messages as they arrive.
            return RunPrivateMessageAsync(imagePath, targets, args.Contains("--stream"), args.Contains("--backfill"),
                args.Contains("--anonymous"), args.Contains("--categories"));
        }

        if (args.Length == 0 || !long.TryParse(args[0], out var id)) return Task.CompletedTask;

        using EventWaitHandle ewh = new(false, EventResetMode.ManualReset);

        var retry = 0;
        var resetTimer = new Timer(30000);
        resetTimer.Elapsed += (_, _) => { retry = 0; };

        var loggerFactory = new LoggerFactory().AddSerilog();
        Client client = new(loggerFactory.CreateLogger<Client>());

        using var cards = new UserCardClient(client.Cookies, loggerFactory.CreateLogger<UserCardClient>());
        var directory = new UserDirectory(cards);

        client.Handler += (sender, messageType, payload) => HandleSignal(sender, messageType, payload, directory);
        client.OnEnd += () =>
        {
            if (retry < 3)
            {
                if (retry > 0)
                {
                    resetTimer.Stop();
                }

                Log.Information("Client closed, retrying");
                retry++;
                resetTimer.Start();

                _ = client.StartAsync(id);
            }
            else
            {
                Log.Information("Client closed, maybe live is end");
                ewh.Set();
            }
        };

        _ = client.StartAsync(id);

        if (args.Length > 1) _ = RunPrivateMessageSocketAsync(client, loggerFactory.CreateLogger<ImClient>(), directory);

        ewh.WaitOne();

        return Task.CompletedTask;
    }

    /// <summary>
    /// Opens the private-message socket, reusing a saved login when it still works and showing a QR code otherwise.
    /// </summary>
    /// <remarks>
    /// This checks the saved cookies by exchanging them for an app token; rejected cookies yield a visitor token,
    /// which cannot own a mailbox. It writes the code to a PNG because a terminal cannot render it reliably.
    /// </remarks>
    private static async Task RunPrivateMessageAsync(string imagePath, long[] pullTargets, bool stream = false,
        bool backfill = false, bool anonymous = false, bool categories = false)
    {
        using var loggerFactory = new LoggerFactory().AddSerilog();
        await using var client = new Client(loggerFactory.CreateLogger<Client>());

        var identity = await ResolveLoginAsync(client, imagePath, allowQr: true);

        if (identity is null)
        {
            Log.Warning("QR login did not complete");
            return;
        }

        using var cards = new UserCardClient(identity.Cookies, loggerFactory.CreateLogger<UserCardClient>());

        var directory = new UserDirectory(cards);
        await using var im = new ImClient(identity, loggerFactory.CreateLogger<ImClient>())
        {
            PullOnConnect = pullTargets,
            BackfillOnConnect = backfill,
        };

        if (categories)
        {
            await ProbeCategoriesAsync(im).ConfigureAwait(false);
            return;
        }

        if (!stream && backfill)
        {
            await RunGroupedAsync(im, identity.UserId, anonymous, directory).ConfigureAwait(false);
            return;
        }

        if (!stream)
        {
            // This mode asks for no history: let the session list arrive, then exit.
            _ = im.RunAsync();
            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            return;
        }

        im.SessionsReceived += (_, sessions) =>
        {
            if (anonymous) return;

            try
            {
                var ids = sessions.Select(session => session.Target?.Uid ?? 0).Where(id => id > 0).ToArray();

                directory.ResolveAsync(ids).GetAwaiter().GetResult();
            }
            catch (HttpRequestException)
            {
                // Names stay unresolved; the id still identifies the sender.
            }
        };

        Subscribe(im, identity.UserId, anonymous, directory);

        await im.RunAsync();
    }

    private static async Task ProbeCategoriesAsync(ImClient im)
    {
        _ = im.RunAsync();

        await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(false);

        for (var category = 1; category <= 5; category++)
        {
            Log.Information("Asking for session category {Category}", category);
            await im.SendSessionListAsync(categoryId: category).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
    }

    private static void Subscribe(ImClient im, long selfUid, bool anonymous = false, UserDirectory? directory = null)
    {
        im.MessageReceived += (sender, message) =>
        {
            if (anonymous)
            {
                Log.Information("IM {Time} received a private message ({Type})", FormatTime(message.TimestampMs),
                    message.ContentType);
                return;
            }

            // The directory resolves a sender the session list did not name, then caches it.
            if (directory is not null && message.FromUid > 0 && !directory.TryGet(message.FromUid, out _))
            {
                directory.ResolveAsync([message.FromUid]).GetAwaiter().GetResult();
            }

            Log.Information("IM {Time} {Sender} -> {TargetId} {Type}: {Body}", FormatTime(message.TimestampMs),
                SenderLabel(message.FromUid, selfUid, directory), message.TargetId, message.ContentType, Body(message));
        };

        im.UnknownContentType += (_, message) =>
            Log.Information("IM {TargetId} unknown contentType {RawContentType}: {Length} bytes", message.TargetId,
                message.RawContentType, message.Content.Length);

        im.PushUnhandled += (_, push) => Log.Debug("IM unhandled push {Command}", push.Command);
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
    private static async Task RunGroupedAsync(ImClient im, long selfUid, bool anonymous = false,
        UserDirectory? directory = null)
    {
        var collected = new ConcurrentDictionary<long, ConcurrentDictionary<long, List<ImMessage>>>();

        im.MessageReceived += (sender, message) =>
        {
            var bySender = collected.GetOrAdd(ConversationOf(message, selfUid),
                _ => new ConcurrentDictionary<long, List<ImMessage>>());
            var list = bySender.GetOrAdd(message.FromUid, _ => new List<ImMessage>());
            lock (list) list.Add(anonymous ? message.Redacted() : message);
        };

        im.UnknownContentType += (_, message) =>
            Log.Information("IM unknown contentType {RawContentType}", message.RawContentType);

        im.PushUnhandled += (_, push) => Log.Debug("IM unhandled push {Command}", push.Command);

        _ = im.RunAsync();

        // The backfill answers within a second or two; wait for it to settle before printing one block.
        await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);

        if (!anonymous && directory is not null)
        {
            await directory.ResolveAsync(collected.Values.SelectMany(senders => senders.Keys).ToArray())
                .ConfigureAwait(false);
        }
        foreach (var (conversation, bySender) in
                 collected.OrderByDescending(pair => pair.Value.Max(sender => sender.Value.Max(m => m.TimestampMs))))
        {
            var total = bySender.Sum(sender => sender.Value.Count);
            Console.WriteLine(anonymous
                ? $"\n=== anonymous: {total} message(s) ==="
                : $"\n=== conversation {Label(conversation, directory)}: {total} message(s) ===");

            foreach (var (fromUid, list) in bySender.OrderBy(pair => pair.Value.Min(m => m.TimestampMs)))
            {
                Console.WriteLine(anonymous
                    ? $"  [hidden] {list.Count} message(s)"
                    : $"  [{SenderLabel(fromUid, selfUid, directory)}] {list.Count} message(s)");

                foreach (var message in list.OrderBy(m => m.TimestampMs).ThenBy(m => m.SeqId))
                    Console.WriteLine(anonymous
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


    private static async Task RunPrivateMessageSocketAsync(Client client, ILogger<ImClient> logger,
        UserDirectory directory)
    {
        var identity = await ResolveLoginAsync(client, "qr.png", allowQr: false);

        // Without saved cookies the live connection still yields an identity, visitor or signed in.
        for (var attempt = 0; identity is null && attempt < 60; attempt++)
        {
            await Task.Delay(500);
            identity = client.CreatePrivateMessageIdentity();
        }

        if (identity is null)
        {
            Log.Warning("Private-message socket skipped: no saved login and the live client never authenticated");
            return;
        }

        await using var im = new ImClient(identity, logger);

        Subscribe(im, identity.UserId, false, directory);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await im.RunAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            Log.Information("Private-message socket stopped after its window");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Private-message socket failed");
        }
    }

    /// <summary>Restores the saved login, and falls back to a QR challenge when the caller passes <paramref name="allowQr"/>.</summary>
    /// <remarks>
    /// The check exchanges the saved cookies for an app token; rejected cookies yield a visitor token,
    /// which cannot own a mailbox. A terminal cannot render the code reliably, so the QR also goes to a PNG.
    /// </remarks>
    private static async Task<LinkIdentity?> ResolveLoginAsync(Client client, string imagePath, bool allowQr)
    {
        Log.Information("Login file: {Path}", LoginStore.DefaultPath);

        var identity = await client.TryRestoreLoginAsync();

        if (identity is not null || !allowQr) return identity;

        identity = await client.LoginWithQrCodeAsync(challenge =>
        {
            File.WriteAllBytes(imagePath, challenge.ToPngBytes());

            var modules = QrCodeImage.ExtractModules(QrCodeImage.DecodePng(challenge.ToPngBytes()));
            Console.WriteLine(QrCodeImage.ToConsoleText(modules, useAnsi: !Console.IsOutputRedirected));

            Log.Information("Scan the code above, or {Path}, before {ExpiresAt:HH:mm:ss}",
                Path.GetFullPath(imagePath), challenge.ExpiresAt);
        });

        return identity;
    }

    private static void HandleSignal(Client sender, string messageType, ByteString payload,
        UserDirectory directory)
    {
        switch (messageType)
        {
            // Includes comment, gift, enter room, like, follower
            case PushMessage.ACTION_SIGNAL:
                var actionSignal = ZtLiveScActionSignal.Parser.ParseFrom(payload);

                foreach (var item in actionSignal.Item)
                    switch (item.SignalType)
                    {
                        case PushMessage.ActionSignal.COMMENT:
                            foreach (var pl in item.Payload)
                            {
                                var comment = CommonActionSignalComment.Parser.ParseFrom(pl);
                                directory.Remember(comment.UserInfo.UserId, comment.UserInfo.Nickname);
                                Log.Information("{0} - {1}({2}): {3}", comment.SendTimeMs,
                                    comment.UserInfo.Nickname, comment.UserInfo.UserId, comment.Content);
                            }

                            break;
                        case PushMessage.ActionSignal.LIKE:
                            foreach (var pl in item.Payload)
                            {
                                var like = CommonActionSignalLike.Parser.ParseFrom(pl);
                                directory.Remember(like.UserInfo.UserId, like.UserInfo.Nickname);
                                Log.Information("{0} - {1}({2}) liked", like.SendTimeMs, like.UserInfo.Nickname,
                                    like.UserInfo.UserId);
                            }

                            break;
                        case PushMessage.ActionSignal.ENTER_ROOM:
                            foreach (var pl in item.Payload)
                            {
                                var enter = CommonActionSignalUserEnterRoom.Parser.ParseFrom(pl);
                                directory.Remember(enter.UserInfo.UserId, enter.UserInfo.Nickname);
                                Log.Information("{0} - {1}({2}) entered", enter.SendTimeMs, enter.UserInfo.Nickname,
                                    enter.UserInfo.UserId);
                            }

                            break;
                        case PushMessage.ActionSignal.FOLLOW:
                            foreach (var pl in item.Payload)
                            {
                                var follower = CommonActionSignalUserFollowAuthor.Parser.ParseFrom(pl);
                                directory.Remember(follower.UserInfo.UserId, follower.UserInfo.Nickname);
                                Log.Information("{0} - {1}({2}) followed", follower.SendTimeMs,
                                    follower.UserInfo.Nickname, follower.UserInfo.UserId);
                            }

                            break;
                        case PushMessage.NotifySignal.KICKED_OUT:
                        case PushMessage.NotifySignal.VIOLATION_ALERT:
                        case PushMessage.NotifySignal.LIVE_MANAGER_STATE:
                            break;
                        //case PushMessage.ActionSignal.THROW_BANANA:
                        //    foreach (var pl in item.Payload)
                        //    {
                        //        var enter = AcfunActionSignalThrowBanana.Parser.ParseFrom(pl);
                        //        Log.Information("{0} - {1}({2}) throwed {3} banana(s)", enter.SendTimeMs,
                        //            enter.Visitor.Name, enter.Visitor.UserId, enter.Count);
                        //    }

                        //    break;
                        case PushMessage.ActionSignal.GIFT:
                            foreach (var pl in item.Payload)
                            {
                                /*
                                 * Item Id
                                 * 1 - 香蕉
                                 * 2 - 吃瓜
                                 * 3 -
                                 * 4 - 牛啤
                                 * 5 - 手柄
                                 * 6 - 魔法棒
                                 * 7 - 好人卡
                                 * 8 - 星蕉雨
                                 * 9 - 告白
                                 * 10 - 666
                                 * 11 - 菜鸡
                                 * 12 - 打Call
                                 * 13 - 立FLAG
                                 * 14 - 窜天猴
                                 * 15 - AC机娘
                                 * 16 - 猴岛
                                 * 17 - 快乐水
                                 * 18 -
                                 * 19 -
                                 * 20 -
                                 * 21 - 生日快乐
                                 * 22 - 六一快乐
                                 * 23 -
                                 * 24 -
                                 * 25 -
                                 * 26 -
                                 * 27 -
                                 * 28 -
                                 * 29 - 大触
                                 * 30 - 鸽鸽
                                 * 31 - 金坷垃
                                 * 32 - 变身腰带
                                 * 33 - 情书
                                 * 34 - 狗粮
                                 * 35 - 氧气瓶
                                 */
                                var gift = CommonActionSignalGift.Parser.ParseFrom(pl);
                                if (Client.Gifts.TryGetValue(gift.GiftId, out var giftInfo))
                                {
                                    Log.Information("{0} - {1}({2}) sent gift {3} × {4}, Combo: {5}, value: {6}",
                                        gift.SendTimeMs, gift.UserInfo.Nickname, gift.UserInfo.UserId,
                                        giftInfo.Name, gift.BatchSize, gift.ComboCount, gift.Rank);
                                }
#if DEBUG
                                else
                                {
                                    Log.Information("ItemId: {0}, Value: {1}", gift.GiftId, gift.Rank);
                                }
#endif
                            }

                            break;
                        case PushMessage.ActionSignal.RICH_TEXT:
                            foreach (var pl in item.Payload)
                            {
                                var richText = CommonActionSignalRichText.Parser.ParseFrom(pl);
                                foreach (var segment in richText.Segments)
                                {
                                    switch (segment.SegmentCase)
                                    {
                                        case CommonActionSignalRichText.Types.RichTextSegment.SegmentOneofCase.None:
                                            break;
                                        case CommonActionSignalRichText.Types.RichTextSegment.SegmentOneofCase.UserInfo:
                                            break;
                                        case CommonActionSignalRichText.Types.RichTextSegment.SegmentOneofCase.Plain:
                                            break;
                                        case CommonActionSignalRichText.Types.RichTextSegment.SegmentOneofCase.Image:
                                            break;
                                        default:
                                            throw new ArgumentOutOfRangeException();
                                    }
                                }
                            }

                            break;
                        default:
                            foreach (var p in item.Payload)
                            {
#if DEBUG
                                Log.Information("Unhandled action type: {0}, content: {1}", item.SignalType,
                                    p.ToBase64());
#endif
                            }

                            break;
                    }

                break;
            // Includes current banana counts, watching count, like count and top 3 users sent gifts
            case PushMessage.STATE_SIGNAL:
                var stateSignal = ZtLiveScStateSignal.Parser.ParseFrom(payload);

                foreach (var item in stateSignal.Item)
                    switch (item.SignalType)
                    {
                        case PushMessage.StateSignal.ACFUN_DISPLAY_INFO:
                            var acInfo = AcfunStateSignalDisplayInfo.Parser.ParseFrom(item.Payload);
                            //Log.Information("Current banana count: {0}", acInfo.BananaCount);
                            break;
                        case PushMessage.StateSignal.DISPLAY_INFO:
                            var stateInfo = CommonStateSignalDisplayInfo.Parser.ParseFrom(item.Payload);
                            //Log.Information("{0} watching, {1} likes", stateInfo.WatchingCount, stateInfo.LikeCount);
                            break;
                        case PushMessage.StateSignal.TOP_USRES:
                            var users = CommonStateSignalTopUsers.Parser.ParseFrom(item.Payload);
                            //Log.Information("Top 3 users: {0}", string.Join(", ", users.User.Select(user => user.Detail.Name)));
                            break;
                        case PushMessage.StateSignal.RECENT_COMMENT:
                            var comments = CommonStateSignalRecentComment.Parser.ParseFrom(item.Payload);
                            foreach (var comment in comments.Comment)
                                Log.Information("{0} - {1}({2}): {3}", comment.SendTimeMs,
                                    comment.UserInfo.Nickname, comment.UserInfo.UserId, comment.Content);

                            break;
                        case PushMessage.StateSignal.CHAT_CALL:
                        case PushMessage.StateSignal.CHAT_ACCEPT:
                        case PushMessage.StateSignal.CHAT_READY:
                        case PushMessage.StateSignal.CHAT_END:
                        case PushMessage.StateSignal.CURRENT_RED_PACK_LIST:
                        case PushMessage.StateSignal.AR_LIVE_TREASURE_BOX_STATE:
                            break;
                        default:
#if DEBUG
                            Log.Information("Unhandled state type: {0}, content: {1}", item.SignalType, item.Payload);
#endif
                            break;
                    }

                break;
            case PushMessage.NOTIFY_SIGNAL:
                var notifySignal = ZtLiveScNotifySignal.Parser.ParseFrom(payload);
                foreach (var item in notifySignal.Item)
                    switch (item.SignalType)
                    {
                        case PushMessage.NotifySignal.KICKED_OUT:
                        case PushMessage.NotifySignal.VIOLATION_ALERT:
                        case PushMessage.NotifySignal.LIVE_MANAGER_STATE:
                            break;
                        default:
#if DEBUG
                            Log.Information("Unhandled notify type: {0}, content: {1}", item.SignalType, item.Payload);
#endif
                            break;
                    }

                break;
            default:
#if DEBUG
                Log.Information("Unhandled message type: {0}, content: {1}", messageType, payload);
#endif
                break;
        }
    }
}
