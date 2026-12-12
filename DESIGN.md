# SudoMCP 多主机审批设计

Windows 的 SudoMCP 0.6.0 在同一个托盘显示本机管理员请求和已配对 Linux 主机的 sudo 请求。信使已作为第一台 Linux 主机接入。两端 Agent 都使用 `sudomcp` 连接所在主机的服务。命令在提交主机执行，Windows 只接收审批所需的信息、状态和按需读取的输出。

[完整架构和权限说明](docs/MULTI-HOST.md) · [矢量架构图](docs/assets/approval-architecture.svg)

![多主机审批架构图](docs/assets/approval-architecture.svg)

## 审批流程

```mermaid
sequenceDiagram
    participant A as Linux Agent
    participant C as sudomcp
    participant B as Linux Broker
    participant T as Windows 托盘
    participant W as Windows Broker 与协调器
    A->>C: submit(任务名、用途、argv、目标、目录、超时)
    C->>B: Unix socket 提交，由内核提供 UID
    B->>B: 校验用户和路径，冻结参数，写入 SQLite
    B-->>C: 返回任务 ID 和状态
    C-->>A: 交还控制权
    par 本机审批
        T->>W: 命名管道查询、批准或拒绝
    and 各台 Linux 独立同步
        T->>B: 双向 TLS 查询快照版本
        B-->>T: 返回有变动的任务与授权
    end
    opt 需要新的 root 授权
        T->>B: 实例 ID、任务 ID、请求摘要、决定 ID、有效期
        B->>B: 原子校验并写入审批决定
        B-->>T: 返回已排队或已拒绝
    end
    opt 已获准或普通用户以本人执行
        B->>B: 再次校验并按目标身份启动，结束后保存输出
    end
    A->>C: status / output
    C->>B: 仅查询本 UID 的任务
    B-->>C: 状态、退出码和输出
    C-->>A: 返回结果
```

按主机建立独立连接。单台 Linux 断网不会阻塞 Windows 或其他 Linux 的审批。每台主机持有独立实例 ID、服务私钥和任务数据库。托盘以实例 ID 和任务 ID 路由，别名仅供阅读。已登记用户以本人身份执行普通任务时直接入队。涉及 root 的请求在没有现有授权时等待 15 分钟，过期后须重新提交。

**标准模式**下，Linux 默认仅批准一次。限时授权只复用给同一台主机、同一 UID、目标身份、完整参数、工作目录和超时完全一致的请求。多个 Agent 若用同一 Linux 账户运行，就共享该 UID 的权限。**通行模式**默认关闭，开启时自动批准所有已配对主机和本机的当前及新增请求。远端逐次批准，本机使用 1 分钟的客户端授权，关闭模式或正常退出时撤销自动授权。非免打扰且未全屏时，自动批准会播放通行音并弹窗 4 秒。

## 部署与新增主机

Windows 端需要 SudoMCP 0.6.0 托盘、PowerShell、Python 3.11+ 和 `paramiko`。迁移现有 Agent 配置还需要 `json5`，处理 DeepSeek Harness 配置时需要 `PyYAML`。目标端需要 systemd、Python 3.11+、OpenSSL、sudo 和已存在的提交用户。安装脚本通过已登记在 `~/.ssh/known_hosts` 的 SSH 主机密钥确认对端身份，使用管理员账户安装。请先通过可信渠道核对新主机密钥，并限制审批端口只对审批设备所在网络开放。

1. 以审批用户登录 Windows，准备目标主机对应的用户环境变量。以 `BUILD_SERVER` 为例，后缀分别是 `_HOST`、`_PORT`、`_USER` 和 `_PASSWORD`。在 SudoMCP 目录运行下列命令，替换别名和用户名。SSH 安装用户需为 root。脚本将列出的用户同时登记为可提交任务和可请求 root 权限的用户。
2. 脚本在 Windows 当前用户证书库创建或复用不可导出的设备私钥，只传送公钥证书。Linux 端生成本机证书，返回实例 ID 与公钥资料。重新配对既有实例时会覆盖该机审批设备和提交用户列表，并重启服务，请避开执行中的任务。
3. 重启托盘，在右键菜单“执行端”核对新增主机。每新增一台主机重复此步骤，无需修改其他主机。Linux 各个 Agent 在对应用户环境下以 stdio 方式运行 `/usr/local/bin/sudomcp`，参数留空。

```powershell
.\deploy\pair.ps1 -AliasName "构建机" -EnvironmentPrefix BUILD_SERVER -SubmitUsers "builder" -Port 9476
```

