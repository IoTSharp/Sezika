# 正大 Windows 原生训练路径

这条路径把训练器、CUDA Driver 绑定和训练状态目录放在 Windows 本地 NTFS 上运行。训练命令直接启动 `win-x64` C# apphost，不经过 WSL2、`\\wsl$`、`/mnt/*`、Docker 或 Linux shell。

`src/Sezika.Cuda/CudaNative.cs` 在 Windows 通过静态 `LibraryImport("nvcuda")` 解析 `nvcuda.dll`。NVIDIA 驱动属于主机驱动组件，Sezika 不重新编译 NVIDIA 驱动，也不引入 C++ bridge。模型算子仍由 C# kernel 在构建期生成 PTX，运行时通过静态 C# CUDA Driver 绑定执行。

## Windows 发布物

在 Windows PowerShell 7 中执行。每次构建都要把实际 SDK、RID、发布物 SHA-256 和 GPU 读取结果保存到本轮任务证据目录。

```powershell
$dotnet = 'C:\Program Files\dotnet\dotnet.exe'
& $dotnet publish tools/Sezika.RepositoryTrainer/Sezika.RepositoryTrainer.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishAot=true -p:StripSymbols=true -p:IlcMaxDegreeOfParallelism=2 `
  --disable-build-servers -m:1 -p:UseSharedCompilation=false `
  -o 'C:\ProgramData\Sezika\fuhai-runner-win-x64'

& $dotnet publish tools/Sezika.Tooling/Sezika.Tooling.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishAot=true -p:StripSymbols=true -p:IlcMaxDegreeOfParallelism=2 `
  --disable-build-servers -m:1 -p:UseSharedCompilation=false `
  -o 'C:\ProgramData\Sezika\fuhai-tooling-win-x64'

& $dotnet publish tools/Sezika.TrainingMonitor/Sezika.TrainingMonitor.csproj `
  -c Release -r win-x64 --self-contained true `
  --disable-build-servers -m:1 -p:UseSharedCompilation=false `
  -o 'C:\ProgramData\Sezika\fuhai-monitor-win-x64'
```

训练器和工具使用 Native AOT 发布。训练看板先使用 self-contained Windows apphost，待 ASP.NET trimming/AOT 另行验证后再改变发布模式。

## 原生 worker 请求

`Sezika.TrainingMonitor.exe windows-native-worker <request.json>` 只接受本机 Windows `.exe`，并拒绝请求中的 WSL、Docker、Linux 路径和 `libcuda.so`。状态文件必须位于同一个本地训练根目录下。

正式运行使用同一进程托管训练和看板。

```powershell
& 'C:\ProgramData\Sezika\fuhai-windows-native\integrated\Sezika.TrainingMonitor.exe' `
  windows-native-host `
  'C:\ProgramData\Sezika\fuhai-windows-native\stage-000001\request.json' `
  --urls 'http://127.0.0.1:18081' `
  --TrainingDisplayName '正大 A6000 GPU 训练' `
  --TrainingDisplaySubtitle 'NVIDIA RTX A6000' `
  --GpuDisplayName 'NVIDIA RTX A6000' `
  --HostTelemetryGpuUuid 'GPU-<uuid>' `
  --HostTelemetryNvidiaSmi 'C:\Windows\System32\nvidia-smi.exe'
```

这个模式由同一个进程启动 trainer、原子写入 status、维护 timeline 和提供 HTTP 页面。页面的 `/status`、`/training-history` 和资源接口读取当前 request 对应的训练状态。

下面是单阶段请求的结构。`Arguments` 绑定一条已经固定 plan、profile、输入和断点身份的 C# `RepositoryTrainer.exe` 命令。

```json
{
  "executable": "C:\\ProgramData\\Sezika\\fuhai-runner-win-x64\\Sezika.RepositoryTrainer.exe",
  "workingDirectory": "C:\\ProgramData\\Sezika\\fuhai-windows-native\\stage-000001",
  "statusFile": "C:\\ProgramData\\Sezika\\fuhai-windows-native\\stage-000001\\status.json",
  "arguments": [
    "train-corpus",
    "--plan", "C:\\ProgramData\\Sezika\\fuhai-windows-native\\plan\\run-plan.json",
    "--output", "C:\\ProgramData\\Sezika\\fuhai-windows-native\\stage-000001\\training",
    "--profile", "C:\\ProgramData\\Sezika\\fuhai-windows-native\\profile\\profile.json",
    "--stage-updates", "32768",
    "--gpu-uuid", "<A6000_UUID_32_HEX>",
    "--resident", "true",
    "--stop-file", "C:\\ProgramData\\Sezika\\fuhai-windows-native\\stage-000001\\STOP",
    "--checkpoint-every", "256",
    "--timeout-seconds", "5700",
    "--resume", "C:\\ProgramData\\Sezika\\fuhai-windows-native\\previous\\checkpoint-0013300176"
  ],
  "stageEnd": 1332992,
  "global": 14592720,
  "timeoutSeconds": 5800,
  "executableSha256": "<64_HEX_SHA256>"
}
```

启动方式如下。

```powershell
& 'C:\ProgramData\Sezika\fuhai-monitor-win-x64\Sezika.TrainingMonitor.exe' `
  windows-native-worker `
  'C:\ProgramData\Sezika\fuhai-windows-native\stage-000001\native-request.json'
