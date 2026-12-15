# 训练执行优化现场验证

日期：2026-12-10，Asia/Shanghai。

本轮目标是用同一训练前驱、同一 A6000、同一来源顺序和同一 FP32 full-encoder/AdamW 合同验证 C# CUDA 执行层优化。现场正式训练的旧 runner、计划、模型、语料、journal 和阶段目录保留。

## 代码候选

候选一在 `CudaFullEncoderTrainer` 中减少 CUDA 层边界同步，并对反向阶段复用最后一层激活。Windows Native AOT 训练器 SHA-256 为 `38F5C7993B10C57854B5F1449E43730DB36078ED77AFEAFD99995A0BDA9BF2FE`。本机 tiny 四项梯度和 AdamW 回归通过，checkpoint 恢复逐位比较 1008 个状态坐标通过，真实 A6000 8192 profile 的最大单步为 74.8771363 秒，checkpoint 为 22.8529923 秒。现行中间候选 8192 profile 的最大单步为 61.6634386 秒，checkpoint 为 7.3025475 秒，因此最终候选没有进入现场。

最终候选的 A6000 profile 回执为 `PASS_real_base_corpus_profile_only`，GPU UUID 为 `999B246C822ACAA5DC4094B8CE470CC6`，显存 owned 峰值为 12,788,040,072 bytes。候选 profile 和准入回执已保存在本机 `C:\Users\mysti\.codex\artifacts\sezika-optimization-20261209\field-readback`。

## 现场短窗对照

现场旧 runner SHA-256 为 `5EDE42DD0AF494A3938AA2990150F17985BDBEA0BA1FBDD697413DF60885D805`。中间候选 `92BAC9E8014599824E1B7A24B933B3A4EEF66F9195A1D19626C6EEE441DE391` 与旧 runner 使用相同的 `1,573,344` 前驱和 32 条输入。两者采样 token、loss、更新数、weights、moments、cursor 和 checkpoint SHA 一致，短窗总计算约 16.8–16.9 秒，checkpoint 保存约 6.72 秒，未观察到吞吐收益。

## 保存频率对照

旧 runner、同一 A6000、同一 `1,581,920` 前驱和相同 256 条记录范围执行了两个独立 canary。

| checkpoint 频率 | 完成范围 | 阶段耗时 | 保存耗时 |
| ---: | ---: | ---: | ---: |
| 256 | 256 updates | 70.0268334 秒 | 6.47 秒、6.75 秒 |
| 32 | 约 162 updates 后触发安全边界 | 159.8112604 秒 | 6.69 秒、7.83 秒、57.68 秒、9.04 秒、9.20 秒、27.88 秒 |

每 32 步保存的 canary 因 `checkpoint_deadline_reserve` 在目标范围结束前安全保存，未发布任何不完整结果。保存频率降低后，训练计算和 checkpoint 写入仍使用原四文件、SHA、AdamW 和 cursor 合同。该对照支持继续评估更大的 checkpoint 间隔。

## 现场状态

最终候选没有接管正式训练。保存频率修改没有直接进入现场，因为 continuation request 和 journal 需要独立的版本化接线。现场已恢复原始 request 和 journal，当前 host PID 为 `29948`，runner PID 为 `28836`，从 `phase-000013/checkpoint-0001582895` 继续，当前请求仍使用现有 `--checkpoint-every 32`。现场回滚任务 XML 保存在远端 `optimization-20261209-final/original-task.xml`，实验输出位于 `optimization-20261209-final`。

性能、质量、校准、AOT 和完整训练完成状态仍分别验收。候选 profile 和短窗对照不能替代完整训练验收。
