# 借算 2.4 远端文件任务试验

本工具只使用已授权的 LAR 文件通道。原配对继续使用现有 SSH 入口和服务器内部的 Unix 域套接字，无需新增端口或改动服务器公钥。借算没有获得远程命令权限。机主在提供端启动程序并确认每一轮。双机文件试验和桌面版 JS24 实时中继分别验收。

## 日志只回借用端

当前提供端没有日志框。窗口显示任务类别、资源条件、授权、停止按钮和简短状态。界面不输出设备采样、摘要、时间线、服务响应、路径或错误堆栈。只读检查也要单独授权，打开窗口不会自动检测或派发计算。

本轮详细记录在内存中汇总。完成、拒绝或停止后，以发起端本轮公钥封装的 AES-GCM 密文保存为 `.jlg`。日志和图像分别绑定请求与用途，传输使用已配对的 LAR 通道。发起端主动收取并解密，私钥只在本轮接收进程中持有。进程崩溃或磁盘写入失败可能导致缺少回执，未收回日志时不得认定验收通过。

| 位置 | 可能留存的内容 |
| --- | --- |
| 提供端 | EXE、可还原合成矩阵的 `.jsq`、`.cpu.jsb` 或 `.cuda.jsb` 返回包、加密图像数据 `.render.jri`、加密日志 `.jlg`、空实验目录。写入中断可能留下 `.partial` |
| 借用端 | `work/FileLab-…` 包含本机记录、解密的 `.jlg.txt`、结果、复验文件和本地 ComfyUI 成图。LAR 的 Inbox 和 Outbox 有传输副本 |
| 其他位置 | Windows、驱动和连接软件可能留下日志或缓存。借算不清理这些记录 |

任务文件名、文件大小和时间仍可见，矩阵结果包还带有设备及执行时长等回执字段。机主能控制提供端主机和进程，不能将此机制视为机密计算。当前工具只接收固定合成数据，禁止把私人数据放进合成任务包。清理只限本轮受控缓冲和临时密文。

## 准备与授权

Windows x64 和 .NET Framework 4.8。未连接通道时可在仓库根目录执行 `.\tools\FileLab\Check-Pair.ps1`，只做本机双进程和拒绝路径测试。指定 `-LocalCuda` 会增加本机四批 CUDA 和一轮真实图像计算。独立本机测试构建允许 8 GiB 4060 Laptop 在空闲显存超过 6 GiB、内核活动不超过 5%、温度低于 65°C、功耗低于 40 W 时测试。这个小卡分支不编入发送给提供端的程序。

```powershell
$channel = Read-Host '已配对的 LAR 工具目录'
.\tools\FileLab\Start-Trial.ps1 -ChannelDir $channel
```

发起端先在本机验证 CPU 任务，再启动最多等待 45 分钟的接收进程。发起端只将提供端 EXE 和同名合成请求传到已授权的测试目录。每轮文件名前缀不同，不覆盖旧文件。到期后请勿用旧请求重算。

在提供端打开本轮 EXE。选 CPU、CUDA 小批计算、CUDA 图像计算或设备检查。需要与现有任务并行时，明确勾选「余量借用」。分别授权操作和清理，点「开始本轮」。停止按钮只影响借算本轮，切换类别和每轮结束都重置授权。每类成功结果只生成一次。

## GPU 条件

默认空闲模式要求无计算上下文，内核活动时间不超过 5%，空闲显存超过 80% 且超过 4 GiB。余量模式适用于已明确授权的单张 NVIDIA 显卡，允许其他上下文存在。设备读数异常时停止。预检连续采样三次，派发前再复查。每次须至少空闲 12 GiB，低于 75°C 且功耗低于 180 W。这些是测试版的准入条件。程序不改变驱动设置，也不能将 GPU 隔离成固定比例。

4 批矩阵计算使用独立低优先级进程，共享时批间等待约一秒，批内小块间隔 10 ms。图像以 28 个条带执行，共享时条带间暂停 15 ms。工作进程 CPU 上限 5%，提交内存上限 1 GiB，主任务超时 120 秒。显存读数可能错过短时峰值。并行执行仍可能影响原有任务。

## 接收和独立复核

在接收进程结束前，用同一轮工作目录运行对应动作。只取回已经存在的结果。

```powershell
$folder = Read-Host '本轮 work/FileLab-… 完整目录'
$params = @{Folder=$folder;ChannelDir=$channel}
.\tools\FileLab\Link.ps1 @params -Action List
.\tools\FileLab\Link.ps1 @params -Action Logs
.\tools\FileLab\Review.ps1 @params -Device CUDA
.\tools\FileLab\Link.ps1 @params -Action Render
python .\tools\FileLab\verify_field.py $folder
```

CPU 用 `-Device CPU`。重复调用 Logs 只收取未下载的记录。每份回传包核对长度、SHA-256 和接收回执。矩阵独立校验全量 8,192 个浮点值。图像在借用端按轮次重新计算每个采样点进行逐像素比对。完整复算属于验收成本。

