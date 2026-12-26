# Changelog

## Unreleased

### 2026 年 12 月 26 日 · 福海自适应训练正式接续

- 新增 `ordered-adaptive-fp32-v1` 模式，原有保序与串行配置继续按旧合同运行。独立监督器增加新模式识别及清单与最长输入校验。
- [福海正式接续](docs/evidence/fuhai-adaptive-resume-2026-12-26.md)通过同卡 8,192-token profile、一步持久盘断点、权重与双矩比对、独立核验和 544 题基线。01:08 启动正式监督器并切换只读进度采集器。旧系列和回退文件保留。
- 业务健康保护触发后，第 623,616 步已安全保存并通过独立核验。权重、双矩和调度摘要与隔离回放一致，01:23 从正式断点恢复并推进第 2 阶段。

### 12 月 26 日 · 按物理组复用激活缓存

- [福海同进程对照](docs/evidence/adaptive-activation-cache-2026-12-25.md)在原第 622,592 步断点后隔离回放 1,024 步。计入逐批输入、业务检查和一次内存盘保存，原配置、768 MiB / 256 行静态和自适应配置分别为 1.440、1.516、1.691 步/秒。三组终点权重与双矩相同，自适应组跨进程恢复通过。
- 只读同题开发评测的来源宏平均交叉熵从 1.4360 变为 1.4635，BoolQ 负例两端均为 0/15。保留正式配置和停训点。诊断入口另补恰好到达窗口终点的本机边界检查。

### 12 月 25 日 · 福海激活缓存与保序合批

- [4090 独立回放](docs/evidence/fuhai-cache-probe-2026-12-25.md)增加 `cache-probe` 诊断入口。从已验的第 622,592 步回放后续 64 批，四轮轮换顺序对照中，768 MiB / 256 行比 256 MiB / 192 行的计算吞吐高 9.64%。逐步损失和完整末态一致，另进程从临时中点恢复通过。正式训练保持停止，未替换训练器。

- 2026-12-21 [福海 RTX 4090 交接](docs/evidence/fuhai-ordered-2026-12-21.md)新增有固定父断点和工程清单约束的保序合批模式，核对同卡 64 步终态、长短输入与开发样本后接续 17 源全量训练。保留 Civil Comments。分来源时长标记为按 token 分摊的估算。
- 2026-12-21 完成[分块注意力等 CPU 对照](docs/evidence/attention-research-2026-12-21.md)与[试题数据源研究](docs/research/exam-sources-2026-12-21.md)。新增隔离 QASC 检查，使用合成样本验证，未改变训练集。
- 2026-12-21 新增[计算引擎分项验收合同](docs/research/compute-engine-validation-contract-2026-12-21.md)和[GPU 分块 Attention 与等效 SASS 复核](docs/evidence/attention-gpu-validation-2026-12-21.md)。本机 RTX 4070 Laptop 完成 8,192×12×64 分块算子和 tiny 矩阵/激活复用检查。等效 `sm_89` cubin 只见 `FFMA`，运行时 Driver JIT 指令、Tensor Core、正式训练和 Native AOT 仍分开保留为未验收门。
- 2026-12-21 新增 [Boolean 正负类别偏差研究合同](docs/research/boolean-bias-plan-2026-12-21.md)，把计算引擎、高质量数据和模型学习能力列为并行主线。`BiasSchedule` 增加保持 BoolQ 总损失质量不变的 `bool-balanced` 逆频率实验臂，并把该臂的样本权重纳入输入顺序哈希。构建和合成检查通过，未进行真实 GPU 质量验收，也未改变默认训练。
- 2026-12-21 `BiasSchedule` 增加只交换 BoolQ 正负槽位的 `position-control` 实验臂，v5 seed 校验扩展到 17、29、41。合成调度检查通过，真实三种子 GPU 对照仍待执行。

- 2026-12-20 [保序合批和数据来源对照](docs/evidence/ordered-gpu-civil-2026-12-20.md)新增 C# 分段梯度累加、诊断回放和 Civil Comments 家族消融。本机 RTX 4070 Laptop 同构建 64 步保序合批加缓存的计算吞吐提高 28.34%，独立恢复后完整状态摘要与基线相同。数据限量和排除对照不改变原始语料与正式计划。

- 2026-12-20 [训练效率与多语种研究](docs/evidence/training-efficiency-2026-12-20.md)新增原顺序短序列激活缓存诊断、恢复入口和 CPU 容量估算。固定 512 条训练前缀的编码与游标摘要和历史原顺序回放一致。默认训练合同保持不变。

- 2026-12-19 [福海 v5 原顺序 FP32 切换](docs/evidence/gpu-serial-fuhai-2026-12-19.md)新增独立执行身份、受限断点承接与可配置的只读采集。现场完成 8,192-token 压测和同断点 64 步对照，权重与双矩摘要匹配。第 78,691 步独立恢复全量任务，首次定期保存已复核。未切换在线推理模型。

- 2026-12-19 [17 源真实批次与恢复验证](docs/evidence/gpu-v5-replay-2026-12-19.md)增加独立的 FP32 逐条与合批回放、完整 AdamW 状态校验、长序列分头计算与嵌入双矩暂存。两个候选均在本机完成 32 → 64 步独立恢复，只有逐条版与原路径的最终状态摘要相同。8,192-token 整网探针通过。福海原训练器保持不变。

- 2026-12-19 [GPU 前向与反向性能对照](docs/evidence/gpu-encoder-performance-2026-12-19.md)增加 10 个独立构建的 C# CUDA 实验内核、近似长度样本并行、按显存预算复用激活和分组同步。22 层底座在固定合成批次上 FP32 耗时下降 69.32%。FP16 输入舍入未通过 FP32 数值对照。默认训练入口和 v5 原 PTX 清单保持不变。

- 2026-12-19 [福海 v5 的两个常驻阶段与实时进度页](docs/evidence/general17-v5-board-2026-12-19.md)已验收。增加独立只读采集、进度和损失曲线、设备与业务采样、按断点绑定的开发评测及停滞提示。兼容 18080 原路径与根路径。未改运行中的训练代码或生产模型。

- 2026-12-18 [福海 17 源 v5 全量训练](docs/evidence/general17-v5-2026-12-18.md)已启动。按 8 条逻辑批次训练，SNLI 六排列归一化，三头独立更新。保存与恢复分开核对原始行、展开输入、头计数、优化器步数和物理游标。加入独立单断点校验和隔离开发集六排列混淆统计。完成同卡 8,192 tokens 压测、0 → 32 → 64 步训练与常驻接续。未更换生产模型。

- 2026-12-18 完成固定训练样本的[题序与候选顺序交叉实验](docs/evidence/bias-v5-factors-2026-12-18.md)，增加来源梯度抽查和 GPU 梯度丢弃回归。完成 [six29 六源整轮性能测试](docs/evidence/bias-v5-performance-2026-12-18.md)，核对各段断点、训练暴露量、吞吐和独立恢复。默认模型和部署不变。

- 2026-12-18 新增 SNLI 标签与候选位置统计、跨排列几何共识混淆矩阵、双种子调度、标签轮转和焦点损失。完成四种配方各两个种子的 64 步 GPU 训练、独立读回及同题核验。保留默认训练和推理配置。[双种子对照](docs/evidence/bias-v5-labels-2026-12-18.md)

