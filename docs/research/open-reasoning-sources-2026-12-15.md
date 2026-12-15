# AQuA 五选一推断数据来源与边界

2026-12-15 核对 [Google DeepMind 的 AQuA 原始仓库](https://github.com/google-deepmind/AQuA/tree/26b64ed1f22208c6742f47df547dfd65088ec30d)。这是英文代数应用题，训练任务为从同一题的五个答案中选出上游指定项。作者 Wang Ling、Dani Yogatama、Chris Dyer、Phil Blunsom 的 [ACL 2017 论文](https://arxiv.org/abs/1705.04146) 描述了任务。官方 README 明确说明公开版为众包数据，与论文早期版本有差异。

## 授权和原件

原始版权声明为 Copyright 2017 Google Inc.，仓库 [LICENSE](https://github.com/google-deepmind/AQuA/blob/26b64ed1f22208c6742f47df547dfd65088ec30d/LICENSE) 声明 [Apache License 2.0](https://www.apache.org/licenses/LICENSE-2.0)。按该授权可复制、修改并用于训练。工具在新目录的 `aqua/` 下保留原始声明、作者说明、两个未分词文件和逐行变换账本。若分发，须保留适用版权声明、许可证全文、必要归因并注明派生变更。本文只覆盖这个版本的数据。

固定提交为 `26b64ed1f22208c6742f47df547dfd65088ec30d`。以下原件由 [OpenReasoning.cs](../../tools/Sezika.RepositoryTrainer/OpenReasoning.cs) 通过 HTTPS 获取，先核长度与 SHA-256，再按新文件写入并读回复核。任一不匹配即失败。

| 原件 | 字节 | SHA-256 |
| --- | ---: | --- |
| [LICENSE](https://raw.githubusercontent.com/google-deepmind/AQuA/26b64ed1f22208c6742f47df547dfd65088ec30d/LICENSE) | 552 | `189bff4f09eccdbc1790f7a9085ddd031ddf050f27929608fa4ba8a57e14a7c3` |
| [README.md](https://raw.githubusercontent.com/google-deepmind/AQuA/26b64ed1f22208c6742f47df547dfd65088ec30d/README.md) | 1,812 | `4270cf923e3cdee73e5a9ce049f30b9b13dd7a02c014f9832cc4947168fea1be` |
| [dev.json](https://raw.githubusercontent.com/google-deepmind/AQuA/26b64ed1f22208c6742f47df547dfd65088ec30d/dev.json) | 132,008 | `4a52301d8a49ae0b286f8e697f9c5da1b109b247b825b47b4c6de34312dceec5` |
| [train.json](https://raw.githubusercontent.com/google-deepmind/AQuA/26b64ed1f22208c6742f47df547dfd65088ec30d/train.json) | 47,570,935 | `35b70c7cb1660c34d302bb932dfd3656ce3d05e8c982c797767fec31d7d1e0ba` |

## 派生和验收

- 原件共 97,467 条 train 和 254 条 dev。工具先保留开发集题干模板，再按原顺序扫描训练集。模板取题干中的字母，统一大写，去掉数字、空白和标点，连同数据集名一起计算 SHA-256。同一模板只考虑首次出现的题目。此策略会合并部分不同问题，也无法识别全部同义改写或跨来源污染。未下载 test。
- 保留原五个选项，剥离 `A)` 等位置前缀。字母只作候选 ID，`correct` 映射到对应的一位有效目标向量。题干与候选输入不附答案或 `rationale`。候选缺失、重复、前缀不匹配和无效答案键均排除。原版题目可能含有依赖顺序的“以上皆是”等文本，置换诊断需单独复核其语义。
- 每个 split 在 `derivation.tsv` 逐行记下来源文件、从 1 开始的行号、去掉换行的原行 UTF-8 SHA-256、模板 SHA-256 和处置。训练集最多使用 5,000 条，前缀取样可能产生顺序偏差。开发集保留原划分，仅用于诊断。以实际账本为准，不能将原件行数当作有效训练分母。
- **开发集第 1 题已知错误**。题干给定每小时 900 千米且每千米为 0.6 英里，换算为每分钟 9 英里。五个候选均不吻合，参考解误将除以 60 写成乘以 60。保留原行并隔离，处置为 `reviewed_no_correct_option`。其余题未经逐题审核。开发集结果只能解释为众包参考标签一致率，不能据此认定具备数学推理能力或概率已经校准。
