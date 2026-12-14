# 通知与角标（NotifyClient / BadgePoller）

消息中心的评论、赞、@、礼物和系统通知。实现位于 `NotifyClient.cs`、`BadgePoller.cs` 与 `BadgeStateStore.cs`。

## 接口

```
GET https://api-new.app.acfun.cn/rest/app/notify/load?type={category}&pCursor={cursor}
```

以登录 cookie 鉴权（无 cookie 返回 401），网页登录即可，不需要 app 登录的 `access_token`。`pCursor` 为空表示第一页，返回 `pCursor == "no_more"` 表示结束。

## 分类

| type | 标题资源 | 内容 |
|---|---|---|
| 1 | `message_notice_site_text` | 站内通知 |
| 2 | `comment_text` | 评论 |
| 3 | `message_like_text` | 赞 |
| 4 | `message_at_text` | @我 |
| 8 | `message_gift_text` | 礼物（含香蕉） |
| 9 | `message_system_notice_text` | 系统通知 |
| 14 | `moment_reaction` | 动态赞 |

## 响应

```json
{
  "result": 0,
  "pCursor": "…",
  "pCount": 2,
  "totalCount": 21,
  "notifies": [ … ],
  "customNotifies": [ { "version": 1, "content": { … } } ],
  "useOldParsingNotifyTypes": [ … ],
  "requestId": "…"
}
```

`totalCount` 即该分类的角标数字。两种条目结构并存。

### customNotifies[].content（新结构）

| 字段 | 说明 |
|---|---|
| notifyId、notifyType、timestamp | 序号、类型、时间 |
| userId、userName、userImg、avatarFrame | 发送者 |
| resourceId、resourceType、displayType、groupId | 关联资源 |
| extData | `text`、`commentContent`、`replyCommentContent`、`imageUrls`、`videoId`、`commentId`、`replyCommentId` 等 |
| contentData | `[{type, content, href}]` 文本分段，香蕉与奖励类通知使用 |

### notifies[]（旧结构）

`notifyId`、`notifyType`、`timestamp`、`userId`、`userName`、`userImg`、`avatarFrame`、`resourceId`、`resourceType`、`commentId`、`replyCommentId`、`resourceTitle`、`body`、`title`、`reason`、`giftId`、`notifyContent`、`firstPayReward`、`commentContent`、`replyCommentContent`、`replyUserName`、`bananaCount`、`giftCount`、`count`。

`notifyContent` 有值时直接作为正文；否则由类型决定模板。

## notifyType

| 值 | 名称 | 值 | 名称 |
|---|---|---|---|
| 0 | NO_SUPPORT | 18 | USER_REWARD |
| 1 | COMMENT_LIKE | 19 | LIKE_SHORT_VIDEO |
| 2 | COMMENT | 20 | COMMENT_SHORT_VIDEO |
| 3 | BANANA | 21 | COMMENT_LIKE_SHORT_VIDEO |
| 4 | COLLECTION | 22 | CONTRIBUTE_PASS_SHORT_VIDEO |
| 5 | FANS_REMIND | 23 | AT |
| 6 | CONTRIBUTE_PASS | 24–25 | DANMU/COMMENT_REVIEWED_REJECT |
| 7 | CONTRIBUTE_REJECT | 26–29 | LIVE_PERMISSION_* |
| 8 | COMMENT_LIKE_MOMENT | 30 | LIVE_END_BANANA |
| 9 | COMMENT_MOMENT | 36 | DYNAMIC_AT |
| 10 | REWARD | 37 | DYNAMIC_PRAISE |
| 11 | FIRST_RECHARGE_GIFT | 48 | DANMU_PRAISE |
| 12 | BANANA_MOMENT | 59–61 | VOTE_*/REPOST_DYNAMIC |
| 13 | RECOMMEND | 93 | MOMENT_REACTION |
| 14 | LIKE | | |
| 15–17 | BANGUMI/UNLOCK_TICKET | | |