- 2026-12-17 新增按训练正确标签控制的六排列一致性约束，验证开关两侧的梯度、完成 681 次 GPU 更新并独立恢复。新增 64 个开发家族和三分支逐题对照，区分稳定正确、稳定错误与不稳定预测。[实验与独立读回](docs/evidence/bias-v5-gated-2026-12-17.md)

- 2026-12-16 增加按语义 ID 对齐的六排列一致性损失、GPU 梯度检查、配对审计与两个终点的概率重放。完成第 1,536 至 2,217 步对照，六次全对和六次同错均有增加，未改默认推理。[一致性训练证据](docs/evidence/bias-v5-consistency-2026-12-16.md)

- 2026-12-16 完成 SNLI 六排列归一化训练、额外 64 个开发家族提取、分位置和答案一致性统计及跨进程恢复审计。固定位置偏差缓解，BoolQ 负例召回下降，保留原默认设置。[对照报告](docs/evidence/bias-v5-position-2026-12-16.md)

- 2026-12-16 六源 v5 完成 17,730 条、2,217 次更新，增加阶段恢复、六断点审计、Boolean 独立学习率、评论和语义训练对消融、GPU 分组同步实测和 SNLI 全排列诊断。终点 SNLI 384 次前向均选第三位，未通过质量验收。[训练与对照证据](docs/evidence/bias-v5-epoch-2026-12-16.md)

- 2026-12-16 增加 GPU 混合梯度、按任务独立更新的 AdamW、六来源 v5 配方与逐题评测。在本机 GPU 完成三段实训、独立恢复和同题诊断。第 128 步仍存在显著的真假判断偏移。[结果和限制](docs/evidence/bias-v5-2026-12-16.md)

- 2026-12-15 17 源 v4 增加 Boolean 加权、Choice 按 ID 换序、完整 Unicode 扫描、跨划分状态排除、独立断点验证、跨阶段轮换和健康探测。福海已完成第 4,096 步实训、独立开发评测和自动接续。[运行证据](docs/evidence/general17-v4-2026-12-15.md)

- 2026-12-15 新增 17 源 v3 首轮交错、分源学习率与计时、Unicode 输入预检及新进程恢复。福海完成全量计划首段 256 步和两个断点的独立开发评测。[首段与预算](docs/evidence/general17-launch-2026-12-15.md)

- 2026-12-15 完成福海 RTX 4090 上两组 384 步候选遮挡训练。R7/R8 使用不同种子，补充日语和德语开发集并完成三语、跨业务和候选换序读回。新增独立模型清单的 sequence encoding 身份传递和 CPU/GPU 特征导出校验。详见 [R7/R8 证据](docs/evidence/hybrid-multilingual-2026-12-15.md)。

- 2026-12-15 修正 Unicode 状态在分词前被 JSON ASCII 转义的问题，新增显式 PreserveUnicode 序列合同、开放集指标和语言迁移只读验证。正大与福海各完成一组 384 步 Unicode GPU 训练，结果与限制见 [双 GPU 证据](docs/evidence/unicode-open-set-2026-12-15.md)。

- 2026-12-15 增加三组互斥支持集与冻结编码器余弦原型对照，在正大完成[十二类意图迁移实测](docs/evidence/bank-panels-2026-12-15.md)。

- 2026-12-15 增加 Banking77 派生任务、离线原件读回及新头与原头五组 GPU 迁移诊断。[英文六意图结果](docs/evidence/banking-transfer-2026-12-15.md)

- 2026-12-15 新增 C# Snips 与 AQuA 采集器、Windows SFTP 校验传输、GPU 等权梯度累积和候选顺序增强。正大 A6000 已完成两组各 256 次更新与三次独立开发评测。[双任务实测及局限](docs/evidence/open-mix-2026-12-15.md)

- 2026-12-14 增加中间断点开发集诊断、独立训练器的可选比例调度和阶段分项计时，减少 C# CUDA 反向重算。合成数据及本机小型 GPU 检查通过。两台现场卡的吞吐和跨域质量仍未验证。详见[决策底座审计](docs/research/decision-foundation-audit-2026-12-14.md)。

- 2026-12-08 增加正大 Windows 原生训练路径：RepositoryTrainer 与 Sezika.Tooling 可发布为 win-x64 Native AOT，TrainingMonitor 增加 Windows native worker、Windows 全量接续模式和 Windows CPU/RAM/GPU 看板采样；训练路径不调用 WSL2、Docker、systemd 或 /proc。当前只完成本机构建与 tiny worker 回归，正大 A6000 profile、恢复训练、独立读回和性能仍为 NOT_RUN。见[Windows 原生构建证据](docs/evidence/windows-native-training-2026-12-08.md)。

- 2026-11-28 福海全量训练支持按来源保存和恢复语料游标，修复 Linux 启动线程退出导致的训练中断。服务端调度器已实测独立校验断点并自动续跑。只读看板新增资源、训练步数和 Loss 时间轴，以及训练时长和剩余时间估算。全量训练和最终模型加载验收仍在进行。

- 2026-10-15按用户要求收口当前工具迁移批次：fe65e1f的T2上传预检重构通过Windows10应用/35检查；23d00cc补当前Native AOT Windows11应用/102检查，保留原审计UNKNOWN及独立PID复用补证。项目不锁SDK；18份调用文档、8份技能和工具README已切C#。Ubuntu重启后当前Linux材料缺失、native9/crossOS等未验及102门/caller/466检查器列ROADMAP；本批普通源码推送后暂停定时接续，全迁移未完成，服务器/训练/教师/发布仍NOT_RUN。见[SSH验收](docs/evidence/tooling-batch-close-2026-10-15/ssh-upload-preflight.md)和[Windows补验](docs/evidence/tooling-batch-close-2026-10-15/windows-supplement.md)。

- 2026-10-15分项交付C#工具迁移：T3有界GPU观察（两平台AOT20与native echo1，合成观测）、完整归档安装（两平台AOT10与真实installed native help）；T1b完整Windows Job快照重读（9项synthetic边界、实际lifecycle8/execution19）；T5 ToolACE数组family修复及双平台native20/internal1；T6 Linux真实Numeric26/884736元素的port-derived独立证据收口。原FAIL/UNKNOWN和Laya1/46边界保持，全量T7/T8-code仍待后续，未训练/租机/发布模型或数据。见[观察](docs/evidence/tooling-gpu-observation-2026-10-15.md)、[安装](docs/evidence/tooling-bundle-installation-2026-10-15.md)、[Windows修复](docs/evidence/tooling-windows-job-snapshot-2026-10-15.md)、[语料](docs/evidence/tooling-corpus-coverage-2026-10-15.md)、[Linux数值](docs/evidence/tooling-linux-real-numeric26-2026-10-15.md)。

- 2026-10-14补齐T1a原生回执降级保护与T7准确调用者/行SHA独立裁定，分别通过Windows/Ubuntu Native AOT各17项和16项，并独立提交。历史元数据保持原语义，裁定不能替代迁移能力门或完整调用范围；本次没有改写原失败或宣称全量迁移完成。见[审计保护](docs/evidence/tooling-audit-guard-2026-10-14.md)、[逐行裁定](docs/evidence/tooling-retirement-lines-2026-10-14.md)。

