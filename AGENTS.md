# Sezika engineering rules

## Scope and prompt maintenance

- These rules apply to `D:\source\Sezika` and its project-local skills. System, developer, user, and machine-wide `AGENTS.md` instructions take precedence when they conflict.
- When a task uses an OpenAI or Codex product, read the system `.system/openai-docs` skill and the current official documentation before changing model or API guidance. Keep model-specific facts in a dated evidence note instead of hard-coding them into Sezika's runtime rules.
- Keep additions task-specific. Preserve conventions that affect correctness, remove redundant broad wording one change at a time, and compare representative tasks with the same settings. Long-running work must define verification, allow an in-scope recovery path, and report blockers and progress.

- Sezika 是独立的 multilingual, non-autoregressive System 1 decision engine，使用 C# / .NET 10；核心部署目标为 Native AOT。
- 项目不固定 .NET SDK 版本；`global.json` 仅排除预览版 SDK，目标框架仍为 `net10.0`、语言版本仍为 C# 14。每次构建记录实际选用的 SDK 版本与工具身份，已冻结的构建证明和运行合同不随环境变化改写。
- 模型、CPU/GPU 算子及调度必须使用 C#。运行时只允许调用系统/显卡驱动 API，如 CUDA Driver；不允许 C++ bridge、ONNX Runtime、LibTorch、cuBLAS/cuDNN、远端 API 或关键词规则替代本项目推理。
- GPU 采用构建期 ILGPU 将 C# kernels 导出为 PTX/ABI，Native AOT runtime 通过静态 C# Driver 绑定执行。禁止在 AOT 运行时依赖 ILGPU 的 Reflection.Emit、IL 读取或动态 launcher；该路径通过原型前不得写成已支持。
- 项目长期工具、数据准备、训练控制、上传下载、服务器程序及技能实现统一使用 C# / .NET 10；不新增 PS1、Shell、Python、CMD 脚本，也不通过 C# 嵌入、生成或调用脚本绕过。已有脚本按 ROADMAP 分批迁移，原始历史证据不原地改写。
- 训练、离线准备和构建工具允许 JIT/自包含 .NET 10，不强制 Native AOT；PTX 可以构建期生成。推理部署的 AOT 目标保持，ILGPU 升级独立验证，不阻塞工具语言迁移。
- Sezika 核心保持独立，不内置业务动作执行器。
- 代码、模型、tokenizer、数据与校准文件分别管理许可、来源和版本。不得把模型权重嵌入二进制或 NuGet。
- 文档默认中文；README 是项目首页，ROADMAP.md 是唯一阶段计划，CHANGELOG.md 记录已完成历史，docs 保存设计与证据。
- 新能力先记 ROADMAP；草案/代码/数值对齐/真实推理/语言质量/AOT/性能分别表述。禁止伪造模型输出、benchmark 或“已校准”状态。
- probability、distribution concentration 与实际正确率不得混称；拒答和失败必须有明确语义，模型预测不能成为执行授权。
- 使用静态类型、source-generated System.Text.Json、显式类型判别。不得动态加载程序集、运行代码生成，或 blanket suppression 隐藏 trim/AOT 警告。
- 普通类型不重复加产品名前缀；程序集、命名空间和公开命令可以使用 Sezika。
- 为完成当前任务所必需的本地构建、测试、启动和离线准备可主动执行。外部主机或 GPU、租机开机、正式训练、模型或数据下载与写入、发布和部署，仅在当前请求明确授权并通过前置核对后执行。每项操作都要核对来源、许可、模型与数据身份，设置范围、资源和墙钟上限，并记录版本、命令、进程、结果与证据。
- 正式训练、批量教师采集和批量特征计算使用 GPU；CPU 限小规模兼容性、数值参考与故障诊断。GPU 前向、反向训练和实际性能须分别验收，不以已有前向结果宣称训练支持。
- Windows 仅使用 PowerShell 7+，先核对版本。工具发现限 PATH、明确配置与已知路径，禁止广域目录扫描。
- 任何循环、轮询、重试或批处理必须有最大迭代/项目数与墙钟超时、取消及进度；生成循环先核对比较条件并用极小输入试运行。
- 记录任务创建的进程 PID、启动时间、命令行与父链，使用有界等待并回收本任务完整子树；禁止按名称批量杀进程。
- 临时文件仅删除核实过绝对路径与归属的任务对象；保留交付物与用户文件。委派子任务时重复这些边界与清理要求。
- 互联网请求直连失败时以单次调用方式使用 http://127.0.0.1:7890，不更改全局代理。
- 禁止加载、运行、安装或更新 Graphify 及其集成。
