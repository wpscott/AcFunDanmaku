# 用户信息（UserCardClient / UserDirectory）

私信信封只带 uid，昵称与头像需要额外的用户资料接口。实现位于 `UserCardClient.cs`、`UserDirectory.cs` 与 `UserLookupQueue.cs`。

## 接口

| 环境 | 端点 |
|---|---|
| 网页 | `POST https://www.acfun.cn/rest/pc-direct/user/getUserCardList` |
| App | `POST https://api-new.app.acfun.cn/rest/app/user/getUserCardList` |

两个端点返回相同字段，均以登录 cookie 鉴权（无 cookie 返回 401，`result=-401`）。表单为 `application/x-www-form-urlencoded`：

```
ids=uid1,uid2,...        # 逗号分隔，客户端按 100 个一批
```

响应：

```json
{
  "result": 0,
  "users": [
    {
      "id": 42,
      "name": "…",
      "headUrl": "…",
      "verifiedType": 2,
      "verifiedTypes": [2, 5],
      "signature": "…",
      "followed": 1144,
      "following": 254,
      "contentCount": 44,
      "isFollowedByCurrentUser": true
    }
  ],
  "host-name": "…"
}
```

模型 `UserCard`：`UserId`、`Name`、`HeadUrl`、`VerifiedType`、`Signature`。

## 缓存（UserDirectory）

进程内共享的 uid → 资料表，直播弹幕与私信共用。

| 成员 | 行为 |
|---|---|
| `Remember(uid, name, headUrl="")` | 直播信号直接写入；只给名字时保留已有头像 |
| `ResolveAsync(ids)` | 只请求缺失或过期的 uid，批量调用卡片接口；用信号量串行化，避免并发重复请求 |
| `TryGet` / `Label(uid)` | 命中返回资料/昵称，未命中回退为 uid |
| `RefreshAfter` | 默认 1 小时；过期条目在下次解析时重取，读取仍返回旧值 |
| 过滤 | 只接受本次请求的 uid，服务端多返回的账户不会覆盖已有昵称 |

## 异步补齐（UserLookupQueue）

- `Enqueue(uid)` 只入队，不发请求；已在目录中的 uid 直接忽略。
- `RunAsync` 每 250 毫秒把队列取出一次，批量调用 `ResolveAsync`。
- 控制台用法：会话列表到达时批量解析全部对方；收到未知发送者的消息时入队；`--anonymous` 时不解析。

## 调用顺序

1. 登录获得 `LinkIdentity.Cookies`。
2. 首次进入私信页：会话列表到达 → 收集所有 `target.uid` → 一次批量请求。
3. 之后每条消息的发送者不在目录中 → 入队 → 后台补齐。
4. 直播弹幕消息先写入名字，避免重复请求。