- 2026-10-13启动长期工具 C# / .NET 10 迁移；训练/构建工具不强制 AOT，PTX 继续构建期生成。新增 Sezika.Tooling 的进程回执只读核查与完整 SHA TAR 解包，Windows/Ubuntu WSL 各32项检查通过，Windows AOT 两命令实测通过；旧执行器、SSH及完整上传/训练链待按ROADMAP迁移。见[首批证据](docs/evidence/tooling-csharp-migration-2026-10-13.md)。

- 2026-10-13精简项目首页与路线图，明确全量训练暂停、剩余GPU训练预算约3,800–4,100元及未验收范围；补充维护者微信赞助与IoTSharp企业微信群入口，保留历史任务快照和估算依据。

- 2026-10-13完成全量训练离线优化实现：修复百万步更新/恢复上限，增加有界常驻与安全停止、checkpoint绑定分片游标及EOF先验、FP32分块矩阵、工作区复用和汇总AdamW有限值检查；显式迁移旧完整optimizer而不改旧四文件。Release构建、247项跨JIT/AOT/Linux调度检查、50项tiny GPU检查、全图差分及迁移/取消/逐位恢复通过。新Linux候选与原v5 guardian固定SHA；真实11397断点、租用GPU长序列和吞吐尚未运行，训练及sezika-2保持暂停。见[证据](docs/evidence/training-optimization-2026-10-13.md)。

- 2026-10-12增加私有全量语料仓库交付：413文件约2.62GB已正常推送至固定提交，原407语料文件保持SHA，另补训练器必需的严格长度报告和冻结输入合同；独立完整413文件大小/SHA读回及福海实际仓库拉取413文件验证通过，临时认证清理完成。新增精确派生入口拉取/全文件校验脚本，发布器支持仅提交、路径分批与CRLF保真。增加RTX4090/CC8.9/至少30GiB候选C#准入与8192形状、设备/profile SHA旁车，68项离线调度检查及零警告构建通过；福海closed/GSP0规避后GPU仍故障，真实新设备训练和质量NOT_RUN。见[证据](docs/evidence/full-corpus-repository-delivery-2026-10-12.md)。

- 2026-10-12完成全量训练离线交付：工具源码 d925f1c5 已推送；默认拒绝来源政策、可恢复 strict8192 全量扫描、三类排除账本、不可变派生语料、父来源与 notices 固定身份通过。17 个准入来源保留 train 14,592,720 / development 1,619,168，45 条超长显式排除；4,243 分段/353 EOF 及供应 family 隔离通过，独立账本与元数据审计通过。核心284、策略24、恢复21、调度/来源包46、交付19项及准确 Linux 包 WSL 检查通过；877 个运输文件/4,039,014,600bytes 全 SHA 通过，LocalDeliveryReady=true、离线 Pending 空。新实例、同计划 GPU profile/预算和实际远端准入仍待执行，TrainingReady=false；完整 GPU 训练、金标质量、校准和新权重性能未验收。规范记录数不等于独立题数；语义泄漏和来源监督权重仍待质量评估。见[准备证据](docs/evidence/full-training-preparation-2026-10-12.md)。

- 2026-10-12完成当前可适配来源的私有规范语料与完整训练消费准备：18 来源合成 353 分片、16,261,504 条排除后记录，train 14,637,199 / development 1,624,305，全量 C# 结构读取与声明家族隔离通过。新增离线 Parquet 解码、可恢复分片、去重冲突账本、来源/标签语义、完整 epoch 调度、64 位阶段游标与 optimizer checkpoint 及私有来源包；教师题库扩为 16,347 题，沿用既有配置完成 48 题试采集，开发题保持验证用途。未执行完整 GPU 训练/新质量评测、租机或提交推送；其余来源、全量长度、超长、来源权重、语义泄漏与吞吐仍待验，原始数据及失败证据保留。见[准备证据](docs/evidence/corpus-preparation-2026-10-12.md)。

- 2026-10-11新增显式48步新包 `predict-package` 与旧冻结模型 `evaluate-baseline` 消费入口，复用C#静态CUDA推理且不改原encoder SHA/5090训练合同；135张量/有限值/head/tokenizer与Windows Native AOT真实三题型推理通过。固定256来源标签原题+192换序每模型448、共896前向完成，新119/256、旧126/256，没有准确率提升；新Boolean负类召回0/24、Choice换序改变148/192，正式质量/校准/封存/Score gold和正式发行/性能继续未接受。全部失败/拒答检查与逐题私有回执保留，native资源和任务专属Parquet依赖已回收；未训练、租机、源码提交推送或历史改写。见[新包加载与同条件比较](docs/evidence/new-package-load-comparison-2026-10-11.md)。

- 2026-10-11完成用户明确授权的IoTSharp公开master历史清理：单次精确lease推送 `9c522c4e227c52c86f493a90595a894a41e1935a`，独立匿名完整模型与fresh bare可达历史验收PASS；55个owned文件+1个保留英文README共6,174,855,372bytes全SHA一致，tree `d7743fde522c22352aee1048b29f303924f6b5b1` 与c68049相同、diff0。旧dfef170和c68049均不在该分支可达历史，validation.json路径无可达记录，原安全介绍历史保留。私有模型/数据仓库与大型LFS字节未改；无需GPU或新租期。平台旧对象/缓存物理删除为NOT_VERIFIED，平台清理未授权、未执行；正式质量、校准、新权重AOT/性能仍NOT_ACCEPTED。详见[历史清理证据](docs/evidence/repository-training-history-cleanup-2026-10-11.md)。

- 2026-10-11汇总脱敏阶段快照（保留历史，已由上条授权清理状态取代）：在本机补齐私有模型e2e5bc9的18底座+33run文件新认证完整读回、私有数据d195158的275原始+8派生文件全SHA及optimizer实际恢复；IoTSharp Sezika-Decision-Base v0.1-preview当时汇总模型提交 `c68049c735c24da5f1c611c2b229619bb4b391ac` 已正常Git/LFS推送，沿用原fresh anonymous checkout及其独立LFS缓存、无私有缓存复用，新提交55个owned文件+1个保留英文README共6,174,855,372bytes全SHA通过，当时汇总模型发布与匿名全SHA验收PASS。当时tree的验证报告按Split/Type/Rotated汇总，逐题标识、候选、教师概率及预测ID已移除；模型、optimizer与原训练清单SHA保持。旧公开提交 `dfef170bc9e26dff7e4317fc08686d0abd013438` 的55+1文件/6,174,921,683bytes运输/fullSHA PASS保留历史，其详细验证标签当时仍在公开Git历史内；当时尚未授权历史改写或平台清理，整体历史隐私收尾未完成。数据仓库保持private，当时tree的脱敏结论不覆盖Git历史；正式质量、校准、新权重AOT/性能保持NOT_ACCEPTED。原匿名v3展开失败及归档的0bytes旧index.lock保留，v5在确认旧任务已退出后通过标准Git恢复。见[本机接续证据](docs/evidence/repository-training-local-mirror-2026-10-11.md)。以下服务器租期结束PARTIAL及FAIL保留历史。

- 2026-10-11公开介绍发布快照：以Sezika-Decision-Base为IoTSharp公开模型正式名称，单次发布带“权重待验收”状态的中文模型介绍；组织README提交2a410d6，认证与匿名完整7585bytes/SHA读回通过，仅包含介绍。maikebing为私有内部预发布，数据集保持私有；当时组织模型权重尚未发布。

