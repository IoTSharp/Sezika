# MASSIVE 多语言开放集来源

2026-12-15。采集入口为 MultilingualSource.CollectAsync，固定 AmazonScience/massive
1.1 的原始 tar.gz。来源说明提交 f966f21846043aabef9b0f974fa7970027f43738，说明、
许可证和三个 locale 文件均逐字节读回。

## 权利与原件

MASSIVE README 指向 CC BY 4.0。训练资产保留 attribution 要求，原始包 SHA-256 为
4cba5faa11c71437928e17cb1b9b3d8b8e727e7ea363a3a9a8045e19c0491577，包长
40,251,390 字节。包中 1.1/LICENSE SHA-256 为
c2e6ea015269147de02117ebdd91f30ef09831251f5345fa8365273b1db1d435。

选取的原件固定为以下三个 locale，均核对原始文件 SHA。

| locale | 文件 SHA-256 |
| --- | --- |
| en-US | c70f75c6a543a26e249ec383df67733ad9b1066f6c0406c2e04a3f03356e407e |
| es-ES | 310462a79fa181ff83c643a8d356c7b8155fd37a25e80a77ba3ca9b29305c4a5 |
| zh-CN | 992bf0bef3d678f08c27e514739bc851163e8f40f530bfb4d5970a2c24408ace |

## 派生合同

每种语言 512 条 train 和 64 条 development，总计 1,536/192。保留八个已知意图，
四个不同的未选意图映射为 reject，两部分均为 25% 拒答目标。候选描述为固定英文
语义，顺序按稳定哈希排列。MASSIVE 的翻译共享原始 id，采集器为每个 locale 和
id 建立唯一记录身份，并以规范化文本防止重复。样本共含 1,560 个选中 family
（部分源 id 在多个 locale 中出现），且同一 family 不跨 split。测试 partition 全部保留在原件中，
但不进入 rows.jsonl。

派生 rows.jsonl SHA-256 为
9db79b339c19f2f1ad7261a61250e64c5dbb97a9279536e0d2c83395f20b9e70。输出目录为
.artifacts/dual-20261215-01a275de/source/data-final，其中 assets.tsv 和 rows.tsv
保留原件及选择账本。

这组数据用于多语言、开放集和候选换序开发验证。它不能单独证明跨域泛化、事实核验、
物理控制或校准。MASSIVE 是同一语音助手领域的本地化语料，正式测试仍需独立来源和
冻结测试集。
