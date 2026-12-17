<div align="center">

<img src="src/SudoMcp.Tray/Assets/badge.svg" width="96" height="96" alt="SudoMCP 图标">

# SudoMCP

**在 Windows 托盘审批本机 PowerShell 和远端 Linux sudo 请求**<br>
管理员命令在托盘中批准，不再逐条弹出 UAC；默认每条独立命令都从全新环境开始。

[![Windows](https://img.shields.io/badge/platform-Windows-0078D4)](#环境要求)
[![.NET 8](https://img.shields.io/badge/.NET-8-512BD4)](#环境要求)
[![MCP stdio](https://img.shields.io/badge/MCP-stdio-3346C8)](#mcp-工具)
[![Source 0.6.2](https://img.shields.io/badge/source-0.6.2-3346C8)](#version-note)
[![Latest release](https://img.shields.io/github/v/release/MindCastlePlayground/SudoMCP?label=latest%20release)](https://github.com/MindCastlePlayground/SudoMCP/releases)

**中文** · [English](README.en.md)

[快速开始](#快速开始) · [MCP 工具](#mcp-工具) · [信任边界](#信任边界) · [文档](#文档) · [问题反馈](https://github.com/MindCastlePlayground/SudoMCP/issues)

</div>

---

SudoMCP 由一个本地 stdio MCP 服务和一个 Windows 托盘应用组成。安装时用一次管理员授权，为**当前用户**建立后台管理员执行入口；之后 Agent 发起的管理员请求通过不抢焦点的原生窗口提醒，可直接选择有效期并批准，也可在托盘中处理。

同一托盘可连接多台安装了 SudoMCP 的 Linux 主机。**通行模式**默认关闭，开启后自动批准本机和各配对主机的待处理及新请求。非免打扰且未全屏时显示 4 秒通行提示。标准请求与通行提示有独立音效，可在菜单试听。详见[多主机设计与架构图](docs/MULTI-HOST.md)及[请求通知与快捷批准](docs/NOTIFICATIONS.md)。

已完成任务加密归档，内存保留最近 100 条摘要和全部进行中任务，历史输出按需读取。主窗口隐藏或最小化闲置 10 秒后释放；新授权提醒出现前预加载界面。详见[历史存储](docs/HISTORY.md)。

<a id="version-note"></a>

> [!IMPORTANT]
> **当前 Windows 源码版本为 0.6.2。** 从源码构建 Windows 程序，按[部署说明](DESIGN.md)安装 Linux 端。两端均使用 `sudomcp` 作为 MCP 配置名。

## 核心能力

- **少弹 UAC** — 安装时提权一次；日常管理员请求在普通权限托盘中批准，有效期可选：直到注销、1 小时、4 小时或当天结束。
- **每条命令一个新环境** — 默认启动新进程并重建环境，能感知用户刚修改的环境变量，也不会带上次 shell 的临时变量。
- **需要状态时显式保留** — 指定 `session` 复用变量、函数和当前目录；用 `session_reset` 重建。
- **请求、授权、执行一目了然** — 按任务名、命令描述和客户端名查看请求与输出；随时拒绝、撤销或取消。
- **每次调用都留下说明** — 每条命令必须带 `description`；首次管理员请求还必须带 `taskName`。
- **双语桌面界面** — 中文 / English 切换，PowerShell 语法高亮与折行、原文复制。

## 工作方式

```mermaid
flowchart LR
    A[Agent / MCP 客户端] -->|stdio| M[MCP Host]
    M --> B[普通权限 Broker]
    T[普通权限托盘] -->|用户批准| C[当前用户的管理员协调器]
    C -->|确认授权| B
    C --> W[管理员 Worker]
    B -->|已授权任务| W
    W --> P[每次独立 PowerShell 进程]
```

- 桌面模式下，普通命令走普通权限路径。
- 管理员协调器由安装时注册的最高权限登录计划任务启动，以**当前管理员用户身份**运行，不以 SYSTEM 身份执行用户命令。
- 协调器校验托盘的实际安装路径、用户 SID 和 Windows 会话。**MCP 不提供任何批准工具**，日常批准由用户在托盘中完成。

## 托盘批准界面

<p align="center">
  <img src="docs/assets/tray-zh.png" width="760" alt="SudoMCP 托盘：一条待批准的管理员请求，可查看授权范围">
</p>

<p align="center"><sub>
SudoMCP 的 Windows 审批窗口，使用示例任务展示标准授权流程。
</sub></p>

## 快速开始

### 环境要求

| 项目 | 要求 |
| --- | --- |
| 系统 | Windows 桌面，当前**交互登录**且属于 Administrators 组的用户 |
| 构建 | .NET 8 SDK |
| 运行 | .NET 8 Desktop Runtime |
| PowerShell | 优先使用已安装的 PowerShell 7，否则回退到系统自带的 Windows PowerShell |

> [!NOTE]
> 只支持为**自己**安装：不支持用另一个管理员账号为标准用户代装。桌面模式与旧的服务模式互斥。

**1. 构建**

```powershell
git clone https://github.com/MindCastlePlayground/SudoMCP.git
cd SudoMCP
powershell -NoProfile -File scripts/build.ps1 -Output artifacts/package
```

**2. 安装桌面模式** —— 以**同一 Windows 用户**打开管理员 PowerShell，在仓库目录执行：

```powershell
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
powershell -NoProfile -File scripts/install-desktop.ps1 -UserSid $sid -Source artifacts/package
```

安装器会：

- 把程序装到受保护的 `%ProgramFiles%\SudoMCP`；
- 注册最高权限登录计划任务 `SudoMCP-Admin-<SID>`，并在当前用户（HKCU）下添加托盘登录启动项；
- **不保存任何密码**。

若目标目录中仍有 SudoMCP 进程在运行，或检测到旧服务模式，安装器会拒绝继续。

**3. 打开托盘** —— 回到**普通权限** PowerShell：

```powershell
& "$env:ProgramFiles\SudoMCP\SudoMcp.Tray.exe" --show
```

看到“已连接”和“后台以管理员身份运行”即完成安装。悬停托盘图标或打开右键菜单，可分别查看托盘进程权限与后台状态。托盘使用普通权限即可。后台离线时，点击“修复管理员权限…”并选择“启动管理员执行器”。如果计划任务未能恢复后台，可在同一窗口选择“以管理员身份启动”。恢复后台不会授予客户端权限。

> [!NOTE]
> “一次 UAC”指安装之后的日常批准与执行。安装、升级或替换受保护程序时仍需要管理员权限。

**4. 连接 Agent**

Windows 和 Linux 使用相同的服务名。下例为 Windows 的 stdio 入口，请按实际安装目录调整路径。

```json
{
  "mcpServers": {
    "sudomcp": {
      "command": "C:/Program Files/SudoMCP/SudoMcp.Agent.exe",
      "args": ["mcp", "--client", "codex", "--display-name", "Codex"]
    }
  }
}
```

Codex `config.toml` 对应写法：

```toml
[mcp_servers.sudomcp]
command = 'C:/Program Files/SudoMCP/SudoMcp.Agent.exe'
args = ["mcp", "--client", "codex", "--display-name", "Codex"]
```

- `--client`：授权使用的客户端键。不同客户端请用不同且稳定的值；客户端重连时不会仅因 PID 变化而要求重新授权。它**不是身份认证**。
- `--display-name`：只影响界面显示。
- 修改配置后重新连接 MCP。

**5. 第一次管理员调用** —— `run` 工具参数示例：

```json
{
  "code": "Get-Service | Select-Object -First 10 Name, Status",
  "description": "查看服务状态，排查后台服务启动问题",
  "taskName": "排查后台服务",
  "privilege": "elevated"
}
```

请求会出现在托盘中等待批准。选择有效期并批准后，同一客户端的后续命令复用这份授权。`run` 立即返回任务信息，结果用 `status` 和 `output` 获取。

> 普通命令默认使用普通权限，无需托盘管理员授权；这个例子用于演示批准流程。

## MCP 工具

| 工具 | 用途 |
| --- | --- |
| `run` | 执行命令。默认普通权限、全新环境；支持 `privilege`、`session`、`context`、`cwd`、`env` |
| `status` · `output` · `cancel` | 查询状态、增量读取输出、请求取消 |
| `request_access` · `grants` | 请求管理员授权；查看授权与任务状态 |
| `session_reset` · `session_close` | 重建或关闭持久 shell，必须附带动作描述 |
| `context_set` · `context_clear` | 命名一组环境覆盖（通过 `session` 参数指定名称），供 `run(context=...)` 的新进程使用 |
| `env_info` | 查看环境来源与覆盖项名称，不返回秘密值 |

**怎么选？** 默认每条命令独立运行；只需在命令之间传几个值时用 context；确实需要整个 shell 状态（变量、函数、目录）时才用 session。

## Windows 桌面版热更新

**正在使用的桌面版只走签名更新。** 不移动或覆盖已运行的程序。Windows 会把进程映像路径改成备份路径，导致管理员身份校验失败。原有三个局部更新脚本也只接受完整签名包。

**本机自行构建**。已安装 0.6.1 或更新的基础版本且尚未固定发布者时，通过获准的管理员会话执行一次 `scripts/enable-local-updates.ps1`。它为本机生成独立的不可导出 RSA 密钥，私钥限管理员和 SYSTEM，公钥固定在安装目录。不会替换现有发布者，不向系统根证书库添加信任，也不重启程序。

1. 用普通用户执行 `scripts/build.ps1`。确认构建来源可信，签名后的程序可以管理员身份运行。
2. 通过已授权的管理员会话执行 `scripts/new-update.ps1 -LocalPublisher -Sequence 1`。序号需高于安装目录 `current.txt` 中的值，首次从 1 开始。
3. 普通用户在 PowerShell 7.4 或更新版中执行 `scripts/update.ps1`。它读取 `artifacts/update`，检查管理员后台返回的版本，并在托盘原本运行时检查新版托盘和 Broker。若切换后检查超时，先核对 `current.txt` 和托盘状态，避免重复提交。

**使用独立发布端**。首次安装支持热更新的版本时，用 `scripts/install-desktop.ps1 -UserSid $sid -Source artifacts/package -PublisherCertificate <可信发布者公钥证书.cer>` 固定发布密钥。请通过可信渠道核对证书。没有固定密钥的安装不接受免确认更新。不具备热更新能力的旧版需要先在命令完成后维护安装。

发布端在 PowerShell 7 中运行 `scripts/new-update.ps1 -Source artifacts/package -Sequence 1 -CertificateThumbprint <签名证书指纹>`。使用独立的 RSA 发布密钥（至少 2048 位），私钥只保留在受控发布端的当前用户证书存储区。能使用该私钥的账户可以发布以管理员权限运行的代码。请勿复用远程连接的客户端证书。后续版本使用严格递增的序号。将产物中的 `update.zip`、`update.sig` 和 `update.seq` 一起交给安装端。

安装端执行 `scripts/update.ps1 -Source <更新包目录>`。已运行的管理员后台校验签名、序号和程序入口，再原子切换版本。更新无需再次审批，不改变客户端授权范围和到期时间。通行模式和自动授权列表仅在同次登录的托盘热切换中交接，普通重启仍默认关闭。

正在执行的命令由旧进程完成，依然可以取消或读取结果。排队和新提交的命令交给新版。持久 PowerShell 会话的内存变量不跨版本迁移。已连接的 MCP 客户端保留原连接和工具列表，新连接使用新版入口。安装根目录的代理、管理员协调器和启动器作为常驻组件保留，更新这些组件需要维护安装。历史版本目录在旧进程退出后仍保留。

## 信任边界

以下说明授权范围、撤销效果，以及审计数据的保存方式。

**授权范围**

- 授权绑定 **客户端键 + 用户 SID + 当前 Windows 登录会话**，覆盖该客户端之后请求执行的管理员命令，**不限于某个任务名或单条命令**。
- `--client` 和 `--display-name` 都不是经过认证的模型身份；SudoMCP 不承诺隔离同一用户下的恶意进程。

**执行能力**

- 获批的管理员脚本拥有真实的管理员能力。独立环境**不是安全沙箱**。
- 用户命令不会以 SYSTEM 身份执行。
- 撤销只阻止新的派发：**不回滚已发生的系统修改，也不停止正在运行的命令**（需要单独取消）。

**生命周期**

- 锁屏**不会**结束授权；注销会结束管理员执行能力；到期或撤销后不再派发新任务。
- 短暂断连后，执行器会重新连接并回传已有结果。有效本地授权下有管理员命令排队且心跳中断时，托盘会请求恢复原执行器。也可以在授权详情中点击“重启执行器”。恢复沿用原授权的到期时间。
- Broker 重启后，待批和有效授权失效，尚未派发的任务过期，已派发但结果未确认的任务标记为“结果未知”。**不会自动重跑**。请先核实实际执行效果，再决定是否重新提交。
- 连接或执行器离线时，点击顶部状态或托盘菜单的“修复连接”打开恢复窗口。先尝试重新连接或启动已注册的执行器；只有明确点击备用管理员启动按钮才会弹 UAC。重启本地代理会使当前授权失效，界面会先提示确认。详见[恢复界面说明](docs/UI-RECOVERY.md)。
- Agent 宿主自身的审批规则独立存在，SudoMCP 不会替你取消。

**数据与身份**

- 任务名、描述、目录等元数据会持久化，用于审计；命令正文、环境变量值和输出不写入 Broker 状态档案。这不代表它们在任何地方都保密——运行时和客户端仍会处理这些内容，请勿在描述中填写凭据。
- 不接受模型通过工具参数自报的名称，也不按模型名授予权限。宿主日志取证脚本已验证，但**尚未自动关联每次 MCP 调用对应的模型**，也没有实现任意 Agent 会话的自动发现或预批准。

## 升级与卸载

**升级**：先结束任务，关闭安装目录中的所有 SudoMCP 进程，再以同一用户的管理员身份重新运行桌面安装器。安装器会备份原文件；Broker 重启后需要重新批准。

**卸载**：在管理员 PowerShell 中执行：

```powershell
powershell -NoProfile -File scripts/uninstall-desktop.ps1
# 追加 -RemoveFiles 可同时删除经路径检查的程序文件
```

卸载不会回滚命令对系统做过的修改。兼容服务模式使用另一套脚本，与桌面模式互斥；新安装请优先使用本文的桌面流程，详见 [安装契约](docs/UAC-0.4-CONTRACT.md)。

## 验证状态

| 范围 | 状态 |
| --- | --- |
| 桌面安装、真实普通/管理员命令、独立环境 | 已在开发机上验证（0.4.0） |
| 最新 UI 离线检查 | **815 项自检、1039 项渲染检查通过** |
| 重新登录自启、锁屏/注销、触控、实际高 DPI 等 | 仍有未验收项 |

离线渲染不等于实机交互验收，以上也不是独立安全审计结论。完整记录见 [0.4.0 验收记录](docs/ACCEPTANCE-0.4.0.md)。

## 文档

| 主题 | 文档 |
| --- | --- |
| 设计 | [设计基线](docs/BASELINE.md) · [管理员协调器与安装契约](docs/UAC-0.4-CONTRACT.md) |
| 界面 | [UI 行为与检查](docs/UI-0.4.0.md) |
| 验证 | [环境验证](docs/ENVIRONMENT-RESULT.md) · [0.4.0 验收记录](docs/ACCEPTANCE-0.4.0.md) |
| 身份 | [模型来源验证](docs/MODEL-EVIDENCE.md) · [Agent 身份边界](docs/AGENT-IDENTITY.md) |
| 发布 | [Releases](https://github.com/MindCastlePlayground/SudoMCP/releases) |

## 参与贡献

欢迎提交 Issue 和 Pull Request。报告问题时请附上版本、Windows / PowerShell 版本、复现步骤和脱敏后的错误信息；**不要上传凭据、真实命令输出或完整会话日志**。详见 [贡献指南](CONTRIBUTING.md)。

## 许可证

许可证尚未确定。在仓库加入许可证文件之前，公开可见并不代表已授予开源使用许可。
