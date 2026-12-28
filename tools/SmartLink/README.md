# 借算 2.4 文件任务的自动选路

这个入口用于已配对、已授权的单向模型密文上传。它保留 LAR 的文件权限及 SSH 入口。没有获准的直连参数时，发送端只走原 LAR。不会在后台发现新节点，不向公共网络发布模型，不调整路由器、系统计时精度、防火墙或 SSH 服务。当前为独立 Python 入口，未替换桌面版实时中继。双机直连速率待验。

## 可以直接运行的离线检查

使用 Windows x64 和 Python 3.12。在项目根目录运行。首次安装仅在本工具目录的独立虚拟环境中进行，依赖从 PyPI 获取。回环测试拒绝外部套接字及子进程。只读核对无需访问密钥。

~~~powershell
Set-Location -LiteralPath .\tools\SmartLink
.\setup.ps1
$py = '.\.venv\Scripts\python.exe'
& $py -I -B -W error::ResourceWarning test_link.py
& $py -I -B bench.py --repeat
& $py -I -B bench.py --repeat --baseline
$state = Read-Host '已有分块清单与回执目录'
& $py -I -B link.py audit --state $state
~~~

`bench.py` 用同进程内的两个端点、真实回环套接字与临时磁盘，按路径逐一预热四次，再逐块传输 32 MiB 的合成数据。默认一块，指定 `--repeat` 时三块。传输计时从发送密文算到对端落盘、重读和确认，另行解密后核对原文摘要。基线使用相同的 Selector 事件循环和默认时钟。用量最高时请预留 1 GiB 临时空间。测试不占用生产 LAR。基准只反映本机传输开销。

## 选路规则

1. 双方本地选定同一份清单和相同有效期。清单限定一个任务、单向上传、分块名、密文长度和 SHA-256。借用端保管模型解密凭据，接收工具无需模型密钥。提供端文件夹限定在已批准的 TEMP(Data transmission) 任务子目录。
2. 双端通过现有经双向认证的文件通道交换一次性 X25519 **公钥**。候选地址、ICE 凭据、临时 QUIC 证书及控制消息以本轮派生密钥加密，绑定清单和用途。私钥只存在于进程内。双方必须信任已经配对的设备和本地任务目录，禁止允许其他用户写入该目录。
3. 在双方明确指定的本机地址上使用临时端口。默认无候选、无 STUN、无 UPnP、无公网 TCP 监听。仅当双方提供对应候选并通过地址核对和加密握手后才测速。ICE 运行在指定 UDP 套接字上，QUIC 使用选中的端点，校验本轮证书。可信私网 TCP 使用独立的 AES-GCM 消息保护。
4. 同方向的每条候选和 SSH 交替发送四份 512 KiB 随机样本，首份预热，取后三份中位数。SSH 以 LAR 的 SAVED 刷盘和回读回执为准。直连也要刷盘、回读并确认。一次完整比较会在 SSH 路径留下约 2 MiB 随机样本。测速失败线路不参与选择。公开底模源的回执不计入借用端上行。
5. 以剩余量、近期实测速度和候选建连余量估算耗时。在原线路基础上至少节省 20% 且至少节省 1 秒才切换，切换只发生在块边界。成功传输两份至少 512 KiB 的正式块后，以最近最多三块的中位速度重新评估。不同方向独立。本版只优化上传。
6. 端到端提交沿用原有模型密文。接收方固定清单、校验长度及密文哈希，独占新建临时文件，刷盘后回读，拒绝覆盖。借用端核对回执再追加 out.jsonl。断线后通过加密控制文件停止旧直连写入，接收端独立核对当前文件。已提交则不重传，缺失才走 SSH。控制回执丢失、同名异值或凭据失效均停止。SSH 确认丢失时对已存在文件完整回读。没有确认的状态不会自动重发。
7. 保留原来的整份模型和解密认证检查。断点粒度为分块，未提交的部分块可能整块重发。没有分块内部续传、全自动重启、通用远程执行或双向模型同步。

## 独立合成试验

下一次双方有空且文件通道仍获授权时，可以先用独立合成样本进行验收。借用端运行以下命令，仅在本地指定目录及本地 Inbox、Outbox 下新建随机任务子目录，准备三块 32 MiB 随机密文。不会连接提供端，不读取原模型。该批为传输计时而设，不保留可重用密钥，禁止发布计算就绪标记。

~~~powershell
$base = Read-Host '配对的 LAR 工具目录'
$parent = Read-Host '已存在的本机试验工作目录'
$sample = & $py -I -B sample.py --channel $base --parent $parent | ConvertFrom-Json
$state = Join-Path $parent $sample.tag
$plan = Join-Path $state $sample.manifest
$hash = $sample.sha256
$common = @('--channel',$base,'--state',$state,'--manifest',$plan,'--approve',$hash)
$sample.tag
~~~

