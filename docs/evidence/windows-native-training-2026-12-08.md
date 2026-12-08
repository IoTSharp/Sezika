# 正大 Windows 原生训练路径构建证据

日期为 2026-12-08。当前工作树在 Windows PowerShell 7.6.10 下使用 .NET SDK 11.0.100 生成 `win-x64` 发布物。项目 `global.json` 没有锁定 SDK，本证据记录实际工具身份。

## 构建与入口回归

| 组件 | 发布模式 | 产物 | 字节数 | SHA-256 | 运行时文件 |
| --- | --- | --- | ---: | --- | --- |
| `Sezika.RepositoryTrainer` | self-contained Native AOT | `.artifacts/windows-native-training-20261208/runner-aot/Sezika.RepositoryTrainer.exe` | 8,457,216 | `5ede42dd0af494a3938aa2990150f17985bdbea0ba1fbdd697413df60885d805` | 无 `coreclr.dll`、无 runtimeconfig |
| `Sezika.Tooling` | self-contained Native AOT | `.artifacts/windows-native-training-20261208/tooling-aot/Sezika.Tooling.exe` | 16,574,976 | `94a1ff62485a4c663322d11d10753b86569a7a570e0a852fbecd12bad62762f7` | 无 `coreclr.dll`、无 runtimeconfig |
| `Sezika.TrainingMonitor` | self-contained `win-x64` apphost | `.artifacts/windows-native-training-20261208/monitor-3/Sezika.TrainingMonitor.exe` | 162,816 | `95d176b54e8fa0aacbb63cf36e012c122a597d39a05e852df40c9c02becde77a` | 包含 `coreclr.dll` 和 runtimeconfig |

`RepositoryTrainer.exe help` 与 `Sezika.Tooling.exe --help` 均退出码 0。训练 monitor 的 `windows-native-worker` tiny smoke 使用 AOT trainer 的 `help` 参数启动、写出 `partial` 状态和有界错误回执后退出码 2，说明请求校验、进程启动、状态落盘和非完整阶段语义均接通。

三项源码项目的 Release build 均为 0 warning、0 error。当前没有在本机 GPU 上执行真实 profile 或训练。

## 实测边界

当前证据覆盖 Windows 编译、Native AOT 产物身份、help 入口、Windows 原生 worker tiny smoke 和编译期 CUDA Driver 引用。正大 A6000 的型号、UUID、驱动、完整 8192 profile、恢复训练、四文件断点独立读回、资源回收、吞吐、长稳和磁盘写入收益仍为 `NOT_RUN`。看板端口 smoke 受执行环境的 Windows 端口策略拒绝，进程已按准确 PID 回收，该阻断不改变编译和 worker 结果。