- 2026-10-11服务器租期结束快照：完成RTX5090上的48步C#完整encoder/head微调及196次独立GPU前向验证；从服务器正常Git/LFS回推私有数据d195158与个人私有预发布模型e2e5bc9，超限optimizer以三块运输并绑定原完整SHA。已固定maikebing私有预发布、IoTSharp公开发布及正式名Sezika-Decision-Base/v0.1-preview，并保存382文件的小证据与原失败。个人认证完整读回480秒超时；组织权重发布、匿名完整读回及正式质量/校准/新权重AOT/性能尚未通过。见[实机证据](docs/evidence/repository-training-real-2026-10-11.md)。下一条是此前工程准备快照。

- 2026-10-11新增自有数据/模型仓库训练技能、完整encoder/head的C# GPU反向20个PTX、FP32 AdamW、完整checkpoint恢复、仓库训练/独立读档CLI和有界Git/LFS回推流程；tiny梯度/恢复、Linux工具和本地发布模拟通过，首源21913实验题长度准入完成。真实mmBERT完整微调、RTX5090新实例profile、正式质量/校准与新权重AOT/性能仍待验；本轮无正式训练或真实回推。见[交接](docs/training-repository-handoff-2026-10-11.md)及[实证](docs/evidence/repository-training-engineering-2026-10-11.md)。

- 2026-10-11完成模力方舟maikebing个人实验模型标准Git LFS上传、平台注册与固定提交发布；原18文件/1,245,737,297 bytes、两个大对象完整匿名SHA及19 Git路径通过。中英首页更新可下载镜像；gai回调、备用运输tiny失败及旧组织权限错误保留。见[完整实证](docs/evidence/moark-personal-publication-complete-2026-10-11.md)。


- 2026-10-11接续用户授权的模力方舟maikebing个人公开模型库发布（模型库于10月10日创建），完整encoder的BOS196分片合并及真实HEAD200长度检查通过。平台登记和公开镜像仍未通过，保留callback空路径、单次正确路径请求超时及8次只读missing-lfs记录；中英README更新个人库链接和准确边界，Windows个人凭据安全保存。见[实际证据](docs/evidence/moark-maikebing-model-publishing-2026-10-11.md)。

- 将完整租用GPU准备、唯一训练、优先下载和独立验收整理为仓库技能，官方格式及独立行为审查通过。2026-10-10完成Hugging Face IoTSharp组织18文件/1,245,737,297 bytes实验模型发布，revision a46028dfebd539bd04a1c567fbb24c26a649a50a；匿名文件集合/大小/SHA及大文件真实内容检查全部通过，中英README更新下载链接。新HF令牌按用户要求存Windows凭据管理器并读回；历史失败和恢复如实保留。已创建模力方舟IoTSharp公开模型库，新MoArk令牌及gai双凭据接入Windows凭据管理器；普通LFS企业权限限制和gai初始化HTTP500阻断权重上传，镜像未完成，见[回执](docs/evidence/moark-model-publishing-2026-10-10.md)；正式质量、新head AOT/校准/性能仍另验。见[技能验收](docs/evidence/rental-training-skill-2026-10-09.md)、[发布回执](docs/evidence/model-publishing-2026-10-09.md)和[凭据说明](docs/model-credential-storage.md)。

- 完成租用RTX5090唯一固定24576updates/strict8192/冻结encoder实验、新进程231 forwards独立验证和原32回归；完整模型于2026-10-09北京时间21:17:08下载并核SHA，早于23:22目标，独立证据核验10/10 PASS。增加参数化迁移/训练/优先下载入口，保留首次准入失败并修复结果路径与reader行序；教师一致性不构成正式质量，Score无新监督，新head AOT/校准/性能仍另验。见[证据](docs/evidence/rental-training-2026-10-09.md)。

- 增加显式8192输入profile、v4实验报告encoder绑定及Linux稳定statx文件归属修复；215/215长度、H4数值与真实完整8192 GPU前向通过。唯一固定24576updates训练完成，保存head/checkpoint/report；独立验证遇Xid119/154 GPU Reset Required失败，原32回归未运行，用户已批准软件恢复及必要主机重启；软件恢复失败后请求一次reboot，11:24:57 UTC已确认主机完成重启及SSH恢复，但显卡仍No devices/GSP初始化失败，保存物六项SHA保持。训练不会重跑，正式质量/AOT/性能仍另验，见[证据与恢复范围](docs/evidence/token-limit-8192-2026-10-09.md)。

- 增加修题后215题显式v3合同、完整256派生账本及40审核/14修题原字节绑定、实际访问/分母报告与完整strict1024失败分母；v1/v2兼容、24项合同参考与Linux自包含构建通过。全215长度检查214通过/1题1037tokens超限，GPU训练尚未启动；见[工程及准入证据](docs/evidence/repaired-training-engineering-2026-10-09.md)。

