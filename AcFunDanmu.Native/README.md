# AcFunDanmu.Native

NativeAOT 共享库，导出 C ABI，供 C++、OBS 插件或其它非 .NET 宿主使用。事件以 UTF-8 JSON 文本经队列输出，宿主按需轮询。

## 构建

需要 Visual Studio C++ 工具链（NativeAOT 链接器会用到 `link.exe`）：

```powershell
dotnet publish AcFunDanmu.Native -c Release -r win-x64 -o artifacts/native/win-x64
```

产物为 `AcFunDanmu.Native.dll` 与 `acfundanmu.h`（约 9 MB，自带运行时，无需安装 .NET）。

登录信息复用 `%LOCALAPPDATA%\AcFunDanmaku\login.json`；首次使用先运行 `AcFunDanmuConsole --qr`。

## 示例程序

`examples/native_client.cpp` 使用 C++20，并链接发布目录里的导入库：Windows 用 `AcFunDanmu.Native.lib` 链接 `AcFunDanmu.Native.dll`，Linux 直接链接 `libAcFunDanmu.Native.so`。CMake 会把运行时库复制到可执行文件旁边。

先发布原生库：

```powershell
dotnet publish AcFunDanmu.Native -c Release -r win-x64 -o artifacts/native/win-x64
```

再构建示例：

```powershell
cmake -S AcFunDanmu.Native/examples -B build/example -DACFUNDANMU_NATIVE_DIR=artifacts/native/win-x64
cmake --build build/example --config Release
```

Linux 把 `win-x64` 换成 `linux-x64`，其余相同；CMake 会把 `.so` 放到可执行文件旁并设置 `$ORIGIN`。Windows 需要 Visual Studio 开发者命令行，或直接用 Visual Studio 打开 `AcFunDanmu.Native/examples` 目录。产物是 `build/example/Release/example.exe` 或 `build/example/example`。

也可以直接调用编译器：

```powershell
cl /std:c++20 /EHsc /I artifacts\native\win-x64 AcFunDanmu.Native\examples\native_client.cpp /Fe:example.exe artifacts\native\win-x64\AcFunDanmu.Native.lib
g++ -std=c++20 -I artifacts/native/linux-x64 AcFunDanmu.Native/examples/native_client.cpp -o example artifacts/native/linux-x64/libAcFunDanmu.Native.so -Wl,-rpath,'$ORIGIN'
```

Linux 产物如果带 `lib` 前缀就直接写文件名，否则改成实际的名字。

运行（参数可选：配置 JSON 或 `@文件`）：

```powershell
example.exe @config.json
```

按 Ctrl+C 停止。运行时 `AcFunDanmu.Native.dll`/`.so` 必须和可执行文件同目录，CMake 构建已自动复制。CI 的 `native` job 生成 win-x64/linux-x64 产物，Windows 产物包含 `.lib`。

## 配置

`acfun_client_create` 接受可选的 UTF-8 JSON，传 `NULL` 使用默认值：

| 字段 | 默认 | 说明 |
|---|---|---|
| `roomId` | 0 | 大于 0 时连接该直播间并输出弹幕事件 |
| `privateMessages` | true | 连接私信 socket |
| `notifications` | true | 轮询消息中心分类 |
| `pollSeconds` | 120 | 通知轮询间隔，范围 5–3600 |
| `queueCapacity` | 8192 | 弹幕队列上限，超出丢弃最旧事件 |

## API

| 函数 | 说明 |
|---|---|
| `acfun_client_create(const char*)` | 创建客户端，失败返回 `NULL` |
| `acfun_client_start(client)` | 后台登录并启动监控，立即返回 |
| `acfun_client_next_event(client, char**, int)` | 取一个事件：1 有事件，0 超时或已停止，-1 错误；负超时表示一直等待，0 表示立即返回 |
| `acfun_client_poll(client)` | 立即执行一轮通知检查 |
| `acfun_client_stop(client)` | 停止监控并唤醒读取线程 |
| `acfun_client_string_free(char*)` | 释放事件字符串 |
| `acfun_client_destroy(client)` | 停止并释放句柄，之后所有调用非法 |

```c
#include "acfundanmu.h"

acfun_client* client = acfun_client_create("{\"privateMessages\":true}");
acfun_client_start(client);

char* json = NULL;
while (running) {
    int rc = acfun_client_next_event(client, &json, 500);
    if (rc == 1) { handle(json); acfun_client_string_free(json); }
    else if (rc == 0) continue;
    else break;
}

acfun_client_stop(client);
acfun_client_destroy(client);
```

## 事件

所有事件都带 `seq` 与 `ts`（毫秒）。

| type | 字段 |
|---|---|
| `status` | `state`、`detail`、`errorCode` |
| `im` | `seqId`、`from`、`to`、`timestampMs`、`contentType`、`rawContentType`、`title`、`content`（base64） |
| `notify` | `category`、`total`、`items[]{id,type,time,user,name,resource,resourceType,text}` |
| `danmaku` | `messageType`、`payload`（base64，原始 protobuf） |
| `error` | `message` |

示例：

```json
{"type":"status","seq":3,"ts":1700000000000,"state":"Ready","detail":"N conversation(s)","errorCode":0}
{"type":"notify","seq":1,"ts":1700000000000,"category":"Like","total":100,
 "items":[{"id":1,"type":14,"time":1700000000000,"user":0,
           "name":"someone","resource":1,"resourceType":3,"text":""}]}
```

## 并发约定

- `acfun_client_next_event` 可以阻塞；多个线程可同时调用，队列锁保证每个事件只交给一个调用者，库不保证线程之间的分发顺序。
- 生产者（直播 socket、私信 socket、通知轮询）只入队，不等待宿主，所以慢消费者不会卡住网络读取。
- `danmaku` 队列满时丢弃最旧事件；`im`、`notify`、`status` 队列优先且不丢弃。
- `acfun_client_stop` 唤醒阻塞的读取并停止监控；读取端先取完剩余事件，再返回 0。
- `acfun_client_destroy` 先停止，再等待正在执行的 `next_event` 退出，最后释放句柄。
- 事件字符串由库分配，必须用 `acfun_client_string_free` 释放；宿主不要释放或改写。