提供端需在现有 TEMP(Data transmission) 下建立上面显示的同名空任务目录。准备好才可用下节的 offer、receive 和 send。样本有效期 30 分钟，计时测试可省略示例的 --reserve 20。传输中若没有候选通过，不得据此宣称已使用直连。测试时同时核对 routes.jsonl 中的 selected 和提交回执中的 via，确认实际使用的线路。

## 新任务的两端启动方式

此处说明下一次新授权任务的接入方式。初次使用请在单独的合成任务上验证两台设备。两端都要事先安装本工具及锁定的依赖，启动时使用各自可信代码目录，禁止从收件目录导入代码。

**准备条件**　借用端已有本轮专属 blocks.json、源文件摘要、模型凭据和 LAR 配对。LAR 的 Inbox、Outbox 下应有本轮同名任务子目录，提供端也已有该目录。应用集成时，在工具目录导入 stage.stage，传入本轮状态目录、Outbox 下同名任务目录、按清单顺序排列的本地源文件与 SHA-256、应用持有的 AESGCM 对象，以及绝对截止时间。每份源文件使用 (Path, 小写摘要) 二元组。blocks.json 为数组，每项包含整份文件的 sha 和 blocks 数组，每个分块依次给出文件名、明文字节数和小写 SHA-256。格式可参考 sample.py 和 test_link.py。只封装未确认的块，复用已有密文前会先解密核对。密钥不得写入命令行或 JSON。普通用户可直接使用前节的合成试验，无需个人工作目录或模型。

借用端核对生成的本轮清单及摘要。先投递清单，收到端通过可信渠道核对相同的摘要。不使用直连时可以省略 offer 和提供端接收程序，直接执行无候选的 send。

~~~powershell
$base = Read-Host '现有 LAR 工具目录'
$plan = Read-Host '本轮本地 sl-…-manifest.sl 文件'
$hash = (Get-FileHash -LiteralPath $plan -Algorithm SHA256).Hash.ToLowerInvariant()
$common = @('--channel',$base,'--state',$state,'--manifest',$plan,'--approve',$hash)
& $py -I -B link.py offer @common
~~~

提供端在独立代码目录中运行接收端。示例允许现有可信私网两种直连候选。没有相应可信网络时，省略这两项并使用双方各自批准的其他候选或只用 SSH。开始后借用端应在五分钟内配对。

~~~powershell
$plan = Read-Host '本轮已收到的 sl-…-manifest.sl 文件'
$hash = Read-Host '从借用端独立核对的清单 SHA-256 小写'
$home = Read-Host '本机已批准的私网 IPv4'
$office = Read-Host '对端已批准的私网 IPv4'
& $py -I -B link.py receive --manifest $plan --approve $hash --lan $home $office --tcp $home $office
~~~

借用端在同一个 PowerShell 中启动自动选择。保留最后 20 分钟给计算和回传。剩余不足时停止发新块。已有 LAR 单次写操作可能稍后才结束，应在下次发起前复核。

~~~powershell
$office = Read-Host '本机已批准的私网 IPv4'
$home = Read-Host '对端已批准的私网 IPv4'
& $py -I -B link.py send @common --lan $office $home --tcp $office $home --reserve 20
~~~

| 可选参数 | 约束 |
| --- | --- |
| --lan 本机私网IPv4 对端私网IPv4 | 可信私网 ICE 和 QUIC |
| --tcp 本机私网IPv4 对端私网IPv4 | 可信私网临时 TCP，接收端只接纳指定来源 |
| --ipv6 本机IPv6 对端IPv6 | 精确的允许地址，不接收链路本地地址 |
| --ice 本机私网IPv4 对端已核实的公网IPv4 获准的STUN服务器IPv4 端口 | 两端都需批准该项。反射服务会看到请求源地址。限制同一已知对端地址和反射端口，不对任意地址探测。没有可信反射服务则保持关闭 |
| --minutes 分钟 | 本端额外运行上限，最长 480 分钟，与清单到期时间取较早者 |
| --reserve 分钟 | 从运行预算末尾预留时间。不会延长实验或 SSH 授权 |
| --finalize | 仅在明确需要触发已有下游流程时使用。全量回执及目录检查通过才发布 ready.weights.json，现有监控器可能据此启动后续接收流程 |

两端都支持 Ctrl+C。在提供端任务目录或借用端本轮状态目录创建 STOP_LINK 可以停止继续派发。现有 HOLD、STOP_HYBRID 和 ended.json 也会阻止运行。不要同时启动原上传器或另一位写入者。遇到中断先核对旧接收器已停止、远端目录和回执，再对尚未确认的块生成全新轮次。旧控制文件保留且不会被覆盖。已存在但缺本地回执的块会经 LAR 回读，内容不符立即停止。

借用端的 routes.jsonl 记录选路和测速，out.jsonl 记录提交完成的分块。rates.py 提供进度页组件，用于展示线路和回执速度，不混入公开源。提供端只显示完成或停止等简短状态。密文、清单、文件名、字节数、回执时间、随机测速样本、公钥与加密协调文件仍可能留存。该工具不清理跨轮缓存或应用记录。
