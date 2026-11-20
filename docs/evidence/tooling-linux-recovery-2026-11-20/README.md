# Linux 恢复与 SSH 回环（2026-11-20）

Ubuntu 新 boot 为 b49cfc06-6a77-4816-8744-0b1d516d1318。当前 SDK 为 10.0.115，git-lfs 为 3.4.1；项目没有锁定 SDK。Sezika.Tooling、SshFixture、RemoteTool 的 Debug 构建均为 0 warning/0 error。

Linux SSH fixture case1–8 在新 boot 串行通过，状态均为 PASS_actual_Csharp_loopback_ssh_sftp_case，请求数为 120、51、121、52、1、92、36、36，剩余句柄均为 0。旧 Windows 证据没有被重标；这些是新的 Linux 回环回执。

native9 先生成 Linux NativeAOT RemoteWorker（16,740,760 bytes，SHA256 b6c134...f7e87e24），再生成 self-contained JIT ProcessFixture payload（192 个完整运行时文件）。第一轮真实 RemoteDispatch 因 JIT controller 被误作 broker 而失败；最小修复将 native fixture broker 绑定到 SHA 固定的 NativeAOT worker，随后 case9 实际通过，481/512 SFTP frames、句柄 0，RemoteDispatch 与完整 receipt/readback 均 PASS。前两个候选的发布形态失败仍保留：一个缺少 Linux executable，一个把 NativeAOT payload 错用为 SelfContainedDotnet bundle。

原 native9 历史 FAIL（511 个非 INIT 加 1 个 INIT 耗尽 512 帧）保持不变。当前 Linux native9 已在修复后的 broker 绑定下通过；这只闭合当前 Linux native9 回环范围，不覆盖 crossOS、四份 production capture、服务器/GPU/教师/训练/发布，后者仍为 NOT_RUN。

Linux 同一 101 caller 请求的 inventory review 真实回执为 466 条分母、Ready=0、ReviewRequired=282、Unknown=184、CallerScopeDeclaredComplete=false、exit1；Windows 与 Linux 的差异来自路径/资源可读性，均保持未闭合。

完整 case 回执、native9 失败回执和 Linux inventory report 保存在本目录。旧 Ubuntu 临时目录仍不恢复、不重建旧路径；当前新任务根独立保存。