- 福海真实 GPU 实验完成：冻结真实 mmBERT encoder，24 条实际教师标签训练三行 head 72 次更新，保存新权重/checkpoint并在独立进程重载、重算完整32特征/24与8 CE/8题推理；结果与磁盘参数一致。训练 CE下降，开发 CE略升、教师一致2/8；正式质量仍未通过，见[闭环证据](docs/evidence/real-gpu-head-experiment-2026-10-08.md)。
- 增加只读 GPU 决策头完整 CE evaluator：全分母、GPU 参数读回身份、独立清理及三个实卡数值/取消检查通过，最大误差 8.324e-8；没有在 evaluator 中执行 SGD，见[证据](docs/evidence/gpu-head-evaluator-2026-10-08.md)。
- 增加独立typed诊断runtime和CUDA pipeline：显式SZDH1身份与非null pipeline，共用无训练身份的执行session及真正GPU三行forward，正式入口保留契约。两项目零警告/错误、CPUtiny5/full41、核心247（tokenizer oracle明确skip）、实卡诊断19及正式CUDA16项通过；11源/5DLL/37条记录身份、7专属fixture根核验完成，见[证据](docs/evidence/diagnostic-runtime-2026-10-08.md)。编译后临时资源检查失败及后续精确清理保留，真实H768画像、深层driver fault、AOT和质量另验。
- 增加独立SZDH1未训练诊断head格式、固定域初始化与专用typed loader：零更新、loss未测、canonical descriptor及逐F32位模式再生验证，默认训练head/checkpoint解析实际拒绝。一次构建零警告/错误、tiny1/full8共27变体和旧publisher8项回归通过；三DLL/21条记录身份终核通过，见[证据](docs/evidence/diagnostic-head-asset-2026-10-08.md)。尚未接入runtime/CLI/GPU，也不是训练、质量或AOT验收。
- 加固独立head资产原子保存：owner在CreateNew前准备、实际prefix/hash归属核验、独立5秒清理、未知替换保留及双错误聚合；SZMH1编码/hash与Load兼容。一次构建零警告/错误、tiny1/full8文件I/O检查、三DLL及18条已知进程身份终核通过，见[证据](docs/evidence/head-asset-publication-2026-10-08.md)。本批没有训练、GPU或AOT验收。
- 增加独立模型CUDA画像入口与CPU tiny兼容检查：记录实际Evaluate E2E、Score调用/typed返回/验证的独立分母、前置失败unknown与已核资产身份，发布partial独立回收。最终零警告/错误、tiny1/full8及实际DLL/24条资源身份复核通过；本入口GPU/正式性能/AOT未验收，见[证据](docs/evidence/independent-profile-entry-2026-10-08.md)。
- 增加 Ubuntu 有界任务 runner：共享单调工作/清理预算、逐 PID/start/token/argv/父链证明、完整最终分母及清理阶段不发信号的安全延后。tiny→八项生命周期合同全部通过，28个Linux身份及67个Windows身份独立终核无匹配存活；原失败和协作/短寿命进程限制保留，见[工程证据](docs/evidence/bounded-linux-runner-2026-10-08.md)。
- 增加 S4-06 审核标签侧车离线分组：固定已有 development 报告与侧车 hash，静态 DTO/source-generated JSON、候选映射及逐题概率重算，角色/否定/词面相似性/候选顺序的获审分组与 unknown 完整分母；所有正式准入标志保持 false。最终构建零警告/错误、tiny1/full12合成检查及真实 move 后取消回滚通过；无真实审核标签、模型调用、质量、AOT 或 RSS 验收，见[证据](docs/evidence/reviewed-slices-2026-10-08.md)。
- 验收Ubuntu WSL2 GPU head训练Native AOT：最终冻结28输入、第2新ELF、native tiny1/full11共16更新，schema3磁盘3→6恢复与连续6参数bytes/loss/checkpoint/head一致；root12保存物/实际ELF/回执及进程复核通过。首次inventory失败、额外tiny只覆盖gate、清理非共享8秒限制和ILC并发2未证明生效均保留；两个TMPDIR由root精确非递归清理。仅合成head两RID工程，正式训练/质量另验；Windows并发描述同步纠正为CLI请求，见[Ubuntu证据](docs/evidence/gpu-training-aot-linux-2026-10-08.md)。
- 验收Windows GPU head训练Native AOT：H4三题纯GPU CE/梯度/SGD，schema3三文件3→6磁盘恢复与连续6的全部参数bytes/loss/checkpoint/head一致；原生flags、PE、tiny1/full11及真实context回收通过。修复故障切片末尾预算检查，旧managed16/新native16绑定各自freeze，两build/一次publish零警告；合成诊断范围，Linux/正式数据/encoder反传/质量另验，见[证据](docs/evidence/gpu-training-aot-windows-2026-10-08.md)。
- 提供32题通用中英文本人工审核包：完整原文/候选/实际教师建议与空人工字段，固定源/hash、64引用和pending/曝光/不可封存语义。tiny1/full32生成、独立映射检查及监督者五文件身份复核通过，目标不覆盖；未自动批准、调用教师或训练，见[证据](docs/evidence/teacher-review-entry-2026-10-08.md)。
- 加固CUDA buffer/module/context/profiling event的native成功后归属登记，预备wrapper/容量及pending、无分配adopt，release诊断OOM保留primitive身份并拒绝旧缓存异常。最终零警告/错误、CPU1→7/GPU1→11、既有training21/cleanup9case及资源/源码/DLL独立复核通过；不是实际heap OOM、AOT或正式训练验收，见[证据](docs/evidence/cuda-native-adoption-2026-10-08.md)。
- 加固GPU head训练器异常清理：initial/packed自建副本始终清零，buffer和kernel/module共用独立5秒预算并保留主异常原始栈、caller基线及真实false-release残留语义。最终零警告/错误、CPU1→3/GPUtiny1/full8及既有21项训练smoke通过，真实context回收已核；正式数据/质量、训练AOT及post-native包装登记OOM仍另验，见[证据](docs/evidence/trainer-cleanup-2026-10-08.md)。
- 完成独立诊断样例的Ubuntu WSL2 linux-x64 Native AOT：唯一离线cache发布、native1→8合同、probe与真实46-token CUDAcase通过，311launch/552-byte D2H、预取消零launch、释放归零；执行边界补实际Linux身份及退出竞态修复，旧失败保留。与Windows共同覆盖固定真实encoder+未训练内存head的两发布物，正式trained-head、训练AOT、质量/parity/性能仍开放，见[Linux证据](docs/evidence/independent-aot-linux-2026-10-08.md)。
- 新增独立模型诊断样例并接入solution：固定真实mmBERT encoder与未训练内存head在Windows Native AOT完成唯一46-token CUDA类型化推理，311次kernel/552-byte D2H、预取消零launch、释放后资源归零。最终零警告/错误、managed/native各1→8自检、probe及六文件冻结通过；首次构建失败保留，12份runner/45身份终审无匹配存活。正式训练、质量、上游parity、Linux及性能另验，见[证据](docs/evidence/independent-aot-smoke-2026-10-08.md)。
- 新增开发期离线原始mmBERT上游oracle导出工具，固定原权重与实现输入、25hook及marker，首次backend import前绑定源码lease/hash并隔离旧bytecode；Windows无覆盖发布和Move后取消回滚通过。标准库tiny1/full16及终审修复后1→16通过、资源已回收；未安装NumPy或执行真实上游forward，见[证据](docs/evidence/independent-oracle-tool-2026-10-08.md)。
- 新增独立C# raw数值比较器和测量前冻结的单case上游合同，核25层级tensor+marker、源码/输入身份、有限F32及完整26项失败分母；拒绝fixture和共用路径自比，报告原子不覆盖。最终构建零警告/错误、tiny1→16合成case/19变体通过；没有真实参考数值，依赖安装与上游运行另验，见[证据](docs/evidence/independent-numeric-compare-2026-10-08.md)。
- 完成v2本地GPU教师32题格式试运行：Score/Boolean各1题后，32题全部格式有效、零失败/拒答，共34次HTTP、无重试，完整32题耗时115.6265689秒；151项引用hash/bytes通过。实际33/33层offload、显存峰值5953MiB；卸载/主动停止后324MiB，58份runner清理为空、75身份及58个root后核无匹配存活。monitor Deadline、server主动exit-1及文档后续CPU窗口如实保留；全部仍pending，不代表正确率或正式训练准入，见[证据](docs/evidence/teacher-gpu-prompt-v2-run-2026-10-08.md)。
- 接通显式train-original-gpu、完整CUDA encoder特征导出和schema3评价适配，正式数据/恢复身份在前向前检查，禁止CPU fallback。CPU合同2→22、GPU导出8→12及旧CUDA59回归通过；固定真实mmBERT的48-token GPU特征smoke、310次kernel与资源归零通过。尚无正式数据训练或训练AOT验收，见[证据](docs/evidence/gpu-training-cli-2026-10-08.md)。
- 新增静态17项PTX/manifest身份、真实CUDA UUID及schema3三文件GPU训练发布/恢复流程，完整校验恢复head权重和训练元数据，失败逐项回滚。CPU准备3、GPU tiny5/full31及stamp正负验证通过；21份结果/70身份无匹配存活。PTX/manifest不变，重新export漂移保留；正式CLI、真实数据和训练AOT另验，见[证据](docs/evidence/gpu-training-workflow-2026-10-08.md)。
- 完成本地GPU教师首轮实测：固定9B Q4_K_M实际33/33层offload，首题严格响应通过；32题均HTTP200，其中13格式通过/19候选ID类型错误，完整失败与133项引用核验保留。监控查询超时及主动服务关闭如实记录，卸载后显存324MiB、147份结果/1337身份观测无匹配存活；不代表训练准入或质量，见[证据](docs/evidence/teacher-gpu-pilot-2026-10-08.md)。
- 准备独立版本的32题教师提示包，明确Choice/Score/Boolean的候选ID均为JSON字符串；保留v1和原请求字节、题序、候选顺序与pending身份。1题生成、32题生成及独立67/69项文件复验通过；尚无v2教师调用或质量结论，见[证据](docs/evidence/teacher-prompt-v2-2026-10-08.md)。
- 新增 GPU schema3 报告与正式原始训练数据准入合同，保留CPU v2格式；严格核验完整执行身份、records/manifest字节及hash、人工/许可/家族/split/分母，在GPU前向前拒绝pending或不匹配输入。1→64项合同与190项核心回归通过、构建零警告/错误；只完成合同工程，GPU CLI/workflow和真实训练另验，见[证据](docs/evidence/gpu-training-contract-2026-10-08.md)。
- 复核 GPU 训练 CLI 的三文件 schema3 报告、执行身份、正式输入准入与恢复设计，按合同、GPU workflow、CLI接线三个工程任务分别验收；CPU v2保持兼容，pending教师/AI题不自动进入正式训练。设计不代表CLI实现或正式训练通过，见[设计](docs/evidence/gpu-training-cli-design-2026-10-08.md)。
- 新增纯C# GPU marker head训练器、CE/梯度/SGD三个构建期PTX kernel和静态Driver绑定。RTX4070实卡tiny21项/完整61项与CPU中央差分27项通过，恢复、取消、溢出拒绝及资源回收已核；旧14 PTX/ABI未漂移，59项CUDA/16项独立pipeline回归通过。正式CLI GPU接线、数据训练、质量和训练AOT继续开放，见[训练工程证据](docs/evidence/gpu-training-design-2026-10-08.md)。
- 完成教师CPU backend注册与GPU工具链只读核查：固定GGML_BACKEND_DL=OFF仍注册CPU，缺插件入口日志不能推导CPU缺失；RTX4070/8GiB、CUDA13.2.51、VS18 host支持及3个Toolkit依赖已核。未把配置、静态PE检查或显存快照写成真实GPU推理，见[CPU核查](docs/evidence/teacher-native-backend-audit-2026-10-08.md)及[GPU准备](docs/evidence/teacher-gpu-runtime-preflight-2026-10-08.md)。
- 修复教师候选ID与真实API模型键混用：candidate保持`qwen35-9b-q4km`，请求/响应/条款/模型证据固定`qwen3.5-9b-q4-k-m`，保留9B hash与许可门禁；构建零警告/错误，1→10合成检查及catalog正反CLI通过，旧alias前置拒绝且零HTTP。真实GPU采集另验。
- 新增独立encoder数值捕获工具并接入solution，1→8项自检及真实46-token/267项F32捕获通过；监督者逐文件复核51,720,192字节payload和全部hash。修复Move后取消回退、peak超限审计与过频OS采样，失败证据保留；不关闭独立上游parity、质量或校准，正式训练与批量工作使用GPU。见[捕获证据](docs/evidence/independent-numeric-capture-2026-10-08.md)。
- 恢复固定Qwen3.5-9B Q4_K_M教师GGUF，实际5,680,522,464字节/固定SHA-256匹配后原子发布；唯一代理149.70秒、整体含准备668.64秒，最终无登记存活进程或partial。任务runner副本曾将直连失败误标Cancelled，原始日志保留并单列纠正/小负例复验，未重复大下载。该任务不启动教师或授予训练准入，见[恢复证据](docs/evidence/teacher-weight-restore-2026-10-08.md)。
- 将离线教师请求固定为2048-token上下文，并在manifest记录该预算，成功与取消归档请求一致；重建零警告/错误，1→10合成检查核验实际序列化context_size/max_tokens/stream字段，真实教师执行另验。
- 固定官方Qwen3.5-9B来源revision并取得完整Apache-2.0许可正文；核对Tomur固定HEAD、llama子模块/MIT许可、CPU最小构建及隔离数据目录登记/启动合同。只读核查完成、进程/partial回收通过，AI工程核查用途限定内部audit collection，不构造人工训练或发布批准；真实大权重恢复与教师试运行另验，见[运行准备证据](docs/evidence/teacher-runtime-readiness-2026-10-08.md)。
- 新增S4-10真实离线教师采集入口、静态DTO/sourcegen与有界HTTP/文件合同；只调用字面loopback Tomur，32次无重试、严格标签及固定来源/条款/输入hash，所有产物保持待人工审核。取消保留全分母、未调用项和原响应hash/usage的独立failure audit；最终构建零警告/错误、1→10内存合成检查及旧离线1→24回归通过。依据固定来源纠正GGUF大小为5,680,522,464 bytes；尚未安装/哈希真实教师权重或取得真实答案，见[采集证据](docs/teacher-collection-s4-10.md)。
- 恢复固定原始mmBERT资产并核对4个来源文件身份；纯C#受限转换得到134个encoder tensors及固定SafeTensors hash，真实CPU encoder的46-token/35,328-hidden有限值smoke通过。下载首次超时及修正时间解析的失败保留，最终305.15秒内完成转换/smoke并回收任务进程与partial；纠正固定模型卡不含MIT授权全文的source lock事实。上游数值、许可发布审签、自有head质量及CUDA/AOT仍分别待验，见[恢复证据](docs/evidence/independent-assets-restore-2026-10-08.md)。
- 按用户选定的通用中英分类/评分/真假任务建立32题教师pilot候选包，固定单题decision-v1请求、教师prompt、family、文件hash和来源；监督者复验67项绑定及6/6Choice、5/5Score、5/5Boolean统计，跨平台保留精确字节。所有题目仍为AI drafted/audit/pending，没有教师调用、金标或训练准入；见[候选证据](docs/teacher-general-pilot-2026-10-08.md)。
- 新增 S4-15 静态独立 CPU/CUDA pipeline、完整 head 身份注入与三行自有 marker head GPU 前向；复用既有 C# PTX/Driver，修复关闭竞态和 runtime 重入释放。核心190项、CUDA59项、CLI41项和预测11项回归通过；Windows Native AOT 独立 CPU18项、CUDA实卡17项通过。真实原始模型数值、Linux AOT、质量与性能继续分别验收，见[本批证据](docs/evidence/independent-pipeline-2026-10-08.md)。
- 新增 S4-08/S4-15 `Sezika.IndependentPredict`：在人工准入/许可/封存/hash 元数据通过后才读取题文，使用独立本地 runtime 导出校准器兼容预测、split hash、组合 encoder/head 身份及全状态分母；同父 staging 核验后整体原子发布。极小1项、完整11项检查及真实 CalibrationTool 联调通过，4条tiny fixture按预期返回exit3/not_eligible，身份和预测hash一致。未读取真实封存题或验收实际模型质量。
- 新增 S4-15/S6-02 显式独立 CLI：`--model-format independent-v1` 的 inspect/predict 使用独立 encoder、自有 head、完整 hash-bound v2 训练报告及 decision-v1；输入、命令、推理均有预算与取消，错误结构化输出。Managed 41 项、Windows Native AOT fixture 42 项通过，产品 CLI 原生发布及 help 通过；没有恢复真实权重，不提前宣布正式默认迁移、校准、两 RID 真实推理或发布。
- 闭环 S4-07/S4-12 独立 head 的本地训练工作流：`train-original` 保存 checkpoint、推理 head 和 source-generated v2 报告，以完整模型/数据/特征、checkpoint/report hash、seed、学习率及累计步目标恢复。产物不覆盖，报告最后发布，失败仅回收本次 hash 匹配文件；v2 开发评估保留完整 identity 并拒绝错误 hidden size，历史 v1 明确限定。实际 2→4 步恢复与连续 4 步 fixture 的权重、checkpoint/head 字节一致；最终核心 173 项检查与零警告/错误构建通过。真实训练数据准入和质量仍未验收，见[监督证据](docs/evidence/supervision-2026-10-07.md)。
- 完成 S4-04 既有同权重审计基线闭环：新增 `Evaluation --verify-baseline`、冻结归档验收计划和有界正负回归，关联双方模型/环境/数据/capture身份、16份完整逐批比较及计数/Boolean/语言题型切片，核对加权NLL/Brier/Score MAE并报告双方指标差值与Wilson区间。历史PAWS250、Nimble324和中英fixture12共586条归档验收通过，17项评估器自检及16项正负回归通过，Release构建零警告/错误。原始捕获与模型已清理，本轮只复核历史证据；代表性语言质量、校准和新独立模型门槛继续由S4-05/S4-08验收，见[闭环证据](docs/evidence/s4-04-baseline-closure-2026-10-07.md)。
- 加固 `NumericParity --trace-summary` 的 S3-06 汇总合同：仅接受固定18个 core case，校验每个 backend 的状态与输出字段，拒绝将部分 case 标成 complete 或遗漏 `unprocessed_case_ids`；新增4项跨报告负向自检，当前诊断自检共29项。该变更只加强证据完整性，不新增独立逐层 oracle、真实近并列或完整阶段门槛。
- 新增独立 `decision-v1` C# runtime facade：绑定 encoder/head 的模型、tokenizer、feature/file hash 与协议身份，按共享 deadline/取消执行三题型 marker head，返回明确 `uncalibrated` 状态和 provenance；补充缺失/错误 JSON 字段的结构化错误与 tiny encoder/head smoke（148 项定向测试）。新增 `Sezika.CalibrationTool`，从 hash-bound JSONL 的 calibration/sealed_test split 拟合温度并输出全样本指标、基线差值、Wilson 区间和 fail-closed gate；fixture-only 只报告 `not_eligible`，不代表真实质量或校准。CPU encoder 增加有界 RoPE `sin/cos` 表复用并计入 resident byte 估算，参考输出保持逐元素一致；尚未完成真实独立模型质量、教师许可/采集、AOT 或 S5-07 性能收益，见新增证据文档。
- 从 `81a0277` 并行推进 S4-08/S4-10/S4-11/S4-15/S5-06：修复校准基线/有限值/封存 split 门槛及指标分母；加固教师离线审核、家族隔离、全状态计数和不覆盖输出；锁定独立 encoder 数值配置与134 tensor布局，限制资产字节并预检查路径；严格校验画像矩阵、JSON类型/重复字段、身份、覆盖率/吞吐和独立分项。补有界回归及Windows AOT合同 fixture证据，实际模型质量/校准/教师/两RID部署和S5-07优化收益继续 pending/blocked，见[本轮统一证据](docs/evidence/continuation-2026-10-03.md)。
- 修复开发诊断将不同题型/Choice局部候选位置混合池化AUROC的语义，补全失败分母accuracy、Boolean负类召回及Score期望MAE；新增合成指标自检，不把fixture结果当作模型输出。进程监控增加2–5秒可选CIM查询上限，保留首次监控超时及清理核实记录。

