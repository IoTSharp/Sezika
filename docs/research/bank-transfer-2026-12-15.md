# Banking77 六意图迁移子集

2026-12-15。目的为对照原始 mmBERT 与只训练 Snips 和 AQuA 的 R1、R2 在未用于这两轮更新的银行意图上的少样本学习。旧百万步训练已包含 Banking77 派生任务，不得作为该来源的未见域对照。预训练语料的重合情况未知。

## 来源与使用条件

[PolyAI 的任务数据仓库](https://github.com/PolyAI-LDN/task-specific-datasets/tree/57ec275d8078af65b7731c2a98be812d844a6d6b)固定在提交 `57ec275d8078af65b7731c2a98be812d844a6d6b`。仓库以数据为主体，根目录 [LICENSE](https://github.com/PolyAI-LDN/task-specific-datasets/blob/57ec275d8078af65b7731c2a98be812d844a6d6b/LICENSE) 为 [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)，根目录 README 的 Banking 节给出原始数据统计和引用要求。保留作者、许可、链接和派生说明。该核查限此数据源，未对混合模型权重作许可判定。

作者为 Iñigo Casanueva、Tadas Temčinas、Daniela Gerz、Matthew Henderson 与 Ivan Vulić，论文 [Efficient Intent Detection with Dual Sentence Encoders](https://arxiv.org/abs/2003.04807)，2020。

| 固定原件 | 字节 | SHA-256 |
| --- | ---: | --- |
| LICENSE | 18650 | 7e7170e3cebf88a9f60c7b8421418323c09304da1af4d5e90f4da1dc1c8a2661 |
| README.md | 4735 | 7b9ce9069931cc2de89dce8c7ffb53d07806cf413601ccf133b9af5227b3a373 |
| banking_data/train.csv | 839073 | b06e26ac675513959a63135f11b94ea7786ed02da65db93a5650d8838cbc664b |

## 派生方法

[C# 采集器](../../tools/Sezika.RepositoryTrainer/BankTransfer.cs)仅取原始 train，在任务根的 banking 下保留原件、assets.tsv 和 derivation.tsv。固定 CSV 含 10,003 个数据记录、77 类。CRLF 分隔记录，带引号的消息内有独立 LF。Source.Row 从去除表头后的第一条逻辑记录开始计 1，SourceLineSha256 取不含终止 CRLF、保留引号和内部换行的 UTF-8 记录。Source.Path 相对于 banking 目录。

固定六类为查询卡片送达、激活卡片、取消转账、交易重复扣款、取款机出钞金额错误、无法识别卡片支付。每题提供六个自行改写的英文候选说明。先在全量 77 类中以 NFKC、只保留字母和数字、转大写后的文本计算家族哈希。排除标签冲突家族，其余家族保留首条。分别按家族哈希排序，前 8 组训练、随后 16 组开发，总分母为 48 和 96。每轮每类各一条，按原记录 SHA 和候选 ID 哈希排列位置。原官方测试集未采集。

这是固定六选一、各类等量的英文开发实验，较完整 77 类和线上开放集更容易。近义改写、跨数据集重合和潜在误标仍待复核。比较时须保持题组和更新预算一致，另报候选换位后的语义选择变化。禁止将结果宣传为 Banking77 官方测试集成绩。
