# Banking77 十二意图迁移对照

2026-12-15。由 [BankTransfer.Panels](../../tools/Sezika.RepositoryTrainer/BankTransfer.cs) 离线重读 [上一轮六类实验](bank-transfer-2026-12-15.md) 的固定原件，测量相近请求、少样本更换和候选换位对结果的影响。原作者 Iñigo Casanueva、Tadas Temčinas、Daniela Gerz、Matthew Henderson、Ivan Vulić，见 [Efficient Intent Detection with Dual Sentence Encoders](https://arxiv.org/abs/2003.04807)，2020。

## 许可和排除范围

[PolyAI 官方数据仓](https://github.com/PolyAI-LDN/task-specific-datasets/tree/57ec275d8078af65b7731c2a98be812d844a6d6b) 固定在提交 `57ec275d8078af65b7731c2a98be812d844a6d6b`。[CC BY 4.0](https://creativecommons.org/licenses/by/4.0/) 声明、README 与原 train.csv 保留在输出 banking 目录，散列与来源见 assets.tsv，逐行决定见 derivation.tsv。原始 10,003 条训练样本的逻辑行编号、内容哈希、家族计算均沿用上一轮。原测试集保持封存。

| 输入 | 固定 SHA-256 |
| --- | --- |
| LICENSE | 7e7170e3cebf88a9f60c7b8421418323c09304da1af4d5e90f4da1dc1c8a2661 |
| README.md | 7b9ce9069931cc2de89dce8c7ffb53d07806cf413601ccf133b9af5227b3a373 |
| banking_data/train.csv | b06e26ac675513959a63135f11b94ea7786ed02da65db93a5650d8838cbc664b |
| 上轮 bank-fixed/rows.jsonl | 2de6b5aca4b1402655e3c92bfe32585420d541b96937771b96605831dd69cbe5 |

全量核验上述原件后，排除上次 144 条记录涉及的全部家族、全源标签冲突家族及重复家族的非首条。家族指文本经 NFKC、保留字母和数字并转大写后计算的 SHA-256。排除能防范完全重复，未排除所有同义复述。不把早先见过 Banking77 的百万步模型当成独立迁移对照。

## 任务及抽样设计

每题在下表十二个英文候选描述中选择一个。选项用人工改写的简短描述区分交易工具与状态。原六类实验中的未识别卡支付类别仍保留，消息家族不重合。

| 交易状态 | 三个候选类别 |
| --- | --- |
| 待处理 | pending_card_payment、pending_cash_withdrawal、pending_transfer |
| 被拒绝 | declined_card_payment、declined_cash_withdrawal、declined_transfer |
| 收费 | card_payment_fee_charged、cash_withdrawal_charge、transfer_fee_charged |
| 无法识别 | card_payment_not_recognised、cash_withdrawal_not_recognised、direct_debit_payment_not_recognised |

按家族为单位，首先使用固定 dev 排名每类预留 8 条，共 96 条。其后依次按种子 17、41、73 对剩余家族散列排序，每次每类选取 8 条。排名输入使用 bank-panel-v1、种子和家族 SHA，以 LF 分隔。四组家族互斥。训练时每次仅从同一份初始权重使用其中一组 96 条，三组共用同样的开发题组，不能把三组连训解释为三次独立微调。种子分别改变样本，无法估计固定样本下优化器随机性的影响。

按种子顺序输出三个 96 条训练块，随后为 96 条开发记录。每块 8 轮，每轮各取 1 条、共 12 条。每题以 bank-order-v1、原记录 SHA 和候选 ID 组成排序哈希，按序重排语义与目标。输出分母 384 条，未采纳行在账本注明原因。开发指标不能推断原 77 类测试、开放集拒答或其他语言的准确率。
