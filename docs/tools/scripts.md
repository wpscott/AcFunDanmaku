# 工具脚本

三个 PowerShell 脚本，从仓库根运行，使用 PowerShell 7；`verify-all`、`publish` 与 `gen` 按 `$PSScriptRoot` 自行定位仓库根。

## verify-all.ps1

无网络门全量检查。每一步记录结果后继续执行，结尾汇总；任一失败返回 1。

参数：`-SkipPublish`、`-SkipProto`。

| 步骤 | Gate | 行为 |
|---|---|---|
| build (Release) | compile | `dotnet build ./AcFunDanmaku.slnx -c Release --nologo -v quiet` |
| build (Debug) | compile | 同上，`-c Debug` |
| tests | G-A, G-E | `dotnet run --project ./AcFunDanmu.Tests/AcFunDanmu.Tests.csproj -c Release`；退出码必须为 0，输出必须含 `Failed: 0`，出现 `Failed: [1-9]` 即失败；回显输出末尾 20 行 |
| proto regeneration | schema | `pwsh -File ./tools/proto/gen.ps1 -Check`，最多两次；输出含 `Expected libprotoc` 时不重试，直接报出 gen.ps1 的原因；失败时回显输出末尾 |
| publish + size gate | G-C | `pwsh -File ./tools/publish.ps1` |

`PROTOC` 未设置时，脚本在 proto 步骤前打印提示，并依次回落到 `tools/proto/bin/protoc.exe` 与 PATH。`-SkipPublish`、`-SkipProto` 跳过的步骤在汇总里记为 `skipped`，不算失败。

结尾输出 `=== summary ===` 表（步骤、gate、结果、耗时），失败时在表下列出每个失败原因；全部通过时打印 `All runnable gates passed. G-B needs a live session; run tools/har-replay for G-D.` 并返回 0。

## publish.ps1

发布 NativeAOT 控制台并执行体积门槛。

参数：`-Output`（默认 `artifacts/publish`，相对仓库根）、`-MaxSizeMB`（默认 30）、`-KeepSymbols`。

1. 把 Visual Studio Installer 目录加入 PATH，保证 NativeAOT 找到 `vswhere.exe`；目录不存在时告警，发布随后会在链接阶段失败
2. 清空输出目录：`dotnet publish -o` 不清理旧文件，脚本却统计目录里的全部文件，上一次的产物会一并计入体积
3. `dotnet publish ./AcFunDanmuConsole/AcFunDanmuConsole.csproj -c Release -o <Output> --nologo`
4. 删除输出中的 `*.pdb`、`*.dbg`
5. 打印文件清单与总大小（字节与 MB）；超过 `MaxSizeMB` 时抛错返回 1

需要 MSVC 工具链。`-KeepSymbols` 保留符号并跳过体积门槛。

## endpoint-probe.ps1

用与不用已保存 cookie 各请求一次端点，输出比较结果。

参数：`-Endpoint`（必填，如 `/rest/pc-direct/user/getUserCardList`）、`-Method GET|POST`、`-Body`、`-HostName`（默认 `www.acfun.cn`）。

- cookie 来自 `%LOCALAPPDATA%\AcFunDanmaku\login.json`；文件缺失或读不出时告警，两次请求都不带 cookie
- 请求头：UA、Referer、Accept、Origin、X-Requested-With；Referer 与 Origin 用 `-HostName` 组装
- POST 使用 `application/x-www-form-urlencoded`，未给 `-Body` 时发空串
- 20 秒超时，`SkipHttpErrorCheck` 保留非 2xx 状态
- 每组字段：`status`（HTTP 状态）、`result`（正文 `result`）、`code`（正文 `code`，没有则取 `error_code`）、`users`（`users`、`userList` 或 `list` 数组的长度，顶层或 `data` 下均可）、`bytes`（正文按 UTF-8 编码后的字节数）
- 请求失败时，`status`、`result`、`code`、`users` 为 `null`，`bytes` 为 0，原因写到 stderr
- 输出一个压缩 JSON：`endpoint`、`method`、`withoutCookies`、`withCookies`
- 响应正文只用于解析，不打印；cookie 头不打印
