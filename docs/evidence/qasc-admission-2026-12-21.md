# QASC 固定版本准入现场回读

日期为 2026-12-21。本文记录 QASC 固定 revision 的实际外部回读和当前下载状态。它不把部分文件回读写成完整题库准入，也不改变任何训练计划。

## 来源身份

- 数据集为 `allenai/qasc`
- 固定 revision 为 `a34ba204eb9a33b919c10cc08f4f1c8dae5ec070`
- 来源地址为 Hugging Face 官方数据集页面
- 数据卡正文实际回读 7,536 字节
- 数据卡 SHA-256 为 `c90ae4776b98cd6fc0a22558784c43b07e1f0b00a090dda99797d6b6efab4a3e`
- 数据卡声明许可证为 CC BY 4.0
- 数据卡分母为 train 8,134、validation 926、test 920
- 固定数据树元数据实际回读 943 字节，SHA-256 为 `69d69968b85dbe110c3d9a0a7b75b27c3f537919656d960e5e02b910050e0af3`

## 实际文件回读

validation 和 test 已通过 C# `source acquire` 和独立 `corpus research-check` 回读。

| 分片 | 字节 | SHA-256 | Parquet footer 行数 | 当前状态 |
| --- | ---: | --- | ---: | --- |
| `validation-00000-of-00001.parquet` | 223,553 | `d1ae34ae13c5fce2c55305372c203c6cdb789728d0d7e5ea2956d55bc33f40ae` | 926 | 已下载并核验 |
| `test-00000-of-00001.parquet` | 158,241 | `495cfbd17abc1720b54785cdce68825104aaf60d7b8bdb2acac62157a31eb517` | 920 | 已下载并核验 |
| `train-00000-of-00001.parquet` | 1,967,904 | `b9a297b5ab55f1605c7682ffbb7042c26d7ecb9ff1e1aa5a820d4e791c8302d1` | 8,134 | 下载未完成 |

独立回读报告显示已下载文件 2 个、381,794 字节、1,846 个 Parquet footer 行。`RowsAreUniqueQuestions=false` 和 `LabelQuality=not_assessed` 保持原样，因为 footer 检查不读取题目字段，也不能证明唯一答案、题干质量或跨 split 去重。

## train 下载失败

train 文件经历了官方解析地址和固定 HF 镜像的有界尝试。

- 官方解析地址多次出现 `TimeoutException`
- 镜像路径出现 `InvalidDataException`
- 失败 ledger 保留在 `.artifacts/qasc-acquire-20261221/receipt-mirror/source-ledger.jsonl`
- validation 和 test 的成功文件没有重复下载
- 当前没有把 train 失败覆盖成成功，也没有使用未核验的缓存文件代替它

## 准入结论

当前状态为 `PARTIAL_SOURCE_FILES_PRESERVE_LEDGER`。许可证正文和两个实际分片已经回读，train 原始文件、逐题答案质量、跨 split family 去重和完整数据准入仍未完成。

本次所有 acquisition 和 research-check 回执均保持 `formal_training_admitted=false`。QASC 没有进入现有 17 源训练调度，也没有用于正式 GPU 训练。继续尝试 train 时必须沿用固定 revision、预期字节、预期 SHA 和现有失败 ledger。