借用端也可执行 `.\tools\FileLab\Receive-Trial.ps1 @params -WaitSeconds 60`，按 5 秒间隔在指定时间内收取当前轮的新日志和结果。省略等待参数时只检查一次。它只接收本轮固定类型的文件，不在提供端启动计算。图像复算需要 Python、NumPy 和对应的提供端日志。图像先于日志抵达时，待日志可用后重跑同一命令。

**中断后重跑接收**。脚本合并当前轮的远端列表、本地包和已有下载记录。已完成下载但尚未复制的包可从 Inbox 恢复。已有包会重新核对唯一的下载记录、长度和 SHA-256，检查 `owner.log` 中对应的 `RECEIVED` 或 `VERIFIED`，再对矩阵或图像做独立复算。缺失、冲突或损坏时停止，不覆盖也不重复下载。单独的 `Link.ps1 -Action List` 仍只列远端。

运行 `.\tools\FileLab\Receive-Trial.ps1 @params -LocalOnly` 可以只复核当前轮已有文件，接收进程正常退出后脚本自动进入该模式。保留原工作目录、传输记录和 Inbox。若私钥已经随进程退出，只有尚未解密的密文时无法完成核验。不要用新一轮的结果或回执填补缺口。

接收前会按请求摘要生成的精确文件名前缀核对 Inbox，只检查当前轮的矩阵、图像和日志包。即使其他结果都已通过，若某包在 GET 成功后、写入 `transfers.jsonl` 前中断，脚本也会明确报告缺少唯一下载回执并停止。保留原文件和已有记录供核查，脚本不会推测下载证据或再次下载。

运行 `.\tools\FileLab\Check-Pair.ps1 -ImageReplay` 可在本地复现这个边界。测试使用 CPU 合成 640 × 448 数值场，真实封装、解密，借助 Python 和 NumPy 逐像素复算。随后验证没有回执的同轮 CUDA 包会被拒绝，其他轮次文件被忽略。此参数不启动 GPU 或连接远端。

## 本地 ComfyUI 出图

提供端只执行借算内置的 CUDA Julia 集计算，无需安装 ComfyUI、Python、模型或额外服务。请求中没有供发送方指定程序、脚本、工作流或下载链接的接口。

借用端使用已有 ComfyUI 的 Python 环境运行以下命令。脚本校验图像和日志，再将数值场映射为 RGB 张量，调用 ComfyUI 的 ImageScale 和 SaveImage 节点。全程离线 CPU 模式，不启动服务器，不写入 ComfyUI 安装目录。最终 PNG 保存在本轮工作目录的 ComfyUI 子目录。该路径验证程序化渲染，未接入扩散采样或分布式训练。

```powershell
$python = Read-Host '借用端 ComfyUI 对应的 python.exe'
$comfy = Read-Host 'ComfyUI 源码目录，含 nodes.py'
& $python -s -B .\tools\FileLab\comfy_finish.py $folder $comfy
.\tools\FileLab\Link.ps1 @params -Action Finish
```

Finish 只结束本地接收和临时密钥生命周期，不会停止 LAR。旧版的远端 ComfyUI HTTP 适配器未编入当前提供端。默认构建使用仓库中的 PTX 源码。若本地生成了可选的 sm_89 模块，构建时会一并嵌入。内置 CUDA 源码位于 Field.cu 和 src/layer.cu。用 `python tools/compile_cuda.py <含 CUDA 13 NVRTC 和 nvJitLink 的目录> --filelab` 离线生成图像版 PTX 和 sm_89 模块。

初次传输见 transfers.jsonl。Review 的 activeMs 是矩阵任务的上传、提供端计算、返回包下载以及解密保存之和，不含程序部署、授权、资源预检、人工等待、额外日志和独立复算。需要单独测量先前结果的重复下载时可使用 Measure-Return.ps1。

## 复验和传输计时

已完成 CUDA 矩阵和图像两轮并在借用端出图后，可以离线核对记录。需要 Python 和 NumPy。独立矩阵复算与回传记录核对分开运行。

```powershell
python -B .\tools\FileLab\check_return.py $folder
python -B .\tools\TwinLab\verify_results.py (Join-Path $folder 'results-cuda') 4
```

需要测下载波动且文件通道仍在线时，可以只读复取已核验的返回包。每次在本机 Inbox 生成一份独立密文，计时写入本轮 `return-*.json`。不会触发重算。每次分别记录 status 和 get 耗时。重新运行 `check_return.py` 会核对复读记录并给出中位数。提供端必须保留对应的密文，借用端必须保留首次接收文件、传输记录及回执。

```powershell
.\tools\FileLab\Measure-Return.ps1 @params -Device CUDA -Count 3
.\tools\FileLab\Measure-Return.ps1 @params -Device Render -Count 3
```
