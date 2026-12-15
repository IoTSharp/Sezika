# Snips 七意图训练来源与派生合同

2026-12-15 · [采集代码](../../tools/Sezika.RepositoryTrainer/OpenIntent.cs) · 仅用于意图选择实验。目标是测试一组明确的新意图是否能在有限标注预算下学会，并检查调整后旧任务的变化。

## 数据与使用条件

采用 Snips 发布的[自然语言理解基准数据仓库](https://github.com/snipsco/nlu-benchmark/tree/b86ac7f1577868c42158d0dec77db50956046696)，固定版本 `b86ac7f1577868c42158d0dec77db50956046696`。这是一份单独发布的数据集。[根说明](https://github.com/snipsco/nlu-benchmark/blob/b86ac7f1577868c42158d0dec77db50956046696/README.md)明确开放数据和管理方，[该基准的说明](https://github.com/snipsco/nlu-benchmark/blob/b86ac7f1577868c42158d0dec77db50956046696/2017-06-custom-intent-engines/README.md)明确众包采集方法、训练文件与训练用途。仓库[许可证](https://github.com/snipsco/nlu-benchmark/blob/b86ac7f1577868c42158d0dec77db50956046696/LICENSE)为 CC0 1.0 Universal。保留这三份原件并遵循上游对发表成果的引用要求。商标、隐私、第三方权利及模型发布单独审查。

上游要求的引用为 Coucke, A., Saade, A., Ball, A., Bluche, T., Caulier, A., Leroy, D., Doumouro, C., Gisselbrecht, T., Caltagirone, F., Lavril, T., Primet, M., & Dureau, J. (2018). [Snips Voice Platform: an embedded Spoken Language Understanding system for private-by-design voice interfaces](https://arxiv.org/abs/1805.10190). Privacy in Machine Learning and Artificial Intelligence workshop, ICML 2018. arXiv:1805.10190.

## 固定原件

所有文件从 [raw.githubusercontent.com 固定版本](https://raw.githubusercontent.com/snipsco/nlu-benchmark/b86ac7f1577868c42158d0dec77db50956046696/README.md)获取。下表各意图文件路径为 `2017-06-custom-intent-engines/{intent}/train_{intent}_full.json`。采集器逐个核对长度和原始 SHA-256，再以新文件写入 `snipsco/`，读回验证后在 `assets.tsv` 记录完整 URL、长度、SHA-256 与许可。每个文件最多 1 MiB，直连发生网络错误时仅对该文件重试一次本地代理，单次最多 25 秒，全程受任务超时与取消约束。

| 原件或意图 | 字节 | SHA-256 |
| --- | ---: | --- |
| LICENSE | 6,555 | `36ffd9dc085d529a7e60e1276d73ae5a030b020313e6c5408593a6ae2af39673` |
| README.md | 2,376 | `1b9d7e36688231152b789a0d1a323d028fc9387e72e7de84abcdc718181f965b` |
| 2017-06-custom-intent-engines/README.md | 5,087 | `62485a4a7bf268983cc100ce5c684d9474328dd5f468e900cfe1527844a0214c` |
| AddToPlaylist | 833,810 | `fee1b4645352e70ed8a40f1f87c3b53fc3bf75f8ebc82252a22b82c107e75b01` |
| BookRestaurant | 980,018 | `7677e82cd6e9a8191f0a4502568c786278c984900b4796d3628e46f1abf73ef4` |
| GetWeather | 743,646 | `86f414b2ad8a993134d85d16e25e5d337beae47cef993c0af2a5f440405c60f6` |
| PlayMusic | 675,343 | `901ddbe9781d1fdb8196e789c543f80df3d29ca6e237da64947905adcc0312e4` |
| RateBook | 506,364 | `bb43e4b74134300d5766f6b420d0357a63402987a225f6dc92c806c9c040ce04` |
| SearchCreativeWork | 292,392 | `87b3432de48c71c205aa5238b41d9e3f2d70bdfcd0bea2427544fb9e4bd5e5bb` |
| SearchScreeningEvent | 364,989 | `5447e9440c02e2fb08c3ae16b9f58a4d1332b4bc77fd34691402b02aa4399765` |

## 派生与解释

1. 仅读七个完整训练文件。不上采样，不混入小训练文件或原始测试文件。原始数组位置从 1 开始，`SourceLineSha256` 对应原始 JSON 对象起止花括号之间含括号的完整字节。每份文件最多 3,000 条，每条最多 128 段。按照 `data[].text` 原顺序无分隔拼接并保留原文，实体标注不进入模型。PlayMusic 含不合法 UTF-8 字节，按对象在 `rows.tsv` 标出并隔离，无猜测转码。
2. 对原文执行 NFKC、固定文化大写、保留字母和数字后算 SHA-256 作为家族 ID。七类共同去重，同一家族多标签则整组排除。按家族哈希前四个十六进制位对 5 取余，余数 0 派生为开发集，其他派生为训练集，`OriginalSplit` 均保留 train。分组内按家族哈希升序每类最多取训练 700、开发 140。账本逐条保存接受、冲突、重复、无效或超额原因。
3. 每题给足七个意图，以原件所属意图作为 one-hot 标签，英文候选描述由本项目编写。按家族和候选 ID 的哈希排列，与正确位置无关。该选择任务与原论文分意图衡量槽位填充的实验口径不同。
4. 该源覆盖英语、单意图、封闭候选。仅凭派生开发集表现无法推断真实客服流量、多轮、多语言、未知意图拒答、实体抽取或概率校准。声称领域迁移前还需核查与 MASSIVE 等旧语料的跨源语义重叠，保留独立测试，按意图报告召回率、宏平均 F1、换序一致性及旧任务的变化。训练上限和开发上限只描述派生策略，实际数量以本次账本为准。
