# 🧭 Sezika 路线图

2026-12-26 的[自适应接续记录](docs/evidence/fuhai-adaptive-resume-2026-12-26.md)确认从第 **622,592** 步移交，健康保护后已独立核实第 **623,616** 步并恢复，第 2 阶段目标 **640,000** 步。现场进度以对应系列的阶段账本和独立回执为准。[只读看板](http://211.149.170.42:18080/sezika-training/)跟踪新系列。本文是唯一的当前阶段计划。

- 对照[自适应缓存回放](docs/evidence/adaptive-activation-cache-2026-12-25.md)与[正式系列](docs/evidence/fuhai-adaptive-resume-2026-12-26.md)，观察其他长度分布，计入持久盘保存与阶段评测。按[计算验证合同](docs/research/compute-engine-validation-contract-2026-12-21.md)独立评估分块 Attention、矩阵内核、同步、CUDA Graph 和混合精度。核首个完整阶段的显存余量、评测、跨进程恢复、共卡业务和阶段墙钟。复核同题交叉熵变化与 BoolQ 负例召回，计算一致性、长期质量和 AOT 分开验收。

状态：✅ 已有对应范围证据 · ⏸️ 部分完成、当前暂停 · ⏳ 待完成。实现、数值、真实训练、质量、校准、AOT 与性能分别验收。

### 2026-12-21 福海保序训练与有答案的试题研究

✅ [P0 福海保序合批](docs/evidence/fuhai-ordered-2026-12-21.md)通过 8,192-token 长短交替、同起点 64 步和独立四文件核验。输入、前反向和更新合计从 1.151 提高到 1.401 步/秒，含恢复和保存的吞吐提高 7.96%。新旧终点权重、双矩、调度和时钟相同。新系列首次周期保存 225,280 已独立读回。

✅ [P1/P2 初步数值实验](docs/evidence/attention-research-2026-12-21.md)已核对主机传输次数、分块注意力前反向、归一化与 BF16 舍入。仅 CPU 合成诊断。完成[公开试题来源调研](docs/research/exam-sources-2026-12-21.md)和 [QASC 隔离检查原型](tests/Sezika.QascChecks/README.md)，未混入原有训练。

✅ [GPU 分块 Attention 与等效 SASS 复核](docs/evidence/attention-gpu-validation-2026-12-21.md)通过本机 RTX 4070 Laptop 的 8,192×12×64 分块算子、tiny 矩阵/激活复用检查，并以 CUDA 13.2 `sm_89` 等效 cubin 回读 `FFMA`。运行时 Driver JIT 的 loaded cubin、Tensor Core、正式训练质量和 Native AOT 仍未验收。

⏳ 核对 241,283 步完整阶段、业务负载、保存开销与独立评测。继续分析 Boolean 负例、MASSIVE 与 SNLI 同错。按语言研究分词效率，单独做 GPU 分块、低精度与实际指令验证。试题按来源授权、唯一正确答案、家族去重和留出边界分批准入，另建数据版本和计划。

### 2026-12-21 三条并行研发主线

⏳ **计算引擎** 继续研究 C# 分块 Attention、矩阵分块、内存复用和 Tensor Core 使用条件，遵循[分项验收合同](docs/research/compute-engine-validation-contract-2026-12-21.md)。CPU 合成诊断、GPU 算子、运行时实际指令、长时间训练质量和 Native AOT 分开验收。当前 BF16 输入误差仍超过诊断阈值，不能称为已启用的混合精度路径。

⏳ **高质量数据** 建立数学、语文、英语、法规、交通安全和逻辑推理题库。每条记录保留来源授权、版本、题目 ID、家族 ID、唯一答案和哈希，训练、开发、校准与封存测试分开管理。详细准入边界见 [有答案试题来源调研](docs/research/exam-sources-2026-12-21.md)。

⏳ **模型学习能力** 建立自主数学题生成、独立答案验证、正负样本配对、多语种一致性和 Scaling Laws 实验。Boolean 正负偏差的固定合同、逆频率权重臂和位置控制臂见 [Boolean 研究合同](docs/research/boolean-bias-plan-2026-12-21.md)。当前 `bool-balanced` 只完成代码和合成自检，未进行真实 GPU 质量验收，也没有改变默认训练。

### 2026-12-20 原顺序训练效率与多语种研究

✅ [本机保序合批与来源消融](docs/evidence/ordered-gpu-civil-2026-12-20.md)。同构建 64 步计算吞吐从 968.46 提高到 1,242.89 tokens/s，三轮短窗口交替对照提升 22.04%。两次独立恢复均通过。缓存单项 64 步前反向反而变慢。Civil Comments 三组各 32 步均未命中 BoolQ 负例，保留原始语料与原计划。

⏸️ 按[来源成本和评测边界](docs/evidence/civil-comments-evidence-2026-12-20.md)保留 Civil Comments，暂停限量及排除。

✅ [计算路径、数据与规模研究](docs/evidence/training-efficiency-2026-12-20.md)。独立诊断入口新增分尺寸激活缓存。固定 64 批 CPU 核算复现历史原顺序 12,569 次层重算。14 GiB 预算下，256-token 短槽预计将重算降至 765 次。默认训练策略不变。

✅ 目标卡同起点对照与接续结果见 12 月 21 日记录。完整阶段吞吐仍需独立验证。

⏳ 分开评估预训练数据及来源配比、分词成本、编码器架构、优化器和规模定律。用达到同等独立验证质量所需的 GPU 时间比较各组，单独记录吞吐和少数类别表现。

### 2026-12-19 原顺序 FP32 训练器现场准入

✅ [目标卡对照与全量接续](docs/evidence/gpu-serial-fuhai-2026-12-19.md)。旧版第 78,627 步安全保存。RTX 4090 同起点 64 步对照，权重、双矩和调度摘要相同，前反向吞吐提高 5.82%，含加载保存耗时增加 0.47 秒。8,192 tokens 同卡实测通过。新版从第 78,691 步独立接续，首次周期保存 78,848 已核四文件。

⏳ 第 95,075 步复核完整阶段吞吐、显存、磁盘、保存成本、独立评测与下一进程恢复。独立追踪 BoolQ 负例、MASSIVE 与 SNLI 稳定错误。合批与混合精度仍限独立实验。

### 2026-12-19 GPU 第二阶段实测与恢复

✅ [本地 17 源真实前缀对照与恢复](docs/evidence/gpu-v5-replay-2026-12-19.md)。本机 RTX 4070 Laptop 执行 64 步、512 条原始记录、86,029 tokens。原顺序版前反向提速 2.28 倍，与原版末步完整状态摘要相同，合批版提速 3.34 倍，轨迹有差异。两个候选均完成第 32 步断点的独立进程恢复及第 64 步全状态核对。12 头、8,192 tokens 使用最长真实训练输入补 419 个 EOS，分头完成 22 层前反向和 AdamW。目标卡与业务及原训练共享，未并跑候选。

⏳ 合批版需另行检查归约顺序、参数差异和独立开发集表现。原顺序版目标卡进展见上节。

### 2026-12-19 GPU 前向与反向性能研发

✅ [GPU 前反向对照](docs/evidence/gpu-encoder-performance-2026-12-19.md)完成 C# CUDA 寄存器分块矩阵乘法、长序列 Attention、末层激活复用、分组同步和近似长度样本并行。RTX 4070 Laptop 上以 22 层真实底座和 8 条合成输入实测，FP32 每批 1,280 tokens 从 1,870.99 ms 降到 574.09 ms。另核 8,192 tokens 单头。全投影 FP16 输入试验的六处梯度相对误差最高 24.45%，暂不启用。

⏳ 混合精度需分层隔离误差来源。本机诊断与后续目标卡实验分别记录。

### 2026-12-19 福海 v5 两阶段复核与只读进度页

✅ [阶段对照与看板验收](docs/evidence/general17-v5-board-2026-12-19.md)。第二个常驻阶段完成 16,384 次更新，含加载及保存为 1,590.14 tokens/s。第 20,480 步 SNLI 六排列命中 106/192，固定选位降至 0/32，六次同错升至 13/32。MASSIVE 命中 0/32，BoolQ 负类 0/15。

✅ 18080 原路径及根路径均显示 v5。页面区分优化器更新、原始记录、保存和已验阶段，按数据时间识别过期与停滞，开发结果独立标注所属步数。只读采集和公网进程分离，保留旧监控配置。

⏳ 阶段账本已记第 36,864 步，仍需复核第三阶段回收和独立评测明细。重点追踪 MASSIVE 误答概率和候选 ID、BoolQ 两类召回与 SNLI 同错；同一轮不改已冻结的训练配方。长期跟踪业务响应、磁盘、全源 EOF、整轮最终包及独立验证。

### 2026-12-18 福海 17 源 v5 全量训练

✅ [全量训练与独立读回](docs/evidence/general17-v5-2026-12-18.md)从原始底座起步，17 源每批 8 条，SNLI 六排列保持题目总权重，来源缩放进入样本损失，每批只更新活跃决策头。已核 353 分片、同卡 8,192 tokens、两个阶段四文件和实际跨进程恢复。512 条原始输入、602 条展开输入、86,029 tokens 和物理调度与预检一致。v4 第 581,632 步独立核四文件和 GPU 前向通过，未补作完整阶段。

✅ 第 64 步独立完成 544 道隔离开发题、321 次换序和另 192 次 SNLI 六排列前向。SNLI 只命中 65/192，189 次选择第一位。布尔负例命中 3/102。已加入每阶段类别混淆、同错及固定位置统计。

✅ 常驻第 1,024 步已保存并由独立进程核对四文件，训练继续。该点未另做优化器恢复，首个常驻阶段尚未结束。

✅ 第 4,096 步及下一阶段已核，结果见 12 月 19 日记录。意外中断恢复、全源 EOF、最终包和质量验收仍待独立验证。

### 2026-12-18 候选位置偏差与全量性能准入

✅ [固定训练前缀的交叉实验](docs/evidence/bias-v5-factors-2026-12-18.md)四组均从底座完成 16 次更新，每步在同一 192 题上换序六次。第 16 步固定位置题数分别为 164、2、0、176，单独改题序与候选序的作用取决于另一个变量。52 次同批比较中，Choice 梯度余弦均值 −0.019，编码器最后归一化层的 48 次有效值均值 −0.021。未确认梯度冲突为根因。

✅ [六源整轮性能与福海准入检查](docs/evidence/bias-v5-performance-2026-12-18.md)按原始训练器和原始 profile 从 six29 第 64 步恢复，经过 768、1,536 至 2,217 步。累计 4,660,748 个反传 tokens。终点 SNLI 命中 422/1,152，其中矛盾类被预测 842 次。福海的 v4 第 581,632 步权重和双矩摘要匹配，最近通过控制器验收的阶段仍为 528,384 步。

⏳ 六源对照仍需用固定前缀隔离 MASSIVE 的候选换序和 SNLI 的六排列累加顺序，记录逐步位置得分差、语义分差和任务梯度。用同题和新家族核三类召回与跨任务效果。17 源进展见上方独立记录。

### 2026-12-18 SNLI 类别偏好和训练顺序

✅ [类别偏好与双种子实验](docs/evidence/bias-v5-labels-2026-12-18.md)按私有摘要恢复原始输入。2,048 道 SNLI 训练题三类分别为 684、681、683。单排列、六排列、六排列加标签轮转、轮转加焦点损失各用种子 17 和 29 从底座做 64 次更新。逐步采集训练题的更新前预测，在第 1、16、64 步记录开发题逐排列与几何平均混淆矩阵。八个断点均通过独立恢复和审计。

✅ 已完成固定前缀下的题序和候选序交叉实验，另完成种子 29 的六排列整轮训练。该轨迹独立于上一轮种子 17 的末段干预。

### 2026-12-17 SNLI 正确标签控制的一致性训练

✅ [按正确标签控制一致性约束](docs/evidence/bias-v5-gated-2026-12-17.md)完成第 1,536 至 2,217 步的 681 次更新和独立恢复。seed 17、六源训练顺序与原始权重不变。仅当六排列几何平均共识把真值排在唯一第一位时启用 KL，630 道训练题中启用 200 道。三模型各重放 1,152 次，按语义标签、家族、分差及逐题变化复核。最新 64 个家族命中 124/384，六次全对的 9 题均为蕴含。相比固定 KL，三组合计六次同错从 63 降至 33，六次全对也从 50 降至 28。未修改默认训练或推理。

✅ 双种子早期实验见 12 月 18 日记录。蕴含偏好会随训练阶段反转。不同种子的整轮复验、额外独立家族与封存测试仍待完成。

### 2026-12-16 SNLI 跨排列一致性损失

✅ [一致性损失与双终点重放](docs/evidence/bias-v5-consistency-2026-12-16.md)通过标量损失、18 个有限差分和 GPU 梯度抽查。从第 1,536 步恢复，完成 681 次更新、独立读回及配对审计。按 ID 对齐后加入平均 KL(q ∥ p)，系数为 1。原 10 家族全排列命中保持 136/384，额外 64 家族从 186 增到 207。BoolQ 平衡准确率 61.26%，MASSIVE 37/64。末段计算耗时增加 22.00%。

✅ 两个终点独立重放各 768 次前向，原题和新增题平均 KL 分别降低 35.42% 和 62.42%。没有题目六次全选同一位置。六次全对从 17 增至 38，六次选同一错误答案从 12 增至 37，保留实验分支。

✅ 同一起点的三分支对照与新开发家族验证见 12 月 17 日记录。不同种子的重复试验仍待完成。

### 2026-12-16 SNLI 候选排列独立实验

✅ [六排列训练及独立评测](docs/evidence/bias-v5-position-2026-12-16.md)从第 1,536 步恢复并重放至 2,217 步。末段 630 道 SNLI 训练题各执行六次且总权重不变。原 64 题固定位置从 64 降到 4，新增 64 家族从 63 降到 3。新增家族六次全对仅 11 道，BoolQ 负例少命中 13 道。原始和实验权重均保留，未切换默认行为。

### 2026-12-16 六源 v5 完整一轮与训练改进

✅ [完整一轮、配方对照与速度实测](docs/evidence/bias-v5-epoch-2026-12-16.md)固定原训练器和顺序，续至第 768、1,536、2,217 步。六组独立评测与全文件离线复核均通过。末段进程监控超时后从第 1,536 步重跑。有效轨迹 494.27 tokens/s。四层同步短测吞吐提高 6.97%，保持默认逐层同步。

✅ 完成原配方、仅降低 Boolean 学习率、去评论梯度、增加隔离正反训练对的四组 128 步 GPU 训练，十二份同题评测和九份配对比较。没有一组跨阶段共同改善双类召回、排序和换序稳定性。终点 SNLI 六种排列共 384 次均选第三位，保留第 1,536 与 2,217 步作对照。

⏳ 独立保留校准集，比较按来源分离 Boolean 监督与共享头，禁用开发标签拟合部署阈值。

⏳ 速度侧先固定热状态重复长测逐层与四层同步，拆解矩阵乘、注意力、重算与同步成本。核完整参数、恢复和取消延迟后再考虑改变默认值。评估分段长度和中断重算成本，保留进程身份及清理约束。

### 2026-12-16 真假判断偏置与 v5 独立实验

✅ [v5 实训与诊断](docs/evidence/bias-v5-2026-12-16.md)完成混合梯度数值验证、独立头 AdamW、分来源权重、固定计划与跨进程恢复。第 16、64、128 步均独立评测 913 条 BoolQ、128 条 Choice 和 6 组正反探针。第 64 → 128 步有 912 题正类分数上移。只用训练样本估算公共偏移后，预测比例的波动减小，平衡准确率仍低。保留原始权重与预测。

⏳ 保留 v4 全量对照和 v5 六个断点。其余 batch 和权重组合尚待实训，独立校准与正式准入另验。

### 2026-12-15 通用决策模型完整一轮

✅ v4 在现有福海 GPU 从原始 mmBERT 起步，固定 14,592,720 条。353 个分片的完整 Unicode 长度、状态跨划分排查、544 条隔离开发评测、同卡 8,192 tokens 压力测试、跨进程恢复、跨阶段轮换和 4,096 步后自动接续已实测。[配方、实测与运行合同](docs/evidence/general17-v4-2026-12-15.md)

⏳ 后续逐阶段跟踪布尔正负类、候选换序、来源宏平均交叉熵与业务延迟。待核完整一轮终点、全来源 EOF、最终包、强制停机和异常恢复。继续研究多任务梯度累积，保留 v3 对照。正式用途许可、跨源语义近重复、人审金标、封存测试、校准、Native AOT 与性能独立验收。

⏸️ 历史对照 v3 从原始 mmBERT 启动，福海 RTX 4090 在保留业务的条件下完成 8,192 tokens 负载测试、0 → 64 → 256 步实训、保存恢复和两点开发评测。该计划停在第 256 步，后续 Unicode 全量核验见上方 v4 记录。[首段实测、预算及恢复身份](docs/evidence/general17-launch-2026-12-15.md)

### 2026-12-15 新一代决策训练

✅ R5/R6 已在两台服务器完成 Unicode 输入对照训练。中文已知意图从 R3 的 1/48 提升到 R5 的 46/48。Unicode 仅通过显式序列选项启用，旧推理、训练和快照仍沿用默认格式。双 GPU 回执与未见域迁移见 docs/evidence/unicode-open-set-2026-12-15.md。

⏳ 正大、福海各用一张 GPU 并行做独立固定预算候选实验。新增多语言语义决策数据和显式拒答对照，隔离家族和开发集，按语言、已知类、未知类、候选换序及旧域保留分别读回。先核两机运行状态、来源许可和硬件，保留既有断点，按实测记录进度。停止上一会话的定时接续。

✅ R7/R8 已在福海 RTX 4090 串行完成各 384 步候选遮挡训练。两种种子、日语/德语新增开发集、三语开放集和跨业务迁移已独立读回，详见 docs/evidence/hybrid-multilingual-2026-12-15.md。正大 Windows 端口本轮拒绝连接，未在正大启动任务。

✅ [12 类银行任务](docs/evidence/bank-panels-2026-12-15.md)已在正大完成三个互斥支持集的对照。R2 原头适配平均 77.08%，冻结 mmBERT 余弦原型 51.39%。开发集相同，共 96 题。

✅ 第一组跨域迁移已完成。[银行六意图对照](docs/evidence/banking-transfer-2026-12-15.md)中每类 8 条适配后，同用新头的 mmBERT、R1、R2 分别命中 17、83、84 道，共 96 道。

⏳ 以非英语和开放集拒答为下一项独立开发验证，增加候选换序稳定性和旧域保留对照。原有百万步训练不能视 Banking77 为独立新域。

✅ 三语 MASSIVE 派生集已在正大 A6000 完成一次 384 步真实 GPU 训练和独立新进程评测。英文、西班牙语开发集保留信号，中文已知意图仅 1/48，未知拒答与移除正确候选对照已分开记录。福海因 Hearon 占用仅余 16,108 MiB，未启动训练。详见三语开放集证据 docs/evidence/multilingual-open-set-2026-12-15.md。

✅ 正大实机已核验固定 SSH 主机键、SFTP 独立读回、原生 C# 两组各 256 步和新进程评测。训练优先正大，无法连接时核验福海。[结果与权重身份](docs/evidence/open-mix-2026-12-15.md)

✅ 新增 Snips、AQuA 两个开放许可源，9,900 条训练与 1,232 条开发记录。按来源等量抽样，GPU 梯度累积和按候选 ID 排列增强已在实机完成。R2 在 Snips 上命中 122/128，AQuA 33/128 未过恒选首项基线。

⏳ 接续优先级为独立业务域和多语言保留集、原 mmBERT 与 R1/R2 同预算少样本对照、候选语义读出及循环换位分布聚合对照。优先保证单次推理质量。核对数学题上游偏差，避免仅依赖评论和算术训练。评估分项计时和保存成本。

⏳ P0 固定开放许可原件、仓库版本及文件 SHA，增加有明确语义的意图和推断任务。按家族去重、隔离开发和测试，设置每源上限，保留来源和分母。旧评论权重不作为新训练默认值。

⏳ P1 以 C# / .NET 10 通过构建期 ILGPU 和静态 CUDA Driver 训练独立候选，增加梯度累积、确定性混合和位置偏差对照。先小型 GPU 数值、保存恢复，再运行真实语料试验和独立读回。

⏳ P2 对比冻结与微调、领域外拒答、新域少样本迁移与旧域保留。只在对照证明收益后替换旧路径。生产和发布单独验收。

### 2026-12-14 决策底座与训练有效性

✅ 独立训练器已增加只读中间断点评测、可选新计划按来源比例交错、阶段计时及反向重算优化。本机合成调度检查 139 项、评测 16 项、三题型 GPU 梯度与 AdamW、断点恢复通过。[决策底座与训练有效性审计](docs/research/decision-foundation-audit-2026-12-14.md)

⏳ P0 保留既有 v1 四文件断点，在同一开发题组比较各保存点的分源质量、平局、位置偏差、正负召回与简单基线。独立人审与封存集另验。重读最终分源分母，检查跨来源泄漏和标签语义。

⏳ P1 用独立新计划分别比较来源顺序、家族与类别权重、候选读出。v2 需独立 profile、GPU 验证和版本化控制器接线，旧游标不得迁入。用同机同断点同输入对照输入处理、计算、保存和长序列开销。单独评估保存策略，保留旧请求与日志绑定。

⏳ 以跨来源、语言、任务及新领域少样本迁移和旧域保留为模型验收依据。固定 v1 作对照，新训练计划才改变任务混合、批次与读出。时序决策单独验证，核心不执行动作。

### 2026-12-09 正大训练与看板一体部署

⏳ 同一宿主在阶段保存并校验断点后自动启动下一阶段。看板显示接续状态和 GPU、CPU、机箱的可用温度读数。

⏳ Windows 训练由同一个宿主启动 Trainer 并提供状态页。状态、更新采样、Loss 和近期平均每条耗时随当前阶段刷新。切换时在本地 NTFS 安全保存并验证四文件断点，确认新阶段推进后再清理已停用的正大训练资产。

### 2026-12-08 正大 Windows 原生训练迁移

⏳ 已加入 Windows 原生路径的代码与构建入口。`RepositoryTrainer`、`Sezika.Tooling` 支持 `win-x64` Native AOT 发布，训练协调器允许 `windows-native` 模式，Windows 看板使用 `nvidia-smi.exe`、Windows CPU/RAM API 和本地状态目录。运行路径不调用 WSL2、Docker、Linux shell、`systemd` 或 `/proc`。

⏳ 已在当前 Windows 主机生成并运行 `win-x64` Native AOT `RepositoryTrainer` 和 `Sezika.Tooling` 的 `--help`，当前证据只覆盖本机构建与入口回归。[构建证据](docs/evidence/windows-native-training-2026-12-08.md)记录产物身份和 tiny worker 回执。正大 A6000 的 profile、恢复训练、四文件断点读回、GPU 资源回收、吞吐和磁盘收益仍为 `NOT_RUN`。训练仍需写入完整 checkpoint 合同，Windows 原生路径只能消除映射层开销，不能取消恢复所需的落盘。

福海当前运行目标为冻结计划的 **14,592,720 次 AdamW 更新**。服务器按已校验断点持续接续，分段只用于资源和故障恢复。全量闭环要求全部训练来源读到 EOF、四文件终点断点独立校验、最终模型包由独立 GPU 进程加载验证。只读看板使用独立公网端口 18080。 [福海 GPU 训练](http://211.149.170.42:18080/sezika-training/)

福海看板增加北京时间轴，显示主机及 GPU 资源用量、训练更新数与 Loss。时长以全量接续启动时间为起点，剩余时间根据近期实际更新速度滚动估算。

⏳ 正大 RTX A6000 迁移路径已按用户授权加入当前计划。准入规则要求 RTX A6000、Compute Capability 8.6、CUDA 12.4 对应驱动、精确 GPU UUID 和同卡完整 8192 形状 profile。福海第 1,330,176 步四文件断点、完整语料、底座和 C# bundle 已迁移并逐 SHA 核对，正大容器 NVIDIA 探针已通过，A6000 profile、恢复训练、独立读回和资源回收仍待完成。

✅ 福海第 24 段已实测与 Hearon 的 CPU 识别、翻译同机运行。两项真实请求均经 Hearon 返回 HTTP 200，训练卡仅见 Trainer，切换后已有新增落盘。⏳ 待验收第 25 段自然接续、前段四文件断点独立校验、新段新增保存点以及 CPU 后端持续可用。 [共存核查](docs/evidence/fuhai-training-hearon-coexistence-2026-11-30.md)

## 🔧 长期工具与技能统一为 C# / .NET 10

2026-10-13 用户更新边界：**训练、离线准备和构建工具允许 JIT/自包含 .NET 10；PTX 允许构建期由 ILGPU 生成。推理部署的 Native AOT 目标保持。** 去除长期脚本依赖是当前主线，不以训练工具全部 AOT 或 ILGPU 升级作为前置门槛。范围基线见[评估与清单](docs/tooling-native-aot-assessment-2026-10-13.md)。

2026-10-14 用户补充：项目不固定 .NET SDK 版本，`global.json` 仅排除预览SDK；目标仍为 `net10.0` / C# 14。每次构建记录实际工具版本及SHA，已有冻结候选与历史构建证明保持原字节。

2026-10-13 原全量监督授权由2026-10-15最新要求收窄为**当前批次验收、提交与推送，剩余工作留路线图**。主智能体复用最多3个不冲突工作者，每项独立提交，本轮最多一次普通推送并独立核远端SHA；交付后暂停定时接续，不展开下一批。[监督与交接合同](docs/tooling-migration-supervision-2026-10-13.md)保留归属及历史边界；正式训练及租用服务器实测另行进行。

| 顺序 / 编号 | 状态 | 如何修改 / 对应旧入口 | 完成标准 |
| --- | --- | --- | --- |
| T0 | ✅ 范围评估与分类冻结 | 466条基线全部分配工作包及迁移/证据保留处置；C# 校验严格 CSV、唯一路径、身份和分母 | [冻结分类](docs/evidence/tooling-migration-classification-2026-10-13.json)、[检查证据](docs/evidence/tooling-migration-t0-2026-10-13.md)。分类通过不代表实现或旧调用者已退役 |
| T1a | ✅ 首批实现与本机检查；⏳ 旧调用者切换 | `process audit` / `archive extract` 使用source-generated JSON、静态系统 API、预算/取消/新回执；`0e6b635`补原生回执改名降级保护 | Windows/Ubuntu各32项、Windows AOT两命令，以及两平台新增AOT审计17项通过。[首批证据](docs/evidence/tooling-csharp-migration-2026-10-13.md)、[降级保护](docs/evidence/tooling-audit-guard-2026-10-14.md)；最终调用者与全量集成另验 |
| T1b | ✅ 当前两平台执行器与新 Linux 观测回归；⏳ 最终调用者 | c5dc19f 补原生观察、父预算、即时登记与实际 exec 证明；Windows核心8clients/70检查、Linux execution tiny1/full22及Git8通过 | [v17进程证据](docs/evidence/tooling-final-v17-2026-10-15/process-lifecycle.md)。Root独核500份canonical/201个birth；原PID914484 UNKNOWN、旧失败和2个无final观察目录限制保留，不能以新通过覆盖历史缺口 |
| T2 | ✅ Git/LFS最终回环、Windows/Linux case1–9及Windows上传预检重构；⏳ crossOS及最终调用者 | e741f92 完成有界preview/commit-only、160调用预算及stdin认证；fe65e1f共享一次上传父链/目录预检，Windows/Linux case1–8实际回环通过；832f1e0补 Linux NativeAOT worker、case9 broker绑定修复，481/512帧 native9 回环通过 | [Git最终证据](docs/evidence/tooling-final-v17-2026-10-15/native-git.md)、[预检重构](docs/evidence/tooling-batch-close-2026-10-15/ssh-upload-preflight.md)、[Linux恢复](docs/evidence/tooling-linux-recovery-2026-11-20/README.md)。32MiB/512帧保持；原历史native9 FAIL不改，当前Linux native9回环已通过，crossOS未验。原64身份UNKNOWN/失败保留，真实托管平台NOT_RUN |
| T3 | ✅ bundle/resident/安装/观察及输入准入切片；⏳ 最终调用者 | e602522只读task snapshot；c89b5bc全量input admission并强制真实resident启动前同计划/独立profile身份匹配；CPU12两平台36callbacks通过 | [输入准入](docs/evidence/tooling-final-v17-2026-10-15/input-admission.md)、[快照](docs/evidence/tooling-final-v17-2026-10-15/receipt-snapshot.md)。resident tiny1/full8两平台18项；真实GPU、吞吐与训练NOT_RUN，固定PTX/ABI与checkpoint合同保持 |
| T4 | ✅ HTTP/Range/发布准备、模型卡和完整模型运输；⏳ 最终调用者 | c501df1类型化官方wire模型卡校验、37411ba完整manifest/cache/partial/readback模型运输；既有块运输与发布预览保持 | [模型卡](docs/evidence/tooling-final-v17-2026-10-15/model-card.md)、[模型运输](docs/evidence/tooling-final-v17-2026-10-15/model-mirror.md)。两平台本机fixture通过；外部托管平台与模型/数据发布NOT_RUN，物理块与逻辑SHA、private/public分别验 |
| T5 | ✅ 语料能力、来源获取、研究身份与实际Dataset调用者；⏳ 最终caller冻结 | 314e601固定canonical/RequestedId；f83e47a多来源acquisition与research ledger；c1b03b8修复实际Parquet reader，独立两行synthetic载体及两平台14项CLI正负回归通过 | [来源获取](docs/evidence/tooling-final-v17-2026-10-15/source-acquisition.md)、[研究身份](docs/evidence/tooling-final-v17-2026-10-15/research-identity.md)、[实际Dataset](docs/evidence/tooling-final-v18-2026-10-15/dataset-reader.md)。native20/internal1两平台产品证据已完成；原FAIL/UNKNOWN保留，教师、人审、许可和训练另验 |
| T6 | ✅ 独立参考/捕获/比较及Linux Numeric26；⏳ 消费者/协调器最终接线 | `2b3ff83` ReferenceTool、`7857428` Linux exec来源门、`2407c24` Capture、`a8d1b0b` Compare；`b6fcc2a` 独立收口Linux真实26/26、884736元素及原权重/来源证明 | [Linux数值证据](docs/evidence/tooling-linux-real-numeric26-2026-10-15.md)、[单条实际捕获](docs/evidence/tooling-oracle-capture-final-2026-10-14.md)。新26结果为port-derived=true、independent=false、upstream=false；Laya仍1/46、missing45、full=false。原迟交/FAIL/UNKNOWN保留，消费者最终绑定另验 |
| T7 | ✅ 检查器、逐行/历史配方裁定与UNKNOWN保留机制；⏳ 最终能力门/caller冻结 | 621dc97单列RETAINED_UNKNOWN_HISTORY并拒绝掩盖当前调用；准确分区270 archive、191 replacement paths/102 gates、5历史UNKNOWN，共466 | [保留机制](docs/evidence/tooling-final-v17-2026-10-15/current-evidence-retention.md)。Root49+corpus30+transport23门仍待当前运行及caller逐项绑定；600条既有语义复核、18文档/8技能须最终字节重pin，不套旧192/656行，不称466已退役 |
| T8-code | ⏳ 后续整体收口 | Windows/Linux 编译、fixture/回环服务、协议适配、调度接线与完整模拟流程；补齐适用 AOT 检查 | 本批另有[Windows11应用/102检查](docs/evidence/tooling-batch-close-2026-10-15/windows-supplement.md)，不代表整体完成；仍须全部迁移编码、调用者和失败/取消/恢复验收，以及最终源码远端SHA |
| T8-live | ⏸️ 本次范围外 | 租用服务器后验证真实输入拉取、正式训练恢复/停止、GPU性能/长稳、真实模型上传与独立读回 | 另有当轮服务器/训练/发布授权与实际证据；当前保持 NOT_RUN，不阻塞编码收口，也不由本地模拟冒充通过 |

### 当前批次收口与后续工作（2026-10-15用户最新范围）

本批已分项交付 fe65e1f 的 SSH 上传预检四源重构和 Windows10应用/35检查，以及23d00cc的当前Native AOT Windows11应用/102检查。原FAIL/UNKNOWN保持；Windows补验的一次资源审计UNKNOWN1由独立出生身份证明PID复用，原审计仍为FAIL。Ubuntu重启后当前 `/tmp` 运行包/请求和部分原始回执丢失；因此本批只接受实际完成的Windows范围，不将原21套件或29项SSH计划标为全部完成。连同既有已验收提交，最多一次普通推送既有 `origin/main` 并独立核远端SHA，完成后暂停 `sezika-4`。

剩余工作保留如下，下一批从实际源码、调用者及回执重新接续：

1. **恢复当前Linux材料并完成受影响回归。** 先核Ubuntu新boot与持久资产，建立新运行根、源码/工具/预算身份并保存持久原件；不得复建旧路径冒充旧证据。补当前SSH的Linux10应用、native9、四份生产bundle捕获和四项crossOS（原29项中剩19项），以及工具补验Linux10应用/98检查。32MiB/512帧/64KiB不变，native9原FAIL保留，只有新端到端读回通过才闭合对应门。
2. **T7 的102个能力门终签。** 逐门裁定 Root49/corpus30/transport23 的当前职责、准确 C# 来源和实际运行证据；准确对应191条 replacement paths，另有270条历史归档与5条历史基线未知保留，共466。transport最终为53路径，旧60路径中的7条不得重复计入替代门。既有 PREPARE、源码交集和汇总检查数不替代逐门语义验收。
3. **T1a/T1b及T2–T6最终调用者冻结。** 文档、技能和工具 README 已分项切换到 C#；最终仍须冻结实际完整 caller 范围、重pin逐文件及逐行正文、复核历史/禁止/负控/metadata类别和当前执行引用。588候选/65命中文件/894行仅为当前预扫描快照，不套用旧600行标签或旧位置；任何后续编辑重新生成受影响的pins。
4. **运行真实466项 C# 退役检查器。** 在上述来源、门和 caller 准备完毕后实际执行 `inventory review`，目标为461 READY与5 RETAINED_UNKNOWN_HISTORY；历史UNKNOWN分母及原FAIL/partial保持，READY只代表声明范围内的审查，不是删除原件或取得发布/训练授权。最终结果、资源和源码身份独立保存后才闭合T7。
5. **T8-code整体收口。** 将最后门与caller结果绑定到相应提交及远端源码，更新整项迁移状态；有实际源码变化时只补受影响的构建/回归，不把本批通过或旧整包回执扩大为新整树验收。受保护的CUDA/Kernel/RepositoryTrainer等foreign dirty继续独立管理。
6. **T8-live另行授权和验收。** 服务器安装/真实输入拉取、真实GPU前后向与吞吐/长稳、正式训练保存恢复、批量教师、实际模型/数据发布及独立完整远端读回保持 NOT_RUN；不因本批源码推送自动启动。

本批已实现并分项验收只读`task snapshot`、官方wire模型卡校验、完整manifest模型运输、多来源acquisition/research ledger和`CurrentEvidenceRetention`，对应提交与有限本机证据见上表。后者仅保留无当前运行职责的历史材料，单列`RETAINED_UNKNOWN_HISTORY`；不能替代仍需迁移的功能，也不将历史未知计为READY。剩余为准确来源、实际门和最终调用者的绑定，不重复列为未实现功能。

T3的`task prepare`仍仅生成配置。c89b5bc已实现只读`task validate-inputs`及真实`task resident`启动前同计划准入，核完整corpus、来源policy/complete-scan/严格长度与底座readback；本机synthetic正负例、取消和完整分母证据见上表。CPU模拟保持独立，服务器/GPU仍NOT_RUN；对应T7门须另外绑定当前来源和调用者。

2026-10-15实际调用者修复状态：c1b03b8已删除DatasetTool的冗余SET，双平台JIT及14项实际CLI回归通过。fe65e1f的SSH上传预检四源重构已通过Windows合同与回环35项，原native9端到端FAIL不改，当前native9/Linux/crossOS待验。两平台ProcessFixture NativeAOT仅服务64MiB安装合同，既有构建/help通过按原日期保留；本次Windows安装10项已实际通过，当前Linux材料持久性与98项补验仍待恢复，不将全部21套件标为完成。

2026-11-20继续执行T7当前 caller 审查：使用当前工作树重新 pin 了既有101条 caller 路径中的100条，另有 `tests/fixtures/laya-oracle/contract.port-derived.v2.json` 当前缺失；大型 `reference.cpu-fp32.v1.json` 已用独立 sha256sum/wc 核验。Windows C# `inventory review` 实际 CLI 回执为 `PENDING_review_incomplete_no_mutation`、exit 1、466条分母、Ready=0、ReviewRequired=287、Unknown=179；Linux 同一请求改用 `/mnt/d/source/Sezika` 运行后为 Ready=0、ReviewRequired=282、Unknown=184；两端 CallerScopeDeclaredComplete=false，均未提供 replacement gate，不能闭合T7。合成 retirement14项、inventory4项和 Windows/Linux Sezika.Tooling 无警告构建均通过，实际Windows SDK为11.0.100、Ubuntu SDK为10.0.115，项目仍不锁SDK。[Windows审查证据](docs/evidence/tooling-retirement-current-2026-11-20/README.md)、[Linux恢复证据](docs/evidence/tooling-linux-recovery-2026-11-20/README.md)。下一步核对缺失 caller、扩大完整 caller 范围，再绑定191条 replacement paths；不把 REVIEW_REQUIRED/UNKNOWN 推高为READY。

可选研究 **T-ILGPU**：官方 v2 编译管线/AOT 支持已在 2026-10-08 合入主线，但 GitHub 当前稳定 Release 仍为 v1.5.3。待稳定包/API/许可与实际 PTX、数值、恢复身份验证后再评估升级；当前继续使用固定 1.5.3 的构建期 PTX 流程，不阻塞 T1–T8。来源及限制见评估文档更新。

用户重新指定下一批后，主智能体从上述剩余项按依赖接续；未就绪依赖先固定接口，不能假接线。新实现必须有独立检查和回执，旧入口仅在对应替代验证通过后撤销；不一次性删除全部旧工具，不改写原始失败/历史证据，也不把 C# 包装器继续运行脚本算作迁移完成。T8-live 单独保留现场门槛。

## ✅ 已有基础

| 阶段 | 已有成果 | 证据范围 |
| --- | --- | --- |
| S0–S2：契约与资产 | 类型化请求、模型 / tokenizer 加载、CPU scalar / SIMD 编码器 | [架构](docs/architecture.md)、[阶段证据](docs/stage-evidence.md) |
| S3：推理闭环 | Choice / Score / Boolean、CLI、输入预算、取消和资源回收 | [独立使用](docs/standalone-usage.md)；完整数值诊断仍列入后续任务 |
| S4：训练基础 | 数据准入、真实 C# GPU 前反向、FP32 AdamW、保存与恢复 | [本轮训练与预算](docs/training-budget-2026-10-13.md)；不代表全量或质量完成 |
| S5：GPU / AOT 基础 | 构建期 PTX、静态 CUDA Driver、指定模型的 Windows / WSL2 AOT 验证 | [实测范围](docs/s5-performance-aot.md)；新权重与裸机 Linux 另验 |
| S6：开发交付 | 开发 CLI、模型格式与实验资产已有入口 | [独立模型 CLI](docs/independent-cli-s4-15.md)；正式产品发布待完成 |

## 📍 接下来做什么

| 顺序 / 原任务编号 | 状态 | 工作 | 完成标准 |
| --- | --- | --- | --- |
| 1 · S4-16 | ⏸️ | 获得算力支持，核验实际磁盘保存点及新运行窗口 | 权重、optimizer、元数据与游标完整且身份一致，恢复后真实推进 |
| 2 · S5-06 / S5-07、S3-06 | ⏸️ | 做代表性吞吐测量，继续优化 C# CPU / CUDA 计算与训练开销 | 数值和恢复验证通过；报告有效更新 / 秒及成本，不以 GPU 利用率替代提速证据 |
| 3 · S4-16 | ⏸️ | 完成全部准入语料的一轮训练 | **14,592,720 次更新**、所有来源 EOF、完整保存及独立读回通过 |
| 4 · S4-05 / S4-06 / S4-08 | ⏳ | 补齐数据许可审查、隔离、人工金标、多语言评测及概率校准 | 独立评测正确率、拒答、校准与语言切片；保留失败和完整分母 |
| 5 · S4-12 / S4-15、S6-02 | ⏳ | 正式模型包、CLI / NuGet 与新权重部署验证 | Windows / Linux 目标上的独立加载、AOT、性能和资源回收通过，模型卡及许可齐全 |
| 6 · S6-03 | ⏳ | IoTSharp 等项目试点 | 实际业务评测、边界和失败回退通过；核心仍不内置业务动作执行器 |
| 7 · 2026-12-21 计算引擎主线 | ⏳ | 计算引擎并行研究 | C# 分块 Attention、矩阵计算、内存复用和低精度候选均有同输入 GPU 对照、误差、显存、恢复和 AOT 证据 |
| 8 · 2026-12-21 数据主线 | ⏳ | 高质量有答案题库 | 数学、语文、英语、法规、交通安全和逻辑推理数据完成授权、唯一答案、家族去重、隔离留出和哈希核验 |
| 9 · 2026-12-21 学习主线 | ⏳ | 模型学习能力与 Boolean 偏差实验 | 至少三个 seed、等原始题数与等 GPU 秒对照、独立校准和封存测试通过，报告两类召回、排序、校准和有效吞吐 |

可选后续：其他模型对照（S4-09）、教师数据及人工审核（S4-10 / S4-11）、LoRA 等适配研究（S4-13）。这些研究不替代当前全量训练目标。

## 💰 恢复所需预算

- 最近可核完整保存点 **45,056 / 14,592,720，约 0.31%**；停机后是否存在更新保存点待核实。
- 按当前单卡约 4 更新 / 秒，剩余约 **960–1,014 GPU 小时 / 40–43 天连续运行**。
- 按公开 **4 元 / 小时**计，剩余 GPU 费用约 **3,800–4,100 元**；当前可用算力余额 **0 元**。
- 未包含最终独立验证、存储及其他费用；语料长度、优化和计费变化均需重估。详见[预算依据](docs/training-budget-2026-10-13.md)。

## 📏 保持的边界

- 完整训练保持准入语料、来源与 split 隔离；不把抽样或短跑称为完整一轮。
- 当前采用一条记录一次更新；批处理、并行训练或优化器语义变化须单独设计与验证，不能直接假设多卡等比例提速。
- 旧模型的数值 / AOT 证据不自动覆盖新权重；概率不是正确率，未经测量不称已校准。
- 服务器已关机，自动巡检已暂停。获得新的开机与运行窗口确认后再接续，不自动购机或续费。

原任务编号及详细历史证据保留在[历史快照](docs/history/roadmap-2026-10-13.md)与[更新记录](CHANGELOG.md)中；历史快照不作为当前执行计划。

**❤️ 我们需要赞助。欢迎支持训练经费、GPU 算力或参与实现与评测，入口见 [README 的赞助与交流群](README.md#sponsorship)。**