- 完成S5-06 schema v3有界实测：CPU/CUDA short-1及CPU long-1 full画像、CUDA long-32 end_to_end单样本通过数值与生命周期检查；当前long-1为42.183秒、CUDA long-32为38.319秒。3秒CUDA截止负例保留3次进入/2次完成/0正式样本，释放与对象回收通过。当前CPU long-32两遍估算约45分钟超30分钟工具预算，本轮未启动；独立分项/尾延迟/AOT/优化收益不作通过声明，见[续验证证据](docs/evidence/s346-continuation-2026-09-26.md)。
- 将S4-04独立数值比较扩展至PAWS250+Nimble324共574/574条通过，修复后同一构建全量重捕获；双方正确率为170/250与137/324，均为compatible。另完成中英原创fixture12/12条对比，双方8/12正确；574条冻结近并列观察命中0，Boolean负类召回仍1/57，质量/校准门槛保持开放。原Nimble初轮276条中的8条token/数值失败、剩余参考时限和续跑均保留，见[续实现证据](docs/evidence/s346-continuation-2026-09-26.md)。
- 推进 S3-06/S4-04：新增可保留取消结果的18条诊断选择、固定54格跨运行汇总、46条分批独立参考与跨capture质量评分、语言×题型切片及冻结近并列观察器。核心18组/54后端输出通过原冻结合同，首次超时保留后补齐，内部完整张量诊断共972次；独立层阈值仍未完成。全量Nimble参考暴露added-token边界缺陷，修复C# tokenizer的原始added-token切分及片段metaspace前缀，以267条独立微型参考、310项核心检查、137项输入契约和受影响例三后端真实回归验证；见[续实现证据](docs/evidence/s346-continuation-2026-09-26.md)。
- 推进 S5-06 画像 schema v3：区分进入/完成的forward，失败路径也记录workspace、CUDA释放与对象回收；新增显式1–1800秒逐请求预算及`end_to_end`采集范围，跳过的分项明确未测。核心默认预算保持30秒，扩大预算不代表性能优化。runner修复快速退出进程的CIM身份查询竞争，并保留历史失败记录。

