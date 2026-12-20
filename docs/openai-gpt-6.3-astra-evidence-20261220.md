# GPT-6.3 Astra 官方文档核验

本记录用于保存本次对 OpenAI 官方资料的核验结果。它不改变 Sezika 的推理架构、模型来源或训练授权，也不把 OpenAI 模型嵌入 Sezika。

核验时间为 2026-12-20 11:58:42 +08:00。官方站点直连时 `robots.txt` 返回 403，本机按规则通过 `http://127.0.0.1:7890` 使用 PowerShell 7.6.9 重新请求。Markdown 页面曾成功返回，后续请求偶发进入 Vercel Security Checkpoint，因此以下内容以成功取得的官方页面为依据，动态页面状态仍需在使用时复核。

## 官方来源

- [GPT-6.3 Astra 迁移与提示指南](https://developers.openai.com/api/docs/guides/latest-model/gpt-6.3-astra.md)
- [GPT-6.3 Astra 模型页](https://developers.openai.com/api/docs/models/gpt-6.3-astra.md)
- [推理指南](https://developers.openai.com/api/docs/guides/reasoning.md)
- [OpenAI 官方文档索引](https://developers.openai.com/llms.txt)

## 与 Codex 配置和提示维护有关的结论

- 模型 ID 为 `gpt-6.3-astra`。从 `gpt-6.2-astra` 迁移时，官方建议先只替换模型 ID，并保留大多数工具、设置和推理努力等级，然后用代表性任务做 robust evals。
- GPT-6.3 Astra 支持 `low`、`medium`、`high`、`xhigh` 和 `max` 推理努力等级，省略时默认 `medium`。它支持 Fast mode，不支持 Pro mode 或 Ultrafast mode。
- Responses API 中若原配置使用 `service_tier: "ultrafast"`，应改为 `"fast"` 或省略以使用项目默认层级。Agents API 的已保存 agent 或现有 session 需要在同一更新请求中同步修改 service tier。
- Persistent reasoning 使用 `reasoning.experimental.persistent.deadline`，最长 24 小时。它不能与固定 `reasoning.effort` 同时使用，长任务官方建议配合 background mode。它不支持 Conversations API、Responses API 的 `truncation` 参数或 Responses API multi-agent 模式。
- 提示维护建议从现有提示开始，逐项删除宽泛的格式、编码风格或前端设计要求，保留确实影响结果的约定和输出格式。长任务应定义验收方式，允许在任务范围内更换受阻方法，并报告阻碍与进度。

这些结论只适用于明确使用 OpenAI API 或 Codex 产品的任务。Sezika 的 C#/.NET 10、Native AOT、C# 算子、数据许可和训练证据规则仍以根 `AGENTS.md`、`ROADMAP.md` 和实际证据为准。