```

固定全量接续使用 `full-worker`。Windows 模式传入 `windows-native`，不要传 `--manage-fuhai-gpu-services`。协调器会复用同一套 plan、profile、四文件断点和 `Sezika.Tooling.exe task resident` 合同，逐阶段在本地 NTFS 运行。它不会调用 `systemd`、Docker 或 `/proc`。

```powershell
& 'C:\ProgramData\Sezika\fuhai-monitor-win-x64\Sezika.TrainingMonitor.exe' `
  full-worker `
  'C:\ProgramData\Sezika\fuhai-windows-native' `
  'C:\ProgramData\Sezika\fuhai-windows-native\status.json' `
  'C:\ProgramData\Sezika\fuhai-windows-native\resident-template.json' `
  'C:\ProgramData\Sezika\fuhai-windows-native\prepare-template.json' `
  'C:\ProgramData\Sezika\fuhai-windows-native\predecessor.json' `
  windows-native
```

`resident-template.json` 中的 `BrokerExecutable`、`TrainerExecutable` 和 `NvidiaSmiExecutable` 必须分别指向 Windows `Sezika.Tooling.exe`、`Sezika.RepositoryTrainer.exe` 和 `nvidia-smi.exe`。resident payload 由 `Sezika.Tooling` 的现有 C# Windows Job 生命周期执行器登记和回收，安全保存仍由 trainer 消费 `STOP` 文件完成。单阶段 `windows-native-worker` 适合本地小范围探针，正式全量接续使用 `full-worker`。

看板启动时设置 `HostTelemetryGpuUuid=GPU-<uuid>` 和 `HostTelemetryNvidiaSmi=nvidia-smi.exe`。Windows 主机的 CPU 采样使用 `GetSystemTimes`，内存采样使用 `GlobalMemoryStatusEx`。未提供 GPU UUID 时，GPU 曲线保持空值，避免误采样另一台设备。

worker 每 10 秒最多更新一次状态文件，遇到 checkpoint 或阶段结束立即更新。它不把训练标准输出完整复制到磁盘，失败时只保留最多 64 KiB 的错误回执。进程取消、超时和退出码都会写入状态，拥有的 Windows 进程树会在终止路径回收。

## 正大执行顺序

1. 在 Windows 本地数据盘创建新的训练根目录，并把 plan、profile、语料、底座和四文件断点放在同一 NTFS 根下。
2. 用 `nvidia-smi.exe` 读取型号、驱动、显存、UUID 和当前计算进程。再用 Windows `win-x64` `RepositoryTrainer.exe profile-corpus` 生成本轮 A6000 profile。旧 Linux/WSL2 profile 不作为新 Windows profile 的替代品。
3. 独立核对 profile 的完整 8192 形状、输入身份、PTX/ABI、显存峰值和 profile SHA，再启动第一阶段 `train-corpus`。
4. 每个阶段只从上一阶段完整四文件 checkpoint 恢复。阶段结束先验证四文件和 cursor，再决定是否回收更早的 tensor 文件。
5. 全局更新达到固定分母后，用新的 Windows 进程独立加载和验证最终包。训练完成、模型质量、概率校准、AOT 性能和发布仍分别验收。

## 磁盘边界

Windows 原生路径消除了 WSL2 VHDX、9P 映射和跨环境路径转换的额外开销。它不能取消恢复合同要求的落盘。每个安全断点仍必须写入 `weights.safetensors`、`moments.safetensors`、`checkpoint.json` 和 `corpus-cursor.json`，并进行 SHA-256 读回。实际收益要用 Windows 本地数据盘的 checkpoint 写入耗时、吞吐和剩余空间记录，不能直接把“没有磁盘读写”作为结论。

正大 A6000 的 Windows profile、恢复训练、独立读回和资源回收在本文件建立后仍是 `NOT_RUN`，直到目标主机使用这些 `win-x64` 发布物产生新的证据。当前本机构建与 tiny worker 回执见[构建证据](evidence/windows-native-training-2026-12-08.md)。
