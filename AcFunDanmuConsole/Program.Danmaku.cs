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

          Subscribe(im, identity.UserId, null, directory);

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
