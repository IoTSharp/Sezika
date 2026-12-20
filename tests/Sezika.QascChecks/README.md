# QASC 原始 JSONL 离线结构检查

这是独立的 C# / .NET 10 诊断项目，不在主解决方案或训练器依赖链中。输入为已有的、另行核准的本地原始 JSONL。它不下载数据、输出题面、导出训练样本、打开 GPU 或修改现有计划。

## 适用范围

[QASC 数据卡](https://huggingface.co/datasets/allenai/qasc/blob/a34ba204eb9a33b919c10cc08f4f1c8dae5ec070/README.md)声明 8,134 条训练题、926 条开发题和 920 条测试题。[历史加载器的字段映射](https://github.com/huggingface/datasets/blob/1.18.3/datasets/qasc/qasc.py)说明原始归档的 JSONL 使用嵌套的 `question.stem`、`question.choices[].label/text`，与后来的扁平化数据表示不同。这里只接受原版嵌套结构，不能传入 Parquet 或将其简单改名。原始归档和 Parquet 各有自己的来源身份和文件摘要。

- 仅题干与八个原始选项文本进入 `ModelInput`。标签 A–H 必须各出现一次。训练与开发题必须有唯一有效的 `answerKey`，按标签查找选项位置，保留原顺序。测试题可以没有答案，此时不构造目标。
- 顶层未建模字段通过类型投影排除，包括 `fact1`、`fact2`、`combinedfact`、`formatted_question` 和解释。对已经混入题干或选项的常见英文答案及解释前缀做保守筛查。规则只用于离线标记，不参与推理，既可能误报，也无法识别所有语义泄漏。
- ID、题干、选项文本按 Unicode NFKC、空白规整和大小写规整检查，题干还去掉末尾基础问号、句号和感叹号。先读 test 和 dev，再读 train。重复 ID 或规范化题干均触发失败。改变选项顺序不能绕过题干查重。文件总行数按上游分母核对，拒绝截短输入。
- 每个文件不超过 16 MiB 和 10,000 行，每行不超过 32 KiB。总时限 60 秒，支持 Ctrl+C 取消，每千行报告计数。只对每种失败原因报告首个行号及累计数，单条按首个触发的问题归类。
- 结构检查不证明答案内容正确，也不覆盖原始归档 SHA、许可、跨来源模板、翻译去重或独立评测集的全部污染风险。每次报告保持 `training_admitted=false`，不会把数据主动加入训练。来源与评测边界见[试题研究](../../docs/research/exam-sources-2026-12-21.md)。
- 可选的 `manifest manifest.json` 命令只审计准入旁车清单。清单必须固定 QASC 上游 40 位修订、来源 URL、允许的许可表达式、原始 JSONL schema、题目家族键、答案字段、模型输入字段、排除字段、train/dev/test 三个相对路径、每个文件的 SHA-256 和原始行数。路径不能越出清单目录，状态必须保持 `candidate`。它不读取或哈希清单中列出的数据文件，也不会把状态改成已准入，因此通过只表示 provenance-only。

## 从仓库根目录执行

```text
dotnet build tests/Sezika.QascChecks/Sezika.QascChecks.csproj --disable-build-servers -m:1 -c Release -v:minimal
dotnet tests/Sezika.QascChecks/bin/Release/net10.0/Sezika.QascChecks.dll tiny
dotnet tests/Sezika.QascChecks/bin/Release/net10.0/Sezika.QascChecks.dll self-test
dotnet tests/Sezika.QascChecks/bin/Release/net10.0/Sezika.QascChecks.dll manifest <manifest.json>
dotnet tests/Sezika.QascChecks/bin/Release/net10.0/Sezika.QascChecks.dll audit <train.jsonl> <dev.jsonl> <test.jsonl>
```

最后一条是未来核验真实文件的命令格式，三个占位符替换为经核准的实际路径。退出码 0 表示本次结构检查或自测通过，1 表示存在题目或分母问题，2 表示参数、读取或容量错误，3 表示取消或超时。合成自测中故意触发的 `split_overlap`、`unexpected_rows` 和 `structural_pass=False` 是拒绝路径的期望输出，以末行自测计数及进程退出码判断结果。

## 2026-12-21 本地验证

Windows x64，.NET SDK 11.0.101，net10.0 / C# 14。Release 构建 0 警告、0 错误。先执行 `tiny`，4 项通过，再执行 `self-test`，包含 manifest 许可、路径和状态拒绝在内共 26 项通过。覆盖无标签测试、重复答案键、重复标签、空选项、归一化后碰撞、测试与训练集泄漏、行数与取消。仅执行自写合成样例。未下载或执行原始 QASC 文件，真实数据结构、文件摘要、答案质量和许可证正文仍待核对。
