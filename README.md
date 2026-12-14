# AcFunDanmaku
AcFunDanmaku是用 C# 和 .NET 10 编写的AcFun直播弹幕工具。

## AcFunDanmu

库同时发布`netstandard2.1`与`net10.0`两个目标；控制台使用`net10.0`和NativeAOT。
AcFun直播弹幕解析工具。

在AcFunDanmu文件夹中运行`generate.bat`或`generate.sh csharp`生成C# Protobuf文件。需安装[Google Protocol Buffers](https://github.com/protocolbuffers/protobuf/releases/tag/v25.0)。

测试数据来源于`m.acfun.cn.har`，可以在Chrome或Firefox中导入并查看websockets。

### 使用方式
1. 在Visual Studio中使用**NuGet Package Manager**搜索并添加[AcFunDanmu](https://www.nuget.org/packages/AcFunDanmu)或在控制台/终端中输入`dotnet add package AcFunDanmu`
2. 添加以下代码片段
```
Using AcFunDanmu;
...
var client = new Client();

client.Handler += (你的自定义函数);
client.OnEnd += (你的自定义函数);

client.Start(主播ID);
```
*具体请参考[AcFunDanmuConsole](https://github.com/wpscott/AcFunDanmaku/tree/master/AcFunDanmuConsole)*

### 其他能力
- `ImClient`：私信socket，支持会话列表、按目标用户拉取历史、断线重连和连接状态事件
- `UserCardClient` / `UserDirectory`：批量查询昵称和头像，按会话缓存，找不到的发送者在收到消息时补齐
- `NotifyClient` / `BadgePoller`：按分类轮询评论、赞、@、礼物、系统通知和动态赞，发现新条目后发布事件；香蕉和投桃等奖励通知会带上数量和币种
- `LoginStore`：保存并复用网页登陆得到的cookie

详细协议与数据结构：[私信socket](AcFunDanmu/docs/private-messages.md)、[用户信息](AcFunDanmu/docs/user-cards.md)、[通知与角标](AcFunDanmu/docs/notifications.md)。

## AcFunDanmu.Native
导出 C ABI 的 NativeAOT 共享库，供 C++、OBS 插件等非 .NET 宿主集成；事件以 JSON 队列输出。构建与用法见[说明](AcFunDanmu.Native/README.md)。

## AcFunDanmuConsole
使用AcFunDanmu的控制台AcFun直播弹幕输出工具。
### 使用方式
1. 编译
2. 运行`AcFunDanmuConsole.exe 用户ID（如：69065、23682490或156843）`
3. 查看弹幕
4. 可选：追加第二个参数`im`（如`AcFunDanmuConsole.exe 156843 im`），在弹幕socket之外再并联一个私信socket。访客账号能注册成功，但私信列表为空
5. 二维码登陆：运行`AcFunDanmuConsole --qr [图片路径] [uid]`，程序会把登陆二维码保存为PNG（默认qr.png），扫码确认后连接私信socket。登陆信息保存到`%LOCALAPPDATA%\AcFunDanmaku\login.json`，下次运行自动复用，刷新过的 cookie 会写回该文件，`--logout`删除。默认按会话和发送者分组打印最近消息后退出；`--backfill`额外拉取每个会话的历史；`--stream`保持连接逐条打印；`--anonymous`隐藏私信的全部信息，`--anonymous-level someone|content-only|sender|content`逐级放宽：`someone`只显示“someone sent a message”，`content-only`显示内容，`sender`显示发送者，`content`显示发送者和内容
6. 组合监听：运行`AcFunDanmuConsole --watch <房间号>`，同时运行直播弹幕、私信和通知三个监听器，按Ctrl+C结束。单个监听器失败不影响另外两个；通知监听覆盖评论、赞、@、礼物、系统通知和动态赞等分类；`--anonymous`匿名全部通知分类，`--anonymous-category comment,like,at,gift`只匿名指定分类（也支持`--anonymous=comment,like`），匿名行只描述动作（如“赞了你的作品”“在评论中提到了你”），不显示发送者
7. 发布：运行`dotnet publish`生成NativeAOT产物。仓库不跟踪`tools/`目录，发布与体积检查脚本只在本地保留
8. 提交前自检：`dotnet build ./AcFunDanmaku.slnx -c Release`和`-c Debug`各跑一次，再用`dotnet run --project ./AcFunDanmu.Tests/AcFunDanmu.Tests.csproj -c Release`跑测试。proto重新生成与发布体积门槛由本地`tools/`脚本检查

## 本地工具

工具脚本与协议资料的说明见[本地工具文档](docs/tools/README.md)。

## 发布

版本变更见[变更记录](CHANGELOG.md)，发布步骤见[发布清单](docs/releasing.md)。

# 有问题？
1. 提交Issue
2. 搜索QQ频道“AcFun开源⑨课”

本项目已被[《学园构想家》](https://store.steampowered.com/app/1937500)采用，添加了 AcFun 直播互动功能，让主播在游戏中与观众实时互动。
