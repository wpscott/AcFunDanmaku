# 私信 socket（ImClient）

主站 WebSocket，负责私信、会话列表和历史消息。实现位于 `ImClient.cs` 与 `LinkConnection.cs`。

## 传输

- 地址：`wss://klink-newproduct-ws1.kuaishouzt.com/`，失败时依次尝试 ws2、ws3
- 请求头：`Origin: https://live.acfun.cn`，`User-Agent: kuaishou 1.9.0.200`
- 帧：`AB CD 00 01` + 头长度 + 负载长度；头为 `PacketHeader`，负载为 AES 加密的 `UpstreamPayload`/`DownstreamPayload`
- 注册使用 `KEncryptionServiceToken`（密钥为 `ssecurity`/`acSecurity` 解码后的字节），注册后改用 `KEncryptionSessionKey`

## 登录与身份

`LinkIdentity`：

| 字段 | 私信取值 |
|---|---|
| AppId | 0 |
| Kpn | `ACFUN_APP` |
| Kpf | `PC_WEB` |
| SubBiz | 空 |
| ServiceToken | `<sid>_st`，例如 `acfun.midground.api_st` |
| SecurityKey | `ssecurity` 解码后的字节 |
| DeviceId | `web_` + SHA256(机器\|用户) 前 16 位，跨进程稳定 |

sid 固定为 `acfun.midground.api`。token 由 `POST https://id.app.acfun.cn/rest/app/token/get`（表单 `sid`）用网页 cookie 换取，返回 `ssecurity`、`userId`、`<sid>_st` 与 `<sid>.at`。

## 注册

`Basic.Register`，服务 token 加密：

| 字段 | 值 |
|---|---|
| appInfo.sdkVersion | `2.13.11-rc.2` |
| appInfo.linkVersion | `2.13.8` |
| deviceInfo.platformType | `H5_WINDOWS` |
| deviceInfo.deviceModel | `h5` |
| deviceInfo.deviceId | 上表的稳定 did |
| presenceStatus | `KPresenceOnline` |
| appActiveStatus | `KAppInForeground` |
| ztCommonInfo | kpn/kpf/uid/did |

`RegisterResponse` 返回 `instanceId` 和 `sessKey`，后续帧全部使用 `sessKey`。注册成功后依次发送 `Basic.ClientConfigGet` 与 `Message.Session`（`categoryId=0`）。

## 命令处理

| 命令 | 方向 | 处理 |
|---|---|---|
| `Basic.Register` | 收 | 非 0 错误码按 `LinkErrorCode` 分类为 LoginRequired/Disabled/Failed，不解析空响应 |
| `Basic.ClientConfigGet` | 发/收 | 仅记录版本 |
| `Message.Session` | 发/收 | 会话列表；列表为空时携带显式空 cookie 重试一次 |
| `Message.PullOld` | 发/收 | 历史消息，逐条发布 |
| `Push.Message` | 收 | 即时私信 |
| `Push.Sesssion`、`Push.SyncSession`、`Push.DataUpdate`、`Push.Message.PassThrough`、`Push.Channel.*`、`Push.Group.*` | 收 | 只作为 `PushUnhandled` 暴露，不解析 |

## 数据结构

`SessionListResponse.Sessions[]`：

| 字段 | 说明 |
|---|---|
| target.appId / target.uid | 会话对方 |
| maxSeqId / readSeqId | 最新序号与已读序号，拉取用 maxSeqId |
| unreadMsgCount | 未读数（服务端常返回 0） |
| latestMessage[] | 最近一条消息（repeated） |
| activeTime、cursor、targetReadSeqId | 排序与游标 |
| categoryId、chatTargetType、accountType | 分类与账户类型 |

`PullOldRequest`：

| 字段 | 说明 |
|---|---|
| target (User) | 会话对方对象，服务端按此定位，缺失时返回 0 条 |
| targetId、strTargetId | uid 的数字与字符串形式 |
| minSeq、maxSeq | maxSeq 为会话的 maxSeqId，0 表示从最新窗口拉 |
| count | 每次条数，默认 20 |

消息信封 `Message`：

| 字段 | 说明 |
|---|---|
| seqId、clientSeqId | 服务端序号与发送方序号 |
| fromUser.uid、toUser.uid | 发送者与接收者 |
| timestampMs | 毫秒时间戳 |
| contentType、content | 类型标签与负载 |
| targetId、strTargetId | 拉取消息的 targetId 通常为 0 |
| title | 部分通知类型使用 |

对外事件 `ImMessage`：`SeqId`、`TargetId`、`FromUid`、`ToUid`、`TimestampMs`、`ContentType?`、`RawContentType`、`Title`、`Content`。`PlaceHolder` 不发布；`Redacted()` 返回去掉参与者与内容的副本，供日志使用。

会话归属：`fromUid == self ? toUid : fromUid`，因为拉取消息没有 targetId。

## 拉取策略

- `BackfillOnConnect` 默认关闭。开启后对会话列表前 5 个各拉 20 条，每个进程只执行一次。
- `PullOnConnect` 的显式目标在会话列表到达后按对应 `maxSeqId` 拉取。
- 重连不重复拉取历史。

## 重连与状态

- 断线后从 2 秒开始指数退避（2/4/8/16/32），最多 5 次，之后报 `Failed: reconnect attempts exhausted`。
- `LoginRequired`（无效 token、过期、异地登录）与 `Disabled`（服务不可用、命令无效）不重连。
- `DisposeAsync` 取消生命周期 token，重连等待中的循环随之结束。

事件：

| 事件 | 时机 |
|---|---|
| `MessageReceived` | 每次消息（推送或拉取） |
| `UnknownContentType` | 未建模的 contentType |
| `PushUnhandled` | 未解析的推送 |
| `SessionsReceived` | 会话列表，用于批量解析对方资料 |
| `StatusChanged` | `Connecting`/`Registered`/`Ready`/`Reconnecting`/`LoginRequired`/`Disabled`/`Failed`/`Stopped` |
