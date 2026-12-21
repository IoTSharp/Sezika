# GPU 分块 Attention、矩阵分块与指令复核

2026-12-21。此记录只覆盖本机合成输入和当前生成的 C# PTX。它补充 CPU 在线 Softmax 诊断，不代表正式训练、模型质量或 Tensor Core 已通过。

## 运行身份

| 项目 | 值 |
| --- | --- |
| SDK | .NET SDK 11.0.101 |
| GPU | NVIDIA GeForce RTX 4070 Laptop GPU |
| GPU UUID | `134BF256A4B04FD4E3073C3D34F79CB4` |
| CUDA 驱动字段 | `cuDriverGetVersion=13030` |
| PTX 构建身份 | ILGPU 1.5.3，PTX 7.0，目标 `sm_70` |
| SASS 复核目标 | CUDA 13.2 `ptxas`，`sm_89` |
| 诊断二进制 | `tests/Sezika.Cuda.Diagnostics.Tests/bin/Release/net10.0/Sezika.Cuda.Diagnostics.Tests.dll` |

构建命令使用 `--no-restore -c Release --disable-build-servers -m:1`，目标诊断项目为 0 警告、0 错误。构建 PID 为 45992，CPU 诊断 PID 为 51968，GPU 分块 PID 为 52252，整网 tiny PID 为 37096。Cordonix 对这些进程均报告子树已清理。

## CPU 数值基线

`--online-attention-cpu` 重新通过 9 项。全局尾块、跨段分片、局部窗口、极端分数和归约顺序均有覆盖。FP32 在线候选与 FP64 密集参考的 `C`、`dQ`、`dK`、`dV` 最大绝对差仍在约 `1.1e-7` 内，诊断门槛是 `5e-5`。改变 768 维 Norm 的归约顺序会改变 169 个输出，最大绝对差 `2.98023e-8`，因此不能把并行归约当作逐位等价。

BF16 这一项仍是输入舍入诊断。相对于 FP64 密集参考，最大绝对差为 `C=1.45925e-4`、`dQ=1.19201e-4`、`dK=1.32445e-4`、`dV=1.39047e-4`。它超过 FP32 诊断门槛，当前不能标记为启用的混合精度路径。

## 8192 行 GPU 分块 Attention

命令是

```text
dotnet tests/Sezika.Cuda.Diagnostics.Tests/bin/Release/net10.0/Sezika.Cuda.Diagnostics.Tests.dll --chunk-attention
```

形状为 8,192 行、12 头、每头 64 维，头分块为 1。测试先对每个头运行独立的密集 GPU `P` 和 `dP` 参考，再运行按头分块的候选。结果如下。

| 窗口 | 密集参考前向/反向 | 分块候选前向/反向 | 候选 P+dP | 密集全头 P+dP |
| ---: | ---: | ---: | ---: | ---: |
| 全局 | 1023.377 / 1246.391 ms | 395.254 / 943.814 ms | 512 MiB | 6 GiB |
| 半径 64 | 302.781 / 1262.380 ms | 15.120 / 19.956 ms | 96.75 MiB | 6 GiB |

两种窗口的 `context`、`dQ`、`dK`、`dV` 均为 `max_abs=0`、`relative_l2=0`，这是针对该测试中密集 GPU 参考的结果。候选在释放前的实时自有字节数分别为 738,263,040 和 302,841,856。测试结束后资源所有权检查通过，未留下缓冲区或模块。该测试仍然保留分块 `P` 和 `dP`，还没有实现 FlashAttention 式在线 LSE 融合，也没有用 CPU FP64 直接核对 GPU 算术。

tiny 形状 65×3×18 也通过 19 项。它覆盖头尾分块、全局窗口、半径 64 和半径 7，候选输出的最大绝对差和相对 L2 均为零。

## 矩阵分块、激活复用和低精度

`--encoder-performance-tiny <底座目录>` 在同一 GPU 上运行 7 个合成 token。当前底座、tokenizer、基础内核和实验内核的身份都被入口回读。观察值如下。

| 实验臂 | 耗时 | Loss | 实时自有字节数 | 结果 |
| --- | ---: | ---: | ---: | --- |
| baseline FP32 | 88.8587 ms | 0.5299098965 | 4,911,773,608 | 通过释放和 FP32 对照 |
| packed FP32 | 61.1238 ms | 0.5299098965 | 4,917,524,432 | 通过释放，抽查梯度差在约 `7e-9` 绝对值内 |
| half 输入舍入 | 56.1326 ms | 0.5297123046 | 4,917,524,432 | 仅观察，不通过 FP32 Loss/梯度门槛 |