```toml
[mcp_servers.sudomcp]
command = "/usr/local/bin/sudomcp"
args = []
```

`python deploy/agents.py windows` 迁移 Codex、Claude Code、Gemini CLI、OpenCode、Grok 和 CC Switch 中已有的 `pwsh` 条目。DeepSeek Harness 使用单独的 Cordis 文件，运行 `python deploy/agents.py dsh` 迁移。配置文件写入前会备份。可用 `python deploy/agents.py verify` 检查本机配置和 MCP 握手。`python deploy/agents.py linux` 用于信使上 root 用户的 Codex、Grok 和 OpenCode 配置。迁移后让已打开的客户端重新加载 MCP 配置。

新增主机只需配置对应 Agent 的 stdio 入口。Windows 上配置源共享时使用 `SudoMcp.Agent.exe mcp --client isolated`，让每个连接独立取得授权。独立配置使用 `--client` 指定稳定标识，`--display-name` 只用于显示。

## 使用与维护

在 Linux 上发起一条只读的身份查询。随后在 Windows 查看主机、提交者和执行身份，选择批准或拒绝。批准后预期 `id -u` 返回 `0`。命令中的秘密可能进入审批记录，凭证应从受控的文件或凭证服务读取。

```bash
sudomcp submit --task-name '核对执行身份' --description '读取当前命令的有效 UID' --target root -- /usr/bin/id -u
sudomcp status <任务ID>
sudomcp output <任务ID>
```

| 位置 | 内容 |
| --- | --- |
| `linux/sudomcp.py` | MCP 和命令行共用的提交、查询、输出及取消入口 |
| `linux/broker.py` | Linux 上的身份校验、决定去重、任务调度和执行 |
| `/etc/sudomcp/` | 受保护的配置和配对证书。服务私钥只留在 Linux |
| `/opt/sudomcp/`、`/etc/systemd/system/sudomcp.service` | 程序与开机服务。通过 `systemctl status sudomcp` 检查 |
| `/run/sudomcp/submit.sock` | 本机提交套接字，按实际 UID 限制操作 |
| `/var/lib/sudomcp/tasks.db` | SQLite 任务、授权、审批决定及输出。由 root 控制 |
| `%LOCALAPPDATA%\SudoMCP\remotes` | 托盘使用的主机别名、地址、实例 ID 与证书指纹 |

源机已经拥有 root 身份或可直接 sudo 的进程仍能绕开 MCP。若要强制审批，应当用无其他提权途径的普通用户运行 Agent。安装程序保持原有 SSH、sudoers 和 Agent 账户权限不变。更换审批设备时，应在源端更新证书登记。只在 Windows 移走配对文件会停止连接，无法撤销旧设备在源端的权限。

**回退**时先让任务完成并关闭通行模式。Linux 可用 `systemctl disable --now sudomcp` 停止服务，从 `/root/.sudomcp-backups/<时间>/` 恢复各 Agent 原配置对应的段落。保留数据库以便回看。Windows 可从 `%LOCALAPPDATA%\SudoMCP\backups` 恢复迁移前的 Agent 配置和 CC Switch 记录。程序、计划任务和守护配置的回退必须配套进行。若配置已有其他变化，只合并相关条目。

## 初版设想与当前范围

当前实现采用按版本轮询的内存快照、按需读取的完成后输出，以及脚本配对。以下保留初版方案作为设计沿革。WSL 专用接入、事件游标、磁盘离线缓存、多维历史筛选和实时分块输出仍属于后续设想。

<details>
<summary>展开初版设计</summary>

Windows 和 Linux 版共用 SudoMCP 名称和一个 Windows 托盘客户端。Windows 本机、各 WSL 发行版和独立 Linux 主机都是独立执行端。Agent 连接所在环境的 MCP 服务，用户在同一处审批、管理授权和回看历史。执行端各自维护任务、权限和记录，客户端汇总各端数据并将操作发回对应执行端。

## Windows 端的既有设计

保留 SudoMCP 的托盘、待审批通知、授权管理和任务详情。沿用有时限的客户端授权，期内符合授权范围的任务直接执行。单次批准也作为授权选项，仅覆盖所选任务。Windows 本机沿用命名管道与既有 UAC 流程。WSL/Linux 使用 Unix socket 和 Linux 侧登记的审批身份。各端分别校验本机权限，授权从签发端生效。

## 组件与权限

