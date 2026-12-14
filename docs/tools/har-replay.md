# HAR 回放

离线解码捕获的 WebSocket 帧，验证帧格式、加密与 protobuf 解析，不需要登录。

## 用法

```powershell
dotnet run -c Release --project tools/har-replay [har-path] [security-key-base64] [--requests]
```

- `har-path` 默认 `AcFunDanmu/message.acfun.cn.har`
- `security-key` 是该 HAR 登录响应里的 `ssecurity`（base64）；不给时从 HAR 的登录响应里读取，每份捕获有自己的密钥
- `--requests` 额外打印客户端发出的 `Basic.Register`、`Message.Session`、`Message.PullOld`

## 算法

1. 读取 `log.entries[]._webSocketMessages` 中 `type` 为 `receive`、`opcode` 为 2 的帧（二进制帧按 base64 存放）
2. 按捕获顺序用 `ClientUtils.Decode` 解 `DownstreamPayload`，解不出的帧计数后跳过
3. `Basic.Register` 响应（服务 token 加密）取出 `sessKey`，其后的会话密钥帧用它解密
4. 统计命令次数
5. 对 `Message.PullOld` 返回的消息统计 contentType 直方图
6. 非 0 类型每种取最多两条不同正文，截断到 220 字符，控制字符替换为 `.`；0（纯文本）只计数不取样
7. `--requests` 解码发帧：`Basic.Register` 打印 seq，`Message.Session` 打印 category 与是否带 cookie，`Message.PullOld` 打印 target、min、max、count

## 输出与退出码

打印接收/解码/无法解码的帧数、会话密钥是否存在、命令表、contentType 直方图与正文样本，`--requests` 时再加请求列表。

HAR 不存在、缺少密钥、密钥不是 base64、HAR 没有 `log.entries` 都返回 2；没有任何正文样本返回 1；否则 0。

## 工程

`har-replay.csproj` 是 `net10.0` 控制台工程，引用 `..\..\AcFunDanmu\AcFunDanmu.csproj`。
