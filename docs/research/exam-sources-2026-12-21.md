# 有标准答案的试题能为 Sezika 补什么

2026-12-21，北京时间。公开来源及本地历史记录复核。本文没有下载训练分片、核对逐题正确率或改变训练集。各项数量来自上游数据卡或已注明的历史账本，尚未扣除本轮去重、许可和质量检查可能排除的记录。

**最适合先试的是有原生候选和唯一正确键的英文题。** 现有 [AQuA 适配器](../../tools/Sezika.RepositoryTrainer/OpenReasoning.cs)可验证五选一，新增来源优先考虑 QASC 八选一。中文阅读和数字应用题也有价值，但需先设计不会泄漏答案的候选。驾驶题要先解决授权、法规时效和图像依赖。Civil Comments 与这些题覆盖不同能力，按现有决定保留，下面的候选不占用原 17 源调度的位置。

## 可进入独立整备的候选

| 来源与题型 | 已核切分及许可 | 对 Sezika 的具体用途与风险 |
| --- | --- | --- |
| [QASC 固定数据卡](https://huggingface.co/datasets/allenai/qasc/blob/a34ba204eb9a33b919c10cc08f4f1c8dae5ec070/README.md) · 英文小学科学 | train 8,134，validation 926，test 920。AI2 数据卡明确数据为 [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)。[论文](https://arxiv.org/abs/1910.11473) | 原题八选一，用 `question`、`choices.text` 和 `choices.label`。用 `answerKey` 映射唯一候选，仅作为目标。排除 `formatted_question` 中重复选项和位置字母，不把 `fact1`、`fact2` 或 `combinedfact` 当作普通输入。先查现有 ARC 与 QuaRTz 的重叠，不额外采集其约 1,700 万句检索语料 |
| [AQuA-RAT 固定源码](https://github.com/google-deepmind/AQuA/tree/26b64ed1f22208c6742f47df547dfd65088ec30d) · 英文代数应用题 | 仓库 [LICENSE](https://github.com/google-deepmind/AQuA/blob/26b64ed1f22208c6742f47df547dfd65088ec30d/LICENSE) 为 Apache-2.0，Google Inc. 2017。按[项目既有来源证据](open-reasoning-sources-2026-12-15.md)的固定版本私有整备范围，train 原始 97,467 行，dev 254 行，未取 test | 复用现有五选一转换及变换账本，`correct` 只作目标，剥掉字母前缀，屏蔽 `rationale`。当前工具最多选 5,000 条训练题，不能把原始行数算成新准入量。公开版众包题和论文早期题不同。历史 dev 第 1 题已知所有候选均不正确，必须保留隔离 |
| [GSM8K 固定数据卡](https://huggingface.co/datasets/openai/gsm8k/blob/740312add88f781978c0658806c59bc2815b9866/README.md) · 英文数学应用题 | `main` 的 train 7,473，test 1,319。数据卡明确数据使用 MIT，保留 [原始版权声明](https://github.com/openai/grade-school-math/blob/master/LICENSE)。[作者说明](https://github.com/openai/grade-school-math#dataset-details) | 原题是数字作答。仅从答案末行 `####` 后提取结果，人工或可复核算式核验单位、舍入和等值表达。先做对错成对的候选答案核验，保持同题家族。原始解题文本不能进入状态。不要重复导入带机器子问题的 `socratic` 版本 |
| [CMRC 2018 固定数据卡](https://huggingface.co/datasets/hfl/cmrc2018/blob/137f2c45a24275fb68f6961c4d357f46288886aa/README.md) · 中文阅读理解 | train 10,142，validation 3,219，卡片 test 1,002。卡片元数据与[作者 LICENCE](https://github.com/ymcui/cmrc2018/blob/master/LICENCE)均指向 CC BY-SA 4.0。卡片许可正文待补。中文维基段落须另核来源、归因和同方式共享条件 | 有条件候选。原题考查从篇章抽取答案，适合做语文阅读补充。核 `answer_start` 与原字串，保留所有同义正确答案，用同段同类型错误片段构造干扰项。多个答案均合理的记录不可硬转单选。按文章而非单题分割。[作者](https://github.com/ymcui/cmrc2018#cmrc-2018-public-datasets)另设隐藏测试与挑战集，公开卡片 test 不能代替官方测评 |

QASC 最容易在不改模型结构的前提下新增。其[固定版本文件元数据](https://huggingface.co/api/datasets/allenai/qasc/tree/a34ba204eb9a33b919c10cc08f4f1c8dae5ec070/data)给出 `data/train-00000-of-00001.parquet` 为 1,967,904 字节，LFS SHA-256 为 `b9a297b5ab55f1605c7682ffbb7042c26d7ecb9ff1e1aa5a820d4e791c8302d1`。这是上游声明，尚未实测本地文件。固定版本和文件摘要均应在后续独立整备时再读回。保留作者、来源链接、许可文本和派生修改说明，单独决定模型或派生数据的分发范围。

## 适合隔离评测或暂缓的来源

| 来源 | 处理建议 | 原因 |
| --- | --- | --- |
| [小米 CMATH](https://github.com/XiaoMi/cmath/tree/9fa13ef0b2d03f5a18c1ace7001248d3981d65ea) | 专用于中文数学诊断 | 数据 CC BY 4.0，源码 MIT。README 把首批 600 道定义为 dev，每年级 100 道，其他为 test。另 60 组干扰题每组含 1 原题和 5 个变体。不要拆开变体或用它们训练后宣称通过原测评 |
| [Belebele](https://huggingface.co/datasets/facebook/belebele) | 中英文平行阅读留出 | 数据卡为 CC BY-SA 4.0，各语言变体有 900 题，仅 test。选简中、繁中、英语同题，检查答题一致率、分词膨胀、最长输入和换序稳定性。122 个语言版本不能算作同等数量的独立问题 |
| [GAOKAO-Bench](https://github.com/OpenLMLab/GAOKAO-Bench/tree/6dbb24f8d8439041e5431c4c184a582182a6ce9c) | 保留测评边界，题面授权待核 | 2010–2022 年全国高考，1,781 道客观题、1,030 道主观题，覆盖语文、数学和英语。README 定位为测评，未据此获得第三方阅读材料、图片和试题训练许可。作文和开放式题无统一选项，不按单选处理 |
| [C³ 中文多选项阅读](https://github.com/nlpdata/c3/tree/1f41682ebb684d63afe7c583c8f38e137fc8a826) | 暂缓混训 | 具备 train/dev/test，含混合文体及对话。原作者[数据许可](https://github.com/nlpdata/c3/blob/1f41682ebb684d63afe7c583c8f38e137fc8a826/license.txt)仅限非商业研究 |
| [RACE 中国中学英语考试](https://huggingface.co/datasets/ehovy/race#licensing-information) | 暂缓混训 | all 配置为 87,866 / 4,887 / 4,934。high 和 middle 是组成部分，不能重复计数。数据卡列明仅限非商业研究，原文来自互联网，限制商业使用及派生。原始 CMU 页此次请求超时 |
| [C-Eval](https://github.com/hkust-nlp/ceval/tree/cba65ae93bcf189149ced9f66ae0c958201faed9#licenses) | 符合非商业用途时才考虑留出测评 | 数据明确 CC BY-NC-SA 4.0，代码 MIT。dev、val、test 都有评测用途。页面同时包含发布完整测试集的更新与早期隐藏标签说明，具体版本应逐项核验 |
| [OpenBookQA](https://huggingface.co/datasets/allenai/openbookqa) 和 [Math23K 镜像](https://github.com/SCNU203/Math23k) | 暂缓 | OpenBookQA 卡片许可 unknown，main 和 additional 各 4,957 训练条是相同题目的两种表示。[历史清单](corpus-source-coverage-2026-10-11.md)已记此风险。Math23K 镜像的仓库 MIT 标记无法单独证明原试题已获相同授权 |

## 中国大陆驾照题

[全国标准信息公共服务平台](https://std.samr.gov.cn/hb/search/stdHBDetailed?id=E424B54CA6246DD7E05397BE0A0A5C54)显示公安部主管的 GA 1026-2022《机动车驾驶人考试内容和方法》现行，2022-04-01 实施，代替 GA 1026-2017。[公安部交通安全综合服务管理平台](https://www.122.gov.cn/m/index/)列出交管 12123 和各地平台。这两处能帮助定位考试和主管机关，在本轮查到的页面中未找到官方题面、答案或插图用于训练的开放授权。

[GitHub 驾考题库检索](https://github.com/search?q=%E9%A9%BE%E8%80%83%20%E9%A2%98%E5%BA%93&type=repositories)前列包含抓取工具、来源不明题库和第三方应用导出。未采用这些题库。可优先联系有权授权的题库方，或依据核验过的现行公开法规另行原创文字情景题，标注地区、准驾车型、有效期、条款和版本。每道题需由领域审核者核对正确键，法规修改导致冲突时冻结旧版本。图像依赖题、视频题、选多项题及依赖“上图”的情景暂不送入现有文本单选头。对交通题的答案选择能力不能作为车辆控制或真实驾驶操作依据。

## 接入前要验证的内容

新增[隔离的 QASC 结构检查原型](../../tests/Sezika.QascChecks/README.md)。原始 JSONL 为嵌套题干和选项，不能直接传入上文的 Parquet。原型只向模型输入投影题干和候选，检查标签唯一性、答案键、选项规范化碰撞和 train/dev/test 重复。使用自写合成题完成 22 项检查，未核验真实题库，未接入训练。

1. **先隔离。** 仅选有明确训练切分及使用依据的原 train。验证每条的来源修订、许可、原始行摘要和字段。保留从原始题、选项 ID 到目标的映射及逐项排除账本。题库、开发题、封存题和模型分别绑定版本，报告原分母和可用分母。
2. **查交叉污染。** 将题干、选项集合、阅读材料、同一翻译家族、变体和数字模板做连通分组。先比对已有 17 源与外部留出题，再对新题分训练和验证。同题改选项顺序、翻译、正反答案构造不能跨集合。无法核实的重叠单独隔离，不宣称没有预训练污染。
3. **检查答案。** 确认唯一正确键、非空且无重复的选项、错别字和答案分布。交换选项后按语义 ID 核对，含“以上皆是”、组合序号、缺图和歧义答案的题单列。错误干扰项必须与正解在单位、数值或语义上确实不同。对数学题和语文阅读，改造成候选核验任务后分开报告，不能将选择正确答案等同于独立生成证明或写作文。
4. **独立比较。** 用项目 C# 离线处理和独立实验计划，对照原 17 源与逐个新增来源。保持 Civil Comments，比较同 GPU 时间下的旧来源宏平均交叉熵、BoolQ 正负类召回、选择位置偏差、分语言正确率与每秒有效原题数。仅达到来源及质量要求后再构建新版本训练清单。新增题目会改变抽样和优化器步数，不接旧游标。

## 检索范围及限制

补查时经浏览器完成 [Google 驾考开放题库检索](https://www.google.com/search?q=驾照考试+题库+开放数据+官方+试题+交通+笔试+答案+授权)，结果包括 California DMV 的中文示例和[台湾地区公路局笔试题库入口](https://www.thb.gov.tw/cl.aspx?n=12)。后者直接访问超时，代理返回防护页，未核实原题训练许可。地区法规、车型及时间版本需分别绑定，不能据此补充大陆考试答案。下文记录初次 HTTP 检索的局限。

另核 [Google Natural Questions](https://ai.google.com/research/NaturalQuestions/) 官网可达，静态页面为加载入口。[Google 官方仓库说明](https://github.com/google-research-datasets/natural-questions/blob/master/README.md)确认题目来自实际搜索，答案取自维基百科人工标注，支持长短答案及无答案场景。适合另行研究阅读理解和拒答，不属原生考试单选题。README 不同章节训练计数相差一条，宜以准确版本的原始清单为准。[仓库许可证](https://github.com/google-research-datasets/natural-questions/blob/master/LICENSE)为 Apache-2.0，问题和被引用的维基原文授权仍需分别核查。

GitHub 实查[高考试题](https://github.com/search?q=Gaokao%20benchmark&type=repositories)、[中文考试](https://github.com/search?q=Chinese%20exam%20dataset&type=repositories)、[CMATH](https://github.com/search?q=CMATH%20Chinese&type=repositories)、Math23K 和驾考仓库，再回到作者 README、许可、固定数据卡和主管部门核对。Google 查询使用 `site:gov.cn 机动车驾驶人考试 题库 科目一 公安 交管 12123 公开` 与 `site:github.com Chinese college exam English mathematics multiple choice datasets GAOKAO`。Google 首次直连失败，经单次代理请求返回 HTTP 200，但正文都只有跳转提示。没有采信 Google 摘要或将异常页面当作有效搜索结果。Bing 补充查询返回无关内容，未采用。上游卡片行数用于筛选，不代表已对问题、答案或文件完成验收。
