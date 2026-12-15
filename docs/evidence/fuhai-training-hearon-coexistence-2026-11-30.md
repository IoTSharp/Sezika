# 福海全量训练与 Hearon 共存核查

## 23:40 CPU 隔离与训练接续

Hearon 会话已把 GigaAM 和 HY-MT2 切换到复用原模型权重的独立 CPU 实例。该会话通过 Hearon 实测哈语文本翻译用时 3.64 秒，10 秒哈语音频识别并译中用时 8.03 秒，两项请求均返回 HTTP 200。

北京时间 23:40:46 独立回读，`hearon-gigaam-asr-cpu` 与 `hearon-hymt2-translation-cpu` 均为 `running`，Docker GPU 设备请求均为 `null`。`digisyn-hearon-gigaam-asr-1` 与 `digisyn-hearon-hymt2-gguf-translation-1` 均为 `exited`。训练卡可用显存恢复至 42,314 MiB，唯一计算进程仍为 Trainer PID 3864449，使用 6,440 MiB。协调器 PID 3481040，systemd 重启计数为 0。此次回读完成了同卡试跑的撤回。

公网与本机进度一致。23:40:42，第 24 段已保存 543,488 步。确认 GPU 上仅剩 Trainer 后再次从公网回读，23:41:57 已保存 543,744 步。协调器已独立校验 537,088 步，保留前驱 504,320 步，连续无进展计数为 0。全量目标为 14,592,720 步，第 24 段配置上限为 569,856 步。23:40 的近 30 分钟约 2.99 步/秒，采样窗口跨越 GPU 试跑与 CPU 切换。Hearon 的 8080 健康接口仍返回 HTTP 200。 [独立端口训练看板](http://211.149.170.42:18080/sezika-training/)

**第 25 段自然接续仍待实测。** 验收时回读同一协调器独立校验第 24 段最终四文件断点，确认第 25 段从该断点启动并新增保存点，同时确认训练卡上仅有第 25 段 Trainer，Hearon 的 CPU 识别与翻译仍可用。

## 2026-11-30 北京时间 23:27–23:28

| 项目 | 实测 |
| --- | --- |
| 全量训练 | 第 24 段，目标 14,592,720 步。23:27:26 看板显示 541,310 步、已落盘 541,184 步、调度器已独立校验 537,088 步。23:28:07 新一轮断点 541,440 的语料游标已写入磁盘 |
| 训练基线 | 看板历史接口的最近估算为 4,096 步 / 1,410 秒，约 2.90 步/秒。相邻两个断点写入间隔 79.3 秒，约 3.23 步/秒 |
| 进程 | 调度器 PID 3481040，执行器 PID 3864356，Trainer PID 3864449 |
| 显卡 | 唯一可见 GPU 为 RTX 4090，驱动报告总显存 49,140 MiB、已用 6,447 MiB、可用 42,314 MiB。Trainer 是唯一可见计算进程，占用 6,440 MiB，采样时 GPU 利用率 100% |
| 主机 | 112 个逻辑 CPU，约 53.1 GiB 可用内存，无 swap，1 分钟负载 2.03。近 30 分钟内核日志查询未发现 Xid 或主机 OOM |
| Hearon | `digisyn-hearon.service` 保持活动，`5237/health` 返回 200，单次本机请求约 80 ms |
| 推理后端 | Hearon 选用 `gigaam-recognition`、`hy-mt2-30b-translation` 和 `tomur-chat`。Tomur 单元和两个对应容器均停用，5137、8003、8001 本机端口拒绝连接。两个容器当前配置可访问所有 GPU |

## 公网入口切换回读

主会话已开放 18080。独立回读确认看板、`board.js`、`board.css`、`status`、`telemetry` 和 `training-history` 均返回 200。该次回读看到第 24 段的 541,696 步已保存，调度器已独立校验 537,088 步。8080 的 Hearon 健康接口同样返回 200。 [福海 GPU 训练](http://211.149.170.42:18080/sezika-training/)

北京时间 23:34 二次回读。8080 健康接口仍返回 JSON，旧训练页面及旧状态路径均返回 Hearon SPA 的 HTML。18080 返回 Sezika 页面及训练状态 JSON。

## 第 24 段同卡试跑与当时的撤回预算

北京时间 23:31:56，GigaAM 和 HY-MT2 容器已启动。23:34:31 的 GPU 复测显示 Trainer PID 3864449 占用 6,440 MiB，GigaAM PID 3899281 占用 1,520 MiB，HY-MT2 PID 3901979 占用 31,122 MiB。整卡可用显存为 9,664 MiB，GPU 利用率采样为 98%。现行调度器 PID 3481040 未重启，近 15 分钟的内核日志查询未见 Xid 或主机 OOM。看板的业务服务字段记录协调器上一次管理动作，仍显示暂停。推理请求和时延由 Hearon 会话验收。

23:36:01 又保存到 542,720 步。此时 GPU 可用显存为 9,528 MiB，两个推理进程仍在。即使回收 Trainer 当时使用的全部 6,440 MiB，可用显存也低于新段准入要求的 24 GiB。

23:34:26 的状态接口显示第 24 段已运行且保存到 542,464 步，距上限 569,856 步还差 27,392 步。当时看板近窗为 5,376 步 / 1,791 秒，约 3.00 步/秒，推算第 25 段约于北京时间 12 月 1 日 02:06 开始。最近 3 小时已连续观测到的同段约 5 分钟窗口中，最快约 3.59 步/秒。以 5 步/秒留速率余量，估算较早轮换时间 01:05，再留 20 分钟用于请求排空、撤回与检查。**按 00:45 或进度达到 563,856 步两者中先到者完成撤回，现网请求测完即可提前释放。** 这是根据当前阶段推算的预算。若当前段异常退出、出现提前停止信号或进度加快，应立即重新判断撤回时机。

主会话完成推理排空后，停用或迁走在该卡建立 CUDA 上下文的 GigaAM、HY-MT2 及后来启动的其他推理进程，并回读 GPU UUID 对应的计算进程。在第 24 段内只应看到原 Trainer，在第 24 段退出后训练卡应空闲。Docker 暂停会保留显存与 CUDA 上下文。第 25 段须实际启动，调度器须完成第 24 段四文件断点独立校验，并回读第 25 段新增保存点。

## 调度器对服务的影响

现行 systemd 启动参数包含 `--manage-fuhai-gpu-services`。调度器启动时处理完遗留分段和断点，随后停止 `tomur.service`、`digisyn-hearon-hymt2-gguf-translation-1`、`digisyn-hearon-gigaam-asr-1`。服务启停调用按固定单元和容器身份执行。现网两个 CPU 容器使用独立身份。普通分段之间只有断点接续与 GPU 检查。调度器离开任务时，除返回 `resuming` 的瞬时探测失败外，会在通过 GPU 检查后尝试恢复上述三个服务并读取四个健康接口。旧首段 `worker` 也在退出时尝试恢复三项服务。两套协调器均只读取 Hearon 主服务状态。

当前段进入训练前已通过 GPU 准入。下一段启动前，调度器 `RunStage` 和 Tooling `task resident` 均检查固定 GPU 无计算进程。终点独立验证有同样的空闲检查。运行中服务若占用这张卡，下一段会因 `Pinned GPU has an unrelated compute process.` 退出。该退出码为 2，现有服务设置 `RestartPreventExitStatus=2`。Tooling 还按固定计划检查可用显存至少 24 GiB，长序列实际占用可能高于本次采样。

源码入口见 [全量调度](../../tools/Sezika.TrainingMonitor/FullTrainingWorker.cs)、[服务启停和 GPU 检测](../../tools/Sezika.TrainingMonitor/FullTrainingRuntime.cs)、[训练执行器准入](../../tools/Sezika.Tooling/Tasks/ResidentController.cs) 和 [首段调度](../../tools/Sezika.TrainingMonitor/TrainingWorker.cs)。

## 切换前评估的部署选项

1. 保留当前训练段和固定 GPU。推理可以部署在独立 GPU、独立机器或福海 CPU。GigaAM 的代码支持 `GIGAAM_DEVICE=cpu` 和 `GIGAAM_REQUIRE_CUDA=0`，CPU 路径使用 FP32。CPU 容器配置也要去掉 GPU 设备请求。Tomur 支持 `runtime.accelerator.preference=cpu`。旧 HY-MT2 GPU 容器以 `--n-gpu-layers all` 启动，Q8 文件约 29.8 GiB。CPU 部署需核镜像兼容性、零 GPU 层、启动内存峰值和实际翻译延迟。
2. 按 Hearon 实际依赖逐个恢复推理后端。每次完成健康探测及有代表性的实际推理请求，记录首个请求与预热后延迟、GPU PID 和占用、主机内存、OOM/Xid、训练步数和新增断点。若出现训练速率持续下降、OOM 或后端超时，回退本次新增服务或路由，再确认训练推进。
3. 当前调度器可以跨自然分段保持运行，隔离后的端点由 Hearon 接入。若要解除训练对同机推理的生命周期管理，使用现有的不带 `--manage-fuhai-gpu-services` 的启动方式。在计划交接窗口预备配置，使用运行根 `STOP` 让旧协调器完成当前段的安全保存与独立读回后退出。旧实例的退出路径可能尝试启动三个原服务，确认其退出结果、训练卡空闲及最新四文件断点后，方可移开本次 STOP、按新配置启动，随后确认新段推进与新增断点。阶段目录内的 STOP 只推动分段接续，协调器会按原参数继续；直接重启会取消正在运行的命令。
4. 看板路由切换后，从公网回读页面、静态资源、`status`、`telemetry`、`training-history` 及 Hearon 原端口。用切换前后协调器和 Trainer 身份、看板状态更新时间与新增保存点核对训练连续性。

共享主机、FRP 与推理服务配置由主会话写入。本轮观察只读公网和主机状态。
