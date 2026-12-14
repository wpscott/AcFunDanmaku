# 变更记录

## 3.0.0 — 2026-12-14

### 新增

- 私信 socket：注册、会话列表、按目标拉取历史、断线重连与连接状态事件。
- 二维码登录：保存 cookie，下次启动直接复用，并在登录 cookie 刷新后写回。
- 用户资料：按 uid 批量查询昵称与头像，带缓存与后台补齐队列。
- 通知轮询：评论、赞、@、礼物、系统通知与动态赞分类；按分类保存水位，只发布新条目；奖励通知带数量与币种。
- 匿名输出：私信四级匿名；通知按分类单独匿名。
- 本机库：NativeAOT 共享库导出 C ABI，事件以 JSON 队列输出；附带 C++20 示例、CMake 工程与导入库。
- 分配预算测试：封帧与解帧纳入回归门槛。

### 变更

- 目标框架：`AcFunDanmu` 发布 `net10.0` 与 `netstandard2.1` 双目标；控制台使用 `net10.0` 与 NativeAOT。
- 直播链路改为 klink WebSocket；旧的 TCP 握手实现移除。
- 依赖更新：Google.Protobuf 3.35、Microsoft.Extensions.Logging.Abstractions 10、netstandard2.1 下的 System.Text.Json 10。
- 文档重写：库、控制台、本机库、工具与协议说明。

### 修复

- 私信消息的发送者资料在会话列表缺失时仍能补齐。
- 通知分页、数量下降与空响应的处理。
- 本机库在 `next_event` 阻塞时的退出与句柄回收。

### 升级提示

- 控制台需要 .NET 10 SDK；NativeAOT 发布需要 Visual Studio C++ 工具链。
- 直播链路由 TCP 改为 WebSocket，依赖旧握手行为的外部代码需要同步修改。
- 库的公开 API 有增删，升级前请对照本文件与包内 README。