- 新增修正输入路径的真实质量审计：固定权重 C# CUDA 实际完成 PAWS strict 250 题（170 正确，68%）和 Nimble compatible 324 题（137 正确，42.28%）；Nimble strict 另处理全部 324 题，306 次真实推理、133 正确、18 次 forward 前截断拒绝。报告绑定输入、实际 token、marker、logits、forward 次数及程序哈希。独立 Laya 参考只覆盖 PAWS 1 + Nimble 45 题，46 条数值/预测均通过冻结合同；Nimble 完整运行中的对应 45 行另与 C# capture 核对一致。完整题集参考、中文切片和校准仍未验收，Nimble Boolean 负类召回仅 1/57；见[质量证据](docs/evidence/quality-aligned-2026-09-26.md)。
- 新增 `NumericParity --trace-oracle` 真实逐层诊断，单次显式选择最多 3 条冻结参考并校验生产 pipeline 的输入与输出；先完成英文 Choice 61-token smoke，再完成中文 Boolean 384-token、英文 Score/中文 Choice 各 960-token 三后端运行。四条输出通过冻结容差，每条 SIMD/CUDA 各完成 27 个 checkpoint 与本次 scalar 的完整张量诊断。内部层误差原样记录，真实近并列为 0，S3-06 全门槛未完成；见[诊断证据](docs/evidence/s3-diagnostics-2026-09-26.md)。
- 完成 S3-10 修正输入路径的 win-x64 / Ubuntu WSL2 linux-x64 Native AOT 长输入回归：两 RID 的 SIMD/CUDA 各完成46条捕获，38回答+4非法拒绝通过冻结合同；scalar各3条960/1024-token长输入通过；两个原生输入测试程序各138项检查通过，四次最终AOT发布无编译/trim警告。新增 `OracleCapture --require-aot` 与运行时身份记录，修复中间托管DLL继承禁用动态代码开关后被误计为AOT的门槛漏洞；两RID负向检查均exit2且未创建输出目录。归档程序/源文件哈希、比较报告和进程清理证据，保留4条候选数量合同差异；见[完整证据](docs/evidence/input-aot-2026-09-26.md)。本项不增加语言质量、校准或性能结论。

