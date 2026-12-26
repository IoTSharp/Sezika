# 训练吞吐优化第一轮证据

记录日期为 2026-12-25。本文只记录本机诊断和源码验证，不代表正在运行的正式训练已经切换到新二进制，也不代表长期质量、校准、Native AOT 或现场验收通过。

## 范围和身份

- 仓库为 `D:\source\Sezika`，分支为 `main`，HEAD 为 `7a511d464a72c2cbad9352c583d8b6b9a0bcdd5f`。
- 工作树原先已经存在并行修改。本轮只编辑 `src/Sezika.Cuda/CudaFullEncoderTrainer.cs`、`src/Sezika.Cuda/PackedEncoder.cs`、`tests/Sezika.Cuda.Diagnostics.Tests/PackedEncoderChecks.cs`、`tests/Sezika.Cuda.Diagnostics.Tests/EncoderPerformanceChecks.cs`、`tests/Sezika.Cuda.Diagnostics.Tests/Program.cs` 和本文件。
- 实际 SDK 为 `.NET SDK 11.0.101`。
- 构建目标为 `net10.0`、Release、`--no-restore`、`--disable-build-servers`、`-m:1`。
- GPU 为 `NVIDIA GeForce RTX 4070 Laptop GPU`，UUID 为 `134BF256A4B04FD4E3073C3D34F79CB4`，Driver API 字段为 `13030`。
- 底座 encoder SHA-256 为 `6168c84d2498cdacdcafee16b71a69b5c1636ad569bfabaf2855f5ce7dabd528`。
- tokenizer SHA-256 为 `197d4cc5406ee12cc50c8b5511f2393cc32d9db321545979ce041c1199178356`。

## 第一项改动，逻辑批级 loss 回读

`PackedEncoder` 原先每个物理组都从 GPU 回读自己的 loss。当前改动为优化实验保留一个 64 项 GPU loss 缓冲区，每个物理组写入独立区间，逻辑批结束后只做一次 D2H 回读。

以下训练语义保持不变。

- 物理组顺序
- FP32 loss 和梯度计算
- 梯度累加顺序
- AdamW 调用时机
- 逻辑 batch 分母
- loss 有限值检查在 AdamW 之前完成
- cursor 和 checkpoint 语义

`PackedLossReadbacks` 作为诊断计数器保留。完整 packed 夹具中，多物理组逻辑 batch 已确认每个 batch 只发生一次 packed loss 回读。

## 第二项实验，同步间隔

曾短暂加入 8 层和 22 层同步候选。完整 8 条合成输入的结果如下。

| 模式 | 层间等待 | 中位耗时 | token/s | 数值检查 |
|---|---:|---:|---:|---|
| packed-4 | 11 | 约 578.8 ms | 2,211.55 | 通过 |
| packed-8 | 5 | 约 577.0 ms | 2,218.42 | 通过 |
| packed-22 | 1 | 约 578.0 ms | 2,214.36 | 通过 |

差异处于当前测试波动内。8 层和 22 层候选已经撤回，生产路径继续固定为每 4 层同步。

## 第三项实验，激活缓存和显存预算

诊断输入为一个 1,024 token 样本和七个 128 token 样本，共 1,920 tokens。每个 arm 使用同一底座、同一初始 head、同一 GPU 和同一逻辑 batch。每个 arm 运行一次预热和三次计时，进行 loss、5 个梯度张量和资源释放检查。

| 额外激活预算 | 短槽行数 | 重算层数 | 中位耗时 | token/s | 峰值自有显存 |
|---:|---:|---:|---:|---:|---:|
| 256 MiB | 0 | 144 | 1381.46 ms | 1389.84 | 5,450,587,524 bytes |
| 256 MiB | 192 | 137 | 1376.86 ms | 1394.48 | 5,459,139,972 bytes |
| 256 MiB | 256 | 144 | 1390.47 ms | 1380.82 | 5,459,139,972 bytes |
| 256 MiB | 320 | 144 | 1388.61 ms | 1382.67 | 5,459,139,972 bytes |
| 512 MiB | 192 | 106 | 1336.24 ms | 1436.86 | 5,727,214,980 bytes |
| 512 MiB | 256 | 113 | 1350.94 ms | 1421.23 | 5,727,214,980 bytes |
| 768 MiB | 256 | 82 | 1302.19 ms | 1474.44 | 5,994,012,036 bytes |

相对 256 MiB、无短槽基线，768 MiB 和 256 行短槽在这个输入上的中位耗时下降约 5.74%。重算层数从 144 降到 82。所有 arm 的 loss 均为 `0.7604221776127815`，5 个梯度检查通过，释放后的 owned bytes、module count 和 release failure count 均符合检查。

这组结果只适用于本机 4070、6,000 MiB 自有预算和上述合成长度。它不能直接覆盖福海 4090、14 GiB 计划或同卡业务负载。

## 已执行入口

```text
dotnet build tests/Sezika.Cuda.Diagnostics.Tests/Sezika.Cuda.Diagnostics.Tests.csproj --no-restore -c Release --disable-build-servers -m:1 -v:minimal
dotnet tests/Sezika.Cuda.Diagnostics.Tests/bin/Release/net10.0/Sezika.Cuda.Diagnostics.Tests.dll --packed-encoder-tiny
dotnet tests/Sezika.Cuda.Diagnostics.Tests/bin/Release/net10.0/Sezika.Cuda.Diagnostics.Tests.dll --packed-encoder
dotnet tests/Sezika.Cuda.Diagnostics.Tests/bin/Release/net10.0/Sezika.Cuda.Diagnostics.Tests.dll --encoder-performance <verified-base-model-root>
dotnet tests/Sezika.Cuda.Diagnostics.Tests/bin/Release/net10.0/Sezika.Cuda.Diagnostics.Tests.dll --activation-cache-performance-tiny <verified-base-model-root>
dotnet tests/Sezika.Cuda.Diagnostics.Tests/bin/Release/net10.0/Sezika.Cuda.Diagnostics.Tests.dll --activation-cache-performance <verified-base-model-root>
```

本轮构建最终为 0 个警告、0 个错误。完整 activation cache sweep 为 166 项检查并通过。性能诊断仍输出 `quality=NOT_RUN updates=0`，它属于计算路径和数值夹具，不是正式训练质量结论。

## 下一步门槛

1. 在目标 4090 上以独立短 profile 验证 512/768 MiB 预算，先核 GPU UUID、同卡业务、空闲显存和最长完整序列。
2. 以相同 checkpoint 做 64 至 256 次真实语料更新，核对 loss、梯度、权重、AdamW 双矩、head clocks、cursor 和跨进程恢复。
3. 若目标卡的峰值和同卡业务余量通过，再为新的独立训练计划绑定实际 `ExtraActivationBytes` 和 `ShortCacheRows`。当前正在运行的计划保持原设置，不热切换。
4. 完成固定开发集、换序一致性、校准和封存测试后，才能给出能力没有退化的结论。
