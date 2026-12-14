# 本地工具

`tools/` 放校验、发布与协议分析脚本。脚本从仓库根运行，使用 PowerShell 7；`verify-all`、`publish`、`gen` 按 `$PSScriptRoot` 定位仓库根，因此在别的目录调用也能找到工程。

`tools/` 不进版本库（`.gitignore` 忽略 `/tools/`）：这些工具涉及法律与安全风险，维护者把它们留在本地；这几页记录用法与算法，改了工具就同步改这里。

## 依赖

| 依赖 | 用途 |
|---|---|
| PowerShell 7（`pwsh`） | 三个 `.ps1` 脚本 |
| .NET SDK 10 | 测试、两个 harness、NativeAOT 发布 |
| Visual Studio + MSVC | NativeAOT 发布与链接；`vswhere.exe` 在 Visual Studio Installer 目录里 |
| protoc **libprotoc 32.0** | proto 生成与核对；`PROTOC` 指向它 |
| Node.js | `extract.js`、`compare.js` |

## 工具

| 路径 | 用途 |
|---|---|
| `verify-all.ps1` | 无网络门全量检查 |
| `publish.ps1` | NativeAOT 发布与体积门槛 |
| `endpoint-probe.ps1` | 单个 REST 端点探测 |
| `proto/gen.ps1` | 生成或核对 C# protobuf 模型 |
| `proto/extract.js`、`compare.js` | 从 bundle 提取描述符并与 `.proto` 树对比 |
| `proto/im-protocol-notes.md` | 私信协议笔记：描述符无法表达的行为 |
| `proto/acfunlive-recovered/` | 直播协议树 |
| `proto/android-recovered/` | APK/dex 协议树、布局与消息清单 |
| `har-replay/` | HAR 离线回放（门 G-D） |
| `allocbench/` | 封帧/解帧分配基准 |

## 页面

- [脚本](scripts.md)
- [proto 生成与树](proto.md)
- [HAR 回放](har-replay.md)
- [分配基准](allocbench.md)