## 模板（来自资源字符串）

| 类型 | 资源 | 文案 |
|---|---|---|
| 1 COMMENT_LIKE | `message_remind_like_text` | 赞了你的评论 |
| 2 COMMENT | `message_remind_comment_text` | 评论了你的稿件 |
| 3 BANANA | `message_content_gift_notify_banana_text` | 给你的%s%s投了%d根香蕉，能在香蕉商城兑换哦。 |
| 4 COLLECTION | `message_content_notify_collection_text` | 有人收藏了你的%s稿件%s |
| 5 FANS_REMIND | `message_content_notify_fans_follow_text` | %s 关注了你，%s |
| 9 COMMENT_MOMENT | `message_remind_comment_moment_text` | 评论了你的动态 |
| 10 REWARD | `message_content_gift_notify_reward_text` | 给你的%s%s投了%d个%s，可在客户端我的钱包查看收益。 |
| 12 BANANA_MOMENT | `message_content_gift_notify_banana_moment_text` | 给你的动态投了%d根香蕉，能在香蕉商城兑换商品哦。 |
| 14 LIKE | `message_remind_like_center_text` | 赞了你的%s |
| 18 USER_REWARD | `message_content_gift_user_notify_reward_text` | 访问了你的个人主页，并投了%d个%s表示鼓励，可在客户端钱包查看收益 |
| 23 AT | `message_at_comment_text` | 在评论中提到了你 |
| 36 DYNAMIC_AT | `message_at_dynamic_text` | 在动态中提到了你 |

- **投蕉**：类型 3、12（直播结束时另有 30）。
- **投桃**：类型 10（稿件）与 18（个人主页），币种名在 `giftId`，数量在 `giftCount`。
- 匿名输出（`--anonymous` 或 `--anonymous-category`）按上表去掉发送者和占位符，例如“赞了你的作品”“在评论中提到了你”。

## 轮询流程（BadgePoller）

1. 首次运行且无存档：抓取每个分类第一页，只写入水位，不发布事件。
2. 之后每轮并发抓取全部分类，最多 3 个请求在途；默认间隔 120 秒。
3. 水位 `BadgeWatermark { TotalCount, LastNotifyId, LastTimestamp }` 按分类持久化到 `%LOCALAPPDATA%\AcFunDanmaku\badges.json`（源生成 JSON，兼容裁剪）。
4. 新条目判定：`notifyId > LastNotifyId`；没有 id 时比较 `timestamp`。
5. 首页全部为新时按 `pCursor` 最多再翻 2 页，避免一次遗漏大量通知。
6. 数量下降（删除或已读）只更新水位，不发布。
7. 单个分类失败（401/网络/JSON）触发 `Failed`，其余分类继续。
8. 事件 `NotifyBatch(NotifyCategory, TotalCount, Items)`，每个分类每轮最多一次。
9. `Redact` 为 true 时，发布前对条目调用 `NotifyItem.Redacted()`，事件不再携带发送者身份。

## 与 clock/r 的关系

`/rest/app/clock/r` 返回聚合计数，但需要 app 登录的 `access_token`；用网页 cookie、`<sid>_st`、`<sid>.at` 或 `ssecurity` 得到的结果都是空的 `{"result":0}`。`notify/load` 每页自带 `totalCount`，因此实现不使用 clock/r。

## 网页投桃（对照）

UP 主页的“去鼓励”走支付 SDK：

```
GET  /rest/pc-direct/pay/reward/resource/cardInfo?resourceId={uid}&resourceType=5&position=
POST /rest/pc-direct/pay/reward/resource      { resourceId, resourceType, cardId }
```

`resourceType` 5 表示用户；注册礼物分档 10/66/233/520 个桃。App 对应 `/rest/app/pay/reward/resource` 与 `/cardInfo`。接收方的通知即上表的类型 10、18。
