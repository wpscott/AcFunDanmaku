# Proto 生成与协议树

## 生成与核对（proto/gen.ps1）

proto 树按扁平方式编译：每个文件用裸文件名导入兄弟文件。

```powershell
./tools/proto/gen.ps1                 # 生成并覆盖模型
./tools/proto/gen.ps1 -Check          # 与模型对比，有差异返回 1
./tools/proto/gen.ps1 -Only RedPacket.proto
```

算法：

1. 定位 protoc：`PROTOC` 优先，其次 `tools/proto/bin/protoc.exe`，最后 PATH；都没有则报错
2. `protoc --version` 必须等于 `libprotoc 32.0`；否则向 stderr 打印 `Expected libprotoc 32.0, …` 并返回 1
3. 递归收集 `AcFunDanmu/protos` 下所有 `.proto`；扁平复制时重名会丢文件，所以文件名必须唯一，重名直接报错
4. 全部复制到同一临时目录，在 `--proto_path=.` 下执行 `protoc --csharp_out=<另一临时目录> <names>`，一次编译
5. 按命名空间分拣输出：`AcFunDanmu.Im.*` → `Models/im/`，其余 → `Models/`
6. `-Check` 时把生成文件与现有模型逐行比较（统一 CRLF、去掉行尾空白），报告 unchanged、stale（内容不同）、missing（模型不存在）、orphaned（`Models/` 与 `Models/im/` 下存在、但本次没有生成对应文件的模型，不含 `Models/Client`）；有任一差异返回 1
7. 不带 `-Check` 时覆盖写入，并打印 `wrote N model(s) with libprotoc 32.0`

`-Only` 只编译指定文件，其余 proto 仍复制以保证导入可解析；名字不在树中会报错。`-Only` 与 `-Check` 同用时跳过 orphaned 扫描：部分生成无法判断整棵树。

当前 493 个 proto：411 个落在 `Models/im/`，82 个落在 `Models/`。

## 描述符提取与对比

```powershell
node tools/proto/extract.js <bundle.js> -o descriptors.json
node tools/proto/compare.js descriptors.json AcFunDanmu/protos [--root Im] [--only ZtLiveScMessage,...]
```

两个脚本的输出格式成对：`descriptors.json` 只能交给同一版本的 `compare.js`。

`extract.js`：

1. 扫描 bundle 中的 `.addJSON(...)` 调用：SDK 在 `Root` 实例上注册 schema，写成 `root.addJSON(...)` 或 `x.addJSON(...)`
2. 用字符串与注释感知的括号配对切出对象字面量；也支持 `addJSON("file.json", {...})`
3. 在裸 vm 中求值：null 原型的上下文（没有 require、process 与宿主对象），5 秒超时
4. 展开顶层命名空间与 `nested`，扁平化成 `{source, files[], messages[], enums[]}`：每条消息带简单名、全名、来源文件名、字段（名字、编号、类型、label）与 oneof
5. 同名消息全部保留；`-o` 写文件，不带 `-o` 时打印到 stdout

`compare.js`：

- 按消息简单名匹配：proto 树用 `package AcFunDanmu`，bundle 把消息放在 `Kuaishou.*` 下，用全限定名匹配会把几百条消息报成改名
- 字段按编号匹配，编号是线格式里的身份；类型比较前剥掉各自的包根（`AcFunDanmu.` 与 `Kuaishou.`），否则每个消息类型字段都算一处差异
- 报告字段只在一边、类型不同、label 不同、名字不同，以及 oneof 的成员差异（oneof 按字段编号比较）
- `--root` 限定树内子目录（Windows 上大小写不敏感，`Im` 与 `im` 等价），`--only` 只比较指定消息
- 每条消息打印两侧全名与来源文件，结尾给出统计；只报告差异，退出码 0，参数错误返回 2

## 协议树

两个树共 35 个文件。

| 路径 | 内容 |
|---|---|
| `acfunlive-recovered/`（10 个文件） | `im_basic.proto`、`zt_live_*.proto`、`lite/*.recovered.proto`、`lite/SUMMARY.md` |
| `android-recovered/`（25 个文件） | `acfun.live.proto`、`zt_live_protocol_7_11.proto`、`apk_*.proto`、`im_nano_MessageProto.proto`、`classes.dex__raw__*`、`classes.dex__fix__*`、`layout.csv`、`messages.json`、覆盖与差异说明 |

这两棵树记录直播与私信的 protobuf 结构，以及 APK/dex 的提取与修正结果。

`im-protocol-notes.md` 在两棵树之外，记的是描述符无法表达的行为：contentType 的手工分发、命令表与寻址方式、逐帧确认模型、`Im.Basic` 在 `roots.link` 与 `roots.im` 里的差异，以及 Android 端的佐证。
