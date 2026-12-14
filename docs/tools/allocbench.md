# 分配基准

测量两条热路径的托管分配：封帧（`ClientUtils.EncodeFrame`）与解帧（`ClientUtils.Decode`）。

## 用法

```powershell
dotnet run -c Release --project tools/allocbench
```

## 算法

1. 构造一条评论大小的上行消息（48 字符正文加发送者）与对应的包头发送
2. 预热 200 次，排除 JIT 与首次使用成本
3. 迭代 2000 次，用 `GC.GetAllocatedBytesForCurrentThread` 分别统计编码与解码的 bytes/op
4. 解码用 `DownstreamPayload.Parser` 解同一个帧，并核对帧头的 magic 是否为 `0xABCD0001`

## 输出与预算

输出帧大小、编码/解码的 bytes/op 与预算、magic 检查，以及一次解码往返的结果。`allocbench` 只在 magic 不对时返回 1，不检查预算。

| 路径 | 预算 |
|---|---|
| 编码 | 小于 900 B/op |
| 解码 | 小于 1500 B/op |

预算由 `FrameAllocationTests` 断言，`allocbench` 用于查看具体数值并定位回归。

## 工程

`allocbench.csproj` 是 `net10.0` 控制台工程，引用 `..\..\AcFunDanmu\AcFunDanmu.csproj`。