- 完成 S3-08 固定 Laya 0.3.20 的独立 oracle：隔离环境和现有权重先完成 1 条 smoke，再捕获 46 条真实参考（42 answered、4非法拒绝）。新增 `OracleCapture` 执行 C# 生产引擎，`OracleCompare` 在原文件身份/哈希校验后显式比较子集，保留覆盖率和完整合同差异；负向回归验证 token 变更和无效选择会被拒绝。
- 实现 S3-09/S3-10 共享 `PromptSequenceBuilder`：题型前缀、原始候选顺序、Python JSON 文本语义、mask 清理、Boolean false/true 映射与默认描述；256 前缀和 1024 总长度分离，默认 strict，显式 laya_compatible 截断并返回轻量诊断。tokenizer 支持取消，移除 bytes/4 估算 token 的提前拒绝。
- SIMD/CUDA 分别完成 46 条真实捕获，其中38条数值输出与4条非法拒绝通过冻结参考合同；scalar完成18条三题型×中英×短中长核心矩阵。Choice 1/33、Score 1/11 四条数量限制差异单列，完整上游合同未通过。最终 solution build 零警告/错误，prompt/runtime、资源、CUDA 诊断分别137/35/43项通过；见[实测证据](docs/evidence/laya-parity-2026-09-25.md)。本轮未训练、下载权重或发布，修正路径的AOT、质量与性能仍须独立验收。
- 重测修正输入的token覆盖率：PAWS strict/compatible均250/250，Nimble strict306/324、compatible324/324；Nimble严格拒绝的18条均涉及说明或候选前缀裁剪，state无裁剪。外部题文及完整raw报告留在本地忽略目录，仓库保留无题文派生统计与哈希；这些统计不代表模型答案正确率。
- 推进 S4-05 的 `DatasetTool audit-splits`：添加来源/许可/用途准入、家族/实体/Unicode fingerprint/近重复及衍生关系隔离审计、已查看评测内容隔离和封存声明检查。构建通过，5条原创样例实际返回预期blocked/exit3，识别10项许可/人工复核/封存阻断；不代表真实训练数据已获准或测试集已封存。
- 推进 S5-06 的 `Benchmarks --mode profile`：增加短/中/长与 1/8/32 问输入矩阵，复用当前共享输入构造器，绑定实际 pipeline 输入、应用程序集、预算及独立阶段计时。普通 .NET CUDA 九行各三次正式采样，long-32 p50 为 40.464 秒，数值 smoke 与资源归还通过；CPU SIMD 八行各一次采样，long-8 为 141.973 秒，long-32 在 discovery 达到单请求 300 秒期限后失败，无正式样本。失败矩阵保留全部九行分母，末尾数值/对象回收检查未执行，独立 CPU smoke 单列。这些小样本不代表新 AOT 基准、稳定尾延迟或语言质量，见[性能证据](docs/evidence/s5-profile-2026-09-26.md)。
- 加固证据工具的真实性检查：离线 capture 负例增加一次正常成功基线，再逐项核对八种预期错误，9 项验证通过；Benchmark 增加托管宿主与动态代码状态判断，普通 DLL 和禁用动态代码开关的 DLL 都在模型加载前被 `--require-aot` 拒绝，两个负例通过。修正部分 pipeline 调用后中断时的报告标签，以及 CUDA 分配峰值的重置区间口径；最终相关构建为零警告/错误，已测旧程序和原报告哈希原样保留。
- 完成 S5-04/S5-05：新增 W8A32 encoder/head、统一后端注入、CUDA 时间/显存遥测及有界基准/证据汇总工具；固定真实模型的 Windows `win-x64` Native AOT scalar/SIMD/int8/CUDA 四后端覆盖 1/8/32 问、每项 5 次正式采样，Ubuntu WSL2 `linux-x64` 四后端各通过 3 问、1 次采样的真实模型 AOT smoke。两 RID 的 AOT 发布无警告；最终 solution build 为 0 警告/0 错误，核心/资源/CUDA 测试分别为 37/35/43 项通过。见 [S5 证据](docs/s5-performance-aot.md)及[原始报告](docs/evidence/s5-2026-09-24/)。
- 记录当前性能限制：W8A32 慢于 SIMD，保留 FP32 原权重并增加量化缓存，没有总内存下降；WSL smoke 不代表裸机 Linux 性能，小样本分位数不构成稳定尾延迟结论，多语言质量仍未验收。
- 新增独立 CPU `inspect`/`predict` CLI 和 `DecisionModelRuntime.Load/Evaluate` 类库入口，支持模型目录、文件/stdin JSON、三种 typed decision、输入预算、取消和结构化错误；修复并发 Dispose 清空活跃推理权重的竞态。固定真实 Laya/mmBERT 的中英文三问题请求已通过运行验证，仍返回 `uncalibrated`。
- 完成 S1-04 的有界模型包发布目录、loopback HTTP 断点 Range 下载、SHA-256 校验、安装清单、staging 原子提交与 lease 卸载；完成 S2-03 的 scalar/SIMD encoder 对齐、取消/deadline、workspace 和并发矩阵；完成 S3-03 对齐契约与 S3-04 session/资源预算及 unload 生命周期；建立 S4-02 中英原创 fixture 数据卡、split/provenance manifest 和 S4-03 的 hash 绑定 `pending_measurement` profile 与冻结门槛。S1-04 不下载真实模型；真实中英 primitive 参考数值和多语言质量指标仍未验收。
- Added the real mmBERT marker-head request path (`ModernBertDecisionEngine`) with bounded total-token/deadline/head budgets and Choice/Score/Boolean typed smoke coverage. Added negative SafeTensors tests for overlapping, out-of-bounds, and unsupported-dtype ranges, plus CPU win-x64/linux-x64 Native AOT smoke samples. Kernel artifact generation is now BOM-free and newline-stable, with byte-identical PTX/manifest regeneration evidence.
- Made the core library packable as the development `Sezika.0.1.0-dev` NuGet package with repository documentation and license notices included.
- The pinned model loader now checks every manifest tensor's dtype/shape entry and raw-byte SHA-256 before constructing the encoder or decision head.
- Added bounded request parsing, duplicate-property rejection, SafeTensors model assets, the pinned Apache-2.0 Laya/mmBERT package manifest and tokenizer oracle, scalar FP32 encoder/head, typed Choice/Score/Boolean engine, calibration metrics, ILGPU 1.5.3 build-time PTX/ABI artifacts, resident CUDA encoder/head, and Native AOT GPU smoke evidence. The ignored model artifact is not a release or multilingual quality claim.
- 建立独立本地 Git 仓库、项目定位、参考分析、架构与路线图。
- 加入 .NET 10 类库工程及 typed decision 契约草案。
- 明确纯 C# CPU/GPU 与系统驱动例外，记录 ILGPU 构建期导出 PTX、Native AOT CUDA Driver 执行的设计及原型关口。

真实模型 CPU/CUDA 数值、Windows 四后端 AOT 基准与 Ubuntu WSL2 四后端真实模型 AOT smoke 已有记录；多语言质量与裸机 Linux 性能仍未验收。