| 组件 | 职责 | 权限 |
| --- | --- | --- |
| SudoMCP MCP 服务 | 通过 stdio 暴露提交、查询、读取输出和取消 | 以调用者身份运行，只能访问本机提交接口 |
| Linux Broker | 固化请求、校验批准、调度执行、保存记录 | 受 Linux 管理员控制，通过 Unix socket 获取提交者的 UID |
| Linux 执行器 | 按已批准的参数启动进程，捕获输出和退出状态 | 以请求中获批的目标 UID/GID 执行，目标身份由 Linux 策略允许 |
| SudoMCP Windows 托盘 | 汇总待审批请求、授权和历史，向对应执行端发送操作 | 本机沿用现有 Broker 通道，远端使用各自登记的设备身份 |

## 多执行端交互

### 接入与标识

本机 Windows 随现有安装出现。WSL 和独立 Linux 由用户显式添加并配对。执行端列表显示用户取的别名、平台、连接状态和最后同步时间。例如同时登记「本机 Windows」「Ubuntu 开发」「Ubuntu 测试」「构建机」。内部使用持久化 Broker 实例 ID，任务和授权分别以「实例 ID + 本地任务 ID」和「实例 ID + 本地授权 ID」定位。改名、换地址及普通重启保留历史归属。重装生成新实例时重新配对，旧实例保留为可查历史。客户端发现同一实例经多个地址接入时合并连接项。

### 审批与授权

托盘角标汇总当前可操作的待审批请求。审批队列默认跨端按收到时间排列，可按执行端筛选。通知与详情都显示执行端、请求方和目标身份，打开通知直接定位原请求。批准、拒绝和撤销按实例 ID 路由，当前页面的筛选和选中状态不改变目标。关闭通知后仍可从待审批列表处理。

限时授权绑定单一执行端、该端确认的提交者和客户端身份、目标身份及执行策略，到期时间由执行端确定。Windows 本机继续支持已有的注销到期选项，WSL/Linux 首版使用明确截止时间，因为 Windows 注销与 Linux 进程生命周期相互独立。Linux Broker 逐次核对命令是否落在授权策略内。MCP 客户端身份须由 Broker 认证。如果多个 Agent 共享同一 Linux UID 且彼此可读取凭证，授权范围按共享身份处理，界面据此显示。

离线时显示执行端及其最后已知状态，暂停该端审批、撤销和取消，其他执行端仍可操作。决定发出后若应答丢失，客户端重连后先查询原请求状态。服务端用决定 ID 去重，已有决定按实际结果显示。首版不跨执行端批量授权，同一 Agent 在两个执行端请求权限时分别审批。

### 同步与历史

托盘通过本机 Broker 适配器和远端连接读取各端快照与事件。每端维护自己的事件游标。重连先补齐事件，游标失效时从该端重取快照。队列与历史独立更新，单端连接或查询失败时在该端显示状态。历史默认跨端查看，可按执行端、提交者、状态和时间筛选。任务详情按来源读取原始输出。Windows 缓存已同步的任务摘要供离线回看，标明最后同步时间。输出正文需要源端在线读取，缓存随执行端移除或本地清理删除。

例如 Windows 和 Ubuntu 同时收到同名申请，用户对 Ubuntu 签发 15 分钟授权，Ubuntu 后续符合范围的请求直接运行，Windows 仍按本机审批状态处理。Ubuntu 断线后仍能看到已同步的历史摘要，Windows 可以继续审批。Ubuntu 重连后补齐缺失记录。

Linux 服务由管理员安装。普通任务以提交者身份运行。需要 root 的任务经过相同审批流程，且 Linux 管理员须为该提交者显式开启 root 请求权限。允许 root 执行任意命令等同授予整台 Linux 环境的管理能力，审批界面应直接显示目标为 root。MCP 服务、提出请求的 Agent 与审批客户端分别持有自己的权限。若 Agent 本身能调用免密 sudo，或能借 WSL 的 Windows 互操作能力以同一 Windows 用户身份操纵审批客户端，SudoMCP 只能约束经过它的请求。要把它作为强制审批边界，须隔离 Agent 的宿主互操作能力和审批凭证，并收回绕开 Broker 的提权路径。

## 连接与设备配对

Windows 客户端主动连接 Linux Broker 的审批 API。WSL 场景优先走宿主到发行版的本地连接，配对时确认实际端点与对应发行版。独立 Linux 使用可达的私网或 VPN 地址。两种连接共用同一套双向 TLS 协议与身份校验，WSL 回环地址也须认证。Broker 分别暴露本机提交 socket 与审批 API，审批 API 没有提交任意新命令的接口。

