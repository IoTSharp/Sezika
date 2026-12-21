# 计算引擎分项验收合同

本文把分块 Attention、矩阵分块、激活复用、低精度和训练运行证据拆成互相独立的验收项。它是研究和测试合同，不代表任何尚未执行的 GPU、长时间训练或 Native AOT 结果已经通过。

## 现有基线

- `docs/evidence/attention-research-2026-12-21.md` 的在线 Softmax 只在 CPU 合成输入上执行。键块宽度至多 16，`C`、`dQ`、`dK`、`dV` 的 FP32 对照最大绝对差约为 `1e-7`，对照上限为 `5e-5`。
- 同一文档中的 BF16 输入舍入诊断得到 `C=1.45925e-4`、`dQ=1.19201e-4`、`dK=1.32445e-4`、`dV=1.39047e-4` 的最大绝对差。它们超过 FP32 对照门槛，因此当前不能把 BF16 路径标作已启用混合精度。
- `docs/evidence/gpu-encoder-performance-2026-12-19.md` 已记录 FP32 寄存器分块、长序列 Attention 和末层激活复用。固定合成输入的合批 FP32 中位耗时为 `574.09 ms`，总长度 `1,280` tokens，计算吞吐为 `2,229.61 tokens/s`，该实验的自有显存峰值为 `5,380,993,156` bytes。
- 同一 GPU 文档中的全投影 FP16 输入只做了舍入后转回 FP32 的诊断。六处梯度相对误差最高 `24.45%`，没有证明原生半精度存储、Tensor Core、BF16、损失缩放或长期收敛。
- 当前静态身份仍固定为 ILGPU `1.5.3`、PTX `7.0`、目标 `sm_70`。`RegisterLinearHalf` 只在装载时执行 `ILGPU.Half` 舍入并以 FP32 累加，现有 PTX 的 `cvt` 不能作为 Tensor Core 使用证据。
- 本轮 GPU 复核在 RTX 4070 Laptop GPU、UUID `134BF256A4B04FD4E3073C3D34F79CB4`、驱动 `13030` 上通过了 8,192×12×64 分块 Attention 的 dense-GPU 对照和释放检查。该门使用 `max_abs <= 2e-5`、`relative_l2 <= 5e-5`，它与 CPU FP64 在线 Attention 的 `5e-5` 最大绝对差门分开记录。详细回执见 [`attention-gpu-validation-2026-12-21.md`](../evidence/attention-gpu-validation-2026-12-21.md)。
- `RegisterLinear` 和 `GlobalScoresTile` 的等效 `sm_89` ptxas/cubin 反汇编已回读 `FFMA`，没有 `HMMA`、`WMMA`、`IMMA` 或 `MMA`。这证明清理后的 C# PTX 副本在该 ptxas 目标下生成 FP32 SASS。它不是 CUDA Driver 在运行时载入的 JIT cubin，Tensor Core 实际运行门仍保持 `NOT_RUN`。
- Windows 原生训练路径目前只有本机构建和 `--help` 入口证据。A6000 profile、恢复训练、吞吐、磁盘收益和资源回收仍为 `NOT_RUN`，详见 `ROADMAP.md` 的 Windows 原生训练段落。

## 分项门槛

### 数值和分块算法

1. CPU 参考固定输入、种子、分数范围、局部窗口和键块宽度。密集参考显式保留 `P` 和 `dP`，候选实现逐块更新行最大值、指数和及未归一化上下文。
2. 对 `C`、`dQ`、`dK`、`dV` 分别核对最大绝对差和非有限值。FP32 诊断上限保持 `5e-5`。每个尾块、空窗口拒绝、局部窗口和跨段边界都要有样例。
3. 归约顺序变化要单独报告。LayerNorm 或梯度归约的逐位差异不能被性能通过覆盖。
4. CPU 通过只表示算法和边界成立。它不表示 GPU kernel、Tensor Core、真实训练或 AOT 已通过。

### GPU 矩阵分块和实际指令

1. 先运行 tiny，再运行完整范围。两次运行固定设备 UUID、驱动版本、Compute Capability、PTX/ABI 清单 SHA、输入张量 SHA 和形状集合。
2. 矩阵测试至少包含非整齐的 `67×71×73` 和 Attention 尾块。输出、输入梯度和权重梯度都与 FP32 参考比较，并记录最大绝对差、相对 L2 和非有限计数。
3. Tensor Core 只有在三类证据同时存在时才可标为候选通过。构建产物包含目标架构和 ABI，反汇编或等效硬件计数器显示实际 `mma`/`wmma`/`wgmma` 指令，端到端前反向在同一输入上达到预先固定的误差和吞吐门槛。只有 `cvt` 指令、PTX 文本或库版本不能证明 Tensor Core 使用。
4. 记录矩阵布局、对齐、累加类型、尾块处理和实际指令计数。不同 GPU 架构的结果分开保存，不能把一个架构的指令证据外推到另一个架构。

### 激活和内存复用

