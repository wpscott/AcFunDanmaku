# AcFunDanmaku
AcFunDanmaku是用 C# 和 .NET 10 编写的AcFun直播弹幕工具。

## AcFunDanmu 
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

## AcFunDanmuConsole
使用AcFunDanmu的控制台AcFun直播弹幕输出工具。
### 使用方式
1. 编译
2. 运行`AcFunDanmuConsole.exe 用户ID（如：69065、23682490或156843）`
3. 查看弹幕
4. 可选：追加第二个参数`im`（如`AcFunDanmuConsole.exe 156843 im`），在弹幕socket之外再并联一个私信socket。访客账号能注册成功，但私信列表为空
5. 发布：运行`tools/publish.ps1`。它会定位MSVC工具链（NativeAOT需要`vswhere.exe`，缺失时脚本会自动补PATH）、删除ILCompiler生成的约38 MB pdb，并检查产物是否满足30 MB的体积门槛。直接`dotnet publish`会留下pdb，产物约47 MB
6. 二维码登陆：运行AcFunDanmuConsole --qr [图片路径]，程序会把登陆二维码保存为PNG（默认qr.png），用AcFun客户端扫码确认后即可登陆真实账号并连接私信socket。访客账号的私信列表为空，只有登陆账号才有信箱。登陆信息会保存到`%LOCALAPPDATA%\AcFunDanmaku\login.json`，下次运行自动复用。默认按会话和发送者分组打印最近消息后退出；加上`--stream`则持续连接、逐条打印新消息
7. 提交前自检：运行`tools/verify-all.ps1`，依次检查Release/Debug编译、测试、proto重新生成一致性、发布体积门槛，任何一项失败都会返回非0。CI执行的就是同一个脚本

# 有问题？
1. 提交Issue
2. 搜索QQ频道“AcFun开源⑨课”

本项目已被[《学园构想家》](https://store.steampowered.com/app/1937500)采用，添加了 AcFun 直播互动功能，让主播在游戏中与观众实时互动。