Linux 管理员经可信渠道核对 Windows 设备证书并加入允许列表，Windows 客户端同时固定或信任已登记的 Broker 证书。配对记录绑定 Broker 实例、设备、操作者与权限范围。Windows 客户端在当前用户会话中持有设备私钥，首版优先采用 Windows 证书存储与不可导出密钥。批准、拒绝、取消和历史查看按配对权限校验。设备撤销后停止接收其新决定，并使该设备已批准但尚未领取执行的任务失效。已启动任务可以单独取消。

## WSL/Linux 一次批准如何生效

1. Agent 调用 `submit`，传入可执行文件、参数数组、工作目录、目标身份、超时和申请理由。Broker 记录提交者 UID，并为请求生成任务 ID、到期时间和规范化请求摘要。理由由 Agent 提供，审批人根据实际命令判断。
2. Windows 客户端收到通知后，从 Broker 读取已固化的请求详情，展示主机与发行版、提交者、目标身份、完整参数、工作目录和超时。首版直接执行参数数组，禁用隐式 shell 拼接。显式调用解释器时，展示完整参数和内联脚本。
3. 用户批准或拒绝。客户端通过已认证连接提交决定 ID、任务 ID、请求摘要及选择的授权范围。Broker 检查身份、摘要、状态、授权范围和到期时间，在同一事务写入决定、授权记录及待执行状态。相同决定重试返回已有结果，竞争决定以首次成功提交为准。
4. 执行器从 Broker 领取任务，使用固定的环境策略和已批准参数。root 模式使用管理员控制的可执行文件、解释器与工作目录策略，禁止继承 Agent 的环境变量。命令摘要只绑定已展示的参数。脚本文件、输入和间接依赖仍可能变化，首版仅将管理员控制的程序及其依赖纳入 root 执行范围。
5. Agent 通过 `status` 和 `output` 按任务 ID 查询，MCP 断开后仍可重新连接查询。Windows 客户端显示状态变化和逐步到达的输出。

状态流为 `NeedsApproval → Queued → Running → Succeeded / Failed / Cancelled / OutcomeUnknown`。待审批时还可进入 `Rejected`、`Expired` 或 `Cancelled`，已排队任务在领取前仍可取消或因授权失效而过期。Windows 离线期间请求保留至截止时间。超时由执行器终止进程组并记录超时原因。取消运行中任务时，界面收到执行器确认后才显示已取消。Broker 重启后用持久化记录恢复未领取的任务，对已领取且无法确认退出状态的任务标为 `OutcomeUnknown`，避免自动重复执行有副作用的命令。

## 任务回看

Linux 端以 SQLite 保存请求快照、审批人、审批与执行时间、状态变更、退出码、输出截断信息与输出索引。stdout 和 stderr 分块存入由服务账户控制的目录，每块记录顺序、时间与流类型。Windows 客户端按主机、任务状态、提交者和时间筛选，打开详情后按顺序查看命令、审批、执行事件及输出。提交者只能读取自己的任务，审批端按登记的历史范围读取。

回看是读取已发生的任务。再次执行由发起端提交新请求，并生成独立任务与审批记录。输出按纯文本显示，避免终端控制序列改变审批界面。设置单任务输出上限与保留期，截断和清理后在详情中显示实际可读范围。命令参数会进入审批与历史记录，因此秘密应通过管理员配置的文件或凭证入口读取。Linux 记录可防普通调用者修改，拥有源机 root 权限的主体仍能修改本机记录。

## 首版落地与验收

首版在 SudoMCP 现有托盘中加入执行端列表与统一任务视图，以本机适配器接入当前 Broker，再接入 WSL/Linux Broker。共享审批、授权、任务和事件模型。进程管理、系统身份校验与安装分别实现。统一 Windows 和 Linux 的 MCP 服务名。跨端批量审批和交互式终端留待后续。

1. 在 WSL 跑通提交、Windows 批准、Linux 执行和退出状态查询，分别用当前 UID 与显式允许的 root 任务验证身份。验证拒绝、过期、篡改请求及重复批准均不会产生未授权或重复的执行。
2. Windows 客户端断线后重连，能找回待审批任务并回看已完成任务的记录。验证运行中取消、执行端重启后的结果未知和审批设备撤销。
3. 将 Broker 部署到独立 Linux，使用同一 Windows 客户端配对并完成一次批准及回看。验证未配对的设备无法读取历史或提交审批，确认同名主机的任务仍按 Broker 实例区分。
4. 同时连接 Windows、两个 WSL 发行版和独立 Linux，用重复任务 ID 验证审批、撤销和取消的路由。验证一台执行端的限时授权仅在该端有效，断线时其他端继续工作，重连后队列和历史补齐。

</details>