1. 每个实验臂在执行前固定 rows、最长序列、score 容量、层数、隐藏维度、额外缓存预算和重算策略。复用和重算只能改变这些明确变量。
2. 每臂在显式完成 trainer 和 device `Dispose` 后读取 `CudaMemorySnapshot`。必须满足 `OwnedBytes=0`、`OwnedAllocationCount=0`、`LoadedModuleCount=0`、`ReleaseFailureCount=0`，并在释放前记录 `PeakOwnedBytes`。设备全局 free memory 只作背景信息，不作所有权结论。
3. 显存节省必须同时给出工作区布局、重算层数、保留层数和输出/梯度一致性。少分配一次不能单独宣称激活复用正确。
4. 取消、异常、预算不足和多次臂切换后都要再次检查所有权和释放失败计数。任务只删除自己创建的临时目录。

### GPU 吞吐

1. 端到端吞吐采用未开启 profiling 的主机墙钟。profiling 运行会同步 kernel，只能作为另一个阶段的计时。
2. 每个臂先预热，再按交替顺序采样固定次数。报告样本数、median、min、max、tokens/s、物理组数、重算层数、显式层同步数、输入/损失传输字节和设备身份。
3. 计时范围要明确是否包含输入准备、H2D、前反向、损失回读、AdamW、保存和加载。不同范围不得合并为一个吞吐数字。
4. 结果只对相同硬件、同一输入和同一构建有效。合成输入吞吐不能代替真实数据质量或完整阶段速度。

### 恢复和断点

1. 断点至少包含模型/头权重、AdamW 一阶矩、二阶矩、步数、调度器摘要、数据或特征清单身份、执行设备身份和每个文件 SHA-256。写入后由独立进程重新读取四文件合同并回读 SHA。
2. 在相同起点将不间断运行和断点后接续运行推进到同一终点。逐字节或按固定浮点容差比较权重、双矩、步数、调度摘要和最终报告。归约顺序改变时必须另列容差和轨迹差异。
3. 错误的 checkpoint、report、head、数据清单、种子、学习率、驱动或设备身份必须在启动训练 kernel 前拒绝，并证明 kernel launch count 不变。
4. 预取消、步后取消、有限值失败和发布冲突不能留下新的完整输出，也不能损坏上一份已验证断点。恢复合同通过不表示质量或性能通过。

### Native AOT

1. AOT 使用独立的 `win-x64` 或 `linux-x64` 发布目录，并记录实际 SDK、runtime/ILCompiler、RID、构建参数、源清单 SHA、可执行文件 SHA、PTX/ABI 清单 SHA 和启动进程身份。
2. AOT 运行时硬断言 `RuntimeFeature.IsDynamicCodeSupported == false`、`RuntimeFeature.IsDynamicCodeCompiled == false`，并按项目入口检查不存在运行时程序集加载或 ILGPU launcher 依赖。
3. AOT 验收只覆盖加载、静态 Driver 绑定、最小 GPU 运算、断点读回和资源释放。长时间训练吞吐、真实数据质量、Tensor Core 指令和跨进程恢复仍须使用各自的合同单独验收。
4. 每个 RID 和后端分别保存报告。一个 RID 的构建通过不能覆盖另一个 RID 的 `NOT_RUN`、失败或未知结果。

## 推荐的证据字段

| 字段 | 用途 |
| --- | --- |
| `run_id`、UTC 时间、程序和参数 | 绑定一次有界运行 |
| SDK、runtime、编译器、Git SHA | 固定工具身份 |
| GPU UUID、驱动、Compute Capability、总显存 | 固定硬件身份 |
| PTX/ABI/源清单 SHA | 固定 kernel 产物 |
| 输入、权重、tokenizer 或数据清单 SHA | 固定数据身份 |
| shape、块宽、窗口、精度、累加类型、对齐 | 解释数值和指令结果 |
| `PeakOwnedBytes`、所有权计数、释放失败计数 | 解释显存和资源回收 |
| wall-clock 样本、event 时间、tokens/s | 区分端到端与 kernel 计时 |
| loss、梯度误差、输出误差、非有限计数 | 数值门槛回读 |
| checkpoint/report/head SHA、步数、双矩摘要 | 恢复身份和状态一致性 |
| AOT RID、动态代码断言、可执行文件 SHA | AOT 独立验收 |
| `PASS`、`FAIL`、`NOT_RUN`、`UNKNOWN` 及原因 | 防止缺证据被误标为通过 |

## 当前待执行顺序

1. 保持现有 CPU 在线 Attention 诊断和矩阵尾块回归不变。
2. 在单 GPU 上完成同输入的分块 Attention 前反向和显存回读，并保留实际 PTX/指令证据。
3. 在同一输入上比较激活缓存预算和重算臂，先确认输出/梯度再比较吞吐。
4. 对真实训练只做短有界前反向、保存和独立恢复试验。长时间质量和最终阶段另立计划。
5. 最后对目标 RID 做 AOT 发布和入口回归。AOT 结果引用同一运行身份，但不合并其他验收项的状态。