该 tiny 运行报告 `groups=2`、`replays=44`、`layer_fences=88`。packed 把组数降到 1、重算降到 0、层栅栏降到 11。它是单次合成 tiny 计时，不能外推为正式吞吐。half 臂的 head 梯度相对 L2 为 `0.00292757`，Loss 差为 `0.000197592`，所以没有启用。

## 等效 sm_89 SASS 证据

为避免把 PTX 文本或 `ILGPU.Half` 转换误认为 Tensor Core，保留了当前 `RegisterLinear.ptx` 和 `GlobalScoresTile.ptx` 的清理副本。原生成文件末尾各有一个 NUL，直接送入 `ptxas` 会产生 `Unexpected EOF`。清理只作用于 `.artifacts/attention-sass-20261221` 副本，没有改动源码生成物。

使用 CUDA 13.2 `nvcc -cubin -arch=sm_89` 生成 cubin，再用 `nvdisasm` 逐段回读。

| kernel | cubin SHA-256 | SASS 回读 | 观察到的算术指令 |
| --- | --- | --- | --- |
| `RegisterLinear` | `552243e95d9e4e8b7381be62c293822aad36720e86d8c4138abdc379773dbcfc` | `RegisterLinear.nvdisasm.full.capture` | `FFMA`，未见 `HMMA`、`WMMA`、`IMMA` 或 `MMA` |
| `GlobalScoresTile` | `16b4719d780b794da7e77944943aec164be8d91ac954e2d19e642685dc243fa4` | `GlobalScoresTile.nvdisasm.capture` | `FFMA`，未见 `HMMA`、`WMMA`、`IMMA` 或 `MMA` |

`RegisterLinear` 的等效 SASS 目标为 `sm_89`，完整回读包含 64 个 `FFMA` 匹配。`GlobalScoresTile` 的回读包含 29 个 `FFMA` 匹配。两份回读都没有矩阵乘指令。当前证据支持“这些 C# PTX 在 sm_89 ptxas 下会生成 shared-memory/register FP32 分块”，也支持“该等效 cubin 没有 Tensor Core 指令”。它没有证明 CUDA Driver 在运行时对 `sm_70` PTX JIT 后载入的 SASS，也没有证明其它未反汇编 kernel 或未来架构路径的行为。要关闭实际指令门，还需保存运行时加载产物或用 Nsight 级硬件计数器回读。

官方 PTX 文档要求按架构、fragment 形状、布局、对齐、warp 同步、累加类型和尾块分别验收。WMMA 的 FP16 基线从 `sm_70` 起，BF16 和 TF32 alternate precision 需要 `sm_80`。参考 [NVIDIA PTX ISA](https://docs.nvidia.com/cuda/parallel-thread-execution/index.html)。当前项目没有 `wmma.mma`、`mma.sync` 或 SASS `HMMA` 证据，因此 Tensor Core 门仍为 `NOT_RUN`，混合精度门也保持关闭。

## Native AOT 分离状态

`--independent-training-aot-cpu-tiny` 只运行 AOT 准备检查。它在 `dotnet.exe` 下回读 `dynamic_code_supported=true`、`dynamic_code_compiled=true`、`tpa_is_null=false`，并明确报告 `aot_verified=false`、`actual_gpu_training=false`。这次结果证明了准备入口的拒绝语义，不能算 Native AOT 通过。

当前 AOT、训练吞吐、长期显存和恢复仍分别验收。完整 `PublishAot` 二进制、AOT 下的同一 GPU kernel 集、跨进程断点和长时间质量没有在本轮合并宣称通过。

## 结论和下一门槛

本轮新增的 GPU 证据把 8,192×12×64 分块算子、实际 `sm_89` SASS 和 tiny 激活复用放进了可回读记录。下一步仍需在不改变默认训练的前提下完成以下独立门槛。

1. 为在线 LSE 版本设计独立工作区和反向唯一写入策略，再以 CPU FP64、GPU dense 和尾块用例逐层对照。
2. 为候选 Tensor Core 原型固定架构、fragment、对齐、FP32 累加和尾块回退，并要求 PTX 与 SASS 同时出现矩阵指令。
3. 用 `CudaMemorySnapshot.PeakOwnedBytes`、workspace generation 和释放后所有权计数记录每个激活预算臂。
4. 以未开启 profiling 的墙钟、固定交替样本和多步恢复分别验收吞吐、显存和状态一致性。
5. 对目标 RID 做真正的 Native AOT 发布后再复跑同一入口。AOT 结果不能覆盖 Tensor Core 或长时间训练的 `NOT_RUN`。
