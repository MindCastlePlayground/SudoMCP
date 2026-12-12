# `@sudomcp/dsh-sudomcp-permission`

[English](README.md)

独立封装在 SudoMCP 仓库中的 DeepSeek Harness（DSH）Cordis 插件子项目，为 DSH 提供 `sudomcp-workspace` 权限模式，并支持将其设为默认权限模式。

## 权限行为

| 操作 | 执行路径 | 批准方式 |
| --- | --- | --- |
| 工作区内读写（含临时目录 / 额外授权根目录） | DSH 原生 `workspace-write` 沙箱 | 自动放行 |
| 工作区外读取 | DSH 原生 `workspace-write` 沙箱 | 自动放行 |
| 工作区外写入 / 删除（`pwsh`、`bash`、`write`、`edit`） | 透明连接 SudoMCP（`privilege: "elevated"`） | SudoMCP Tray 批准 |
| 其他工具（`read`、`web_*`、`todo`、`skill`、MCP 工具等） | 原样透传 | 放行 |

## 双向透明保证

1. **对 SudoMCP Server 透明**：插件通过标准 MCP stdio（JSON-RPC 2.0 `initialize`、`tools/call` `run` / `status` / `output` / `cancel`）连接 `SudoMcp.Host.exe mcp`。SudoMCP 服务端、Broker 与 Tray 无需任何改动，完全不感知此类命令与普通 MCP 客户端发起的命令的区别。
2. **对 DSH 会话内部透明**：`sudomcp-workspace` 预设底层使用 `{ sandbox: 'workspace-write', approval: 'ask' }`，在 `tools/execute` 环绕瀑布流中透明拦截并返回 DSH 原生规范输出结构（`PwshForegroundResult`、`write`、`edit`）。模型看到的系统上下文、工具 Schema、终端卡片、Diff 卡片，以及 `NO_COLOR`/`PAGER`/`GIT_PAGER` 环境变量覆盖与 `ctx.shell` 超时上限，均与原生 `dsh-pwsh-sandbox` / `dsh-pwsh-local` 保持一致。
3. **其他工具放行**：非命令执行与非文件写入工具直接交回 `next()`。

> **PowerShell 引擎与 UTF-8 说明**：SudoMCP 执行器已内置 UTF-8（无 BOM）编码前导，并默认每条命令启动全新的 `-NoProfile -NonInteractive` 进程。为保障提权路径可信，SudoMCP 按 `Program Files\PowerShell\7\pwsh.exe` → Windows PowerShell 5.1 探测（跳过 Store/PATH 版 `pwsh.exe`）；即使回退到 5.1 也能正常输出 UTF-8。`write`/`edit` 转发脚本顶部带有可读注释，便于在 SudoMCP 历史中直接回顾修改目标。

## 在 DSH 中安装

将插件包加入目标 DSH Profile（例如 `%USERPROFILE%\.dsh\profiles\desktop\package.json`）：

```json
{
  "dependencies": {
    "@sudomcp/dsh-sudomcp-permission": "link:H:/Documents/AgentAbility/SudoMCP/plugins/dsh-sudomcp-permission"
  },
  "dsh": {
    "profile": {
      "bundles": [
        "@deepseek-ai/dsh-base",
        "@deepseek-ai/dsh-web-app",
        "@sudomcp/dsh-sudomcp-permission"
      ]
    }
  }
}
```

`cordis.patch.yml` 会注册 `sudomcp-workspace` 并将 `defaultPreset` 设为 `sudomcp-workspace`；也可以随时在 DSH **设置 -> 权限** 中更改默认权限模式，或在会话内使用 `/permission sudomcp-workspace` 切换。

## 可配置项

可在 Profile 的 `cordis.patch.yml` 中覆盖 `sudomcp-permission` 节点配置：

| 参数 | 默认值 | 说明 |
| --- | --- | --- |
| `preset` | `sudomcp-workspace` | 激活插件的权限预设名称 |
| `command` | `C:/Program Files/SudoMCP/SudoMcp.Host.exe` | `SudoMcp.Host.exe` 路径 |
| `client` | `dsh` | 传给 SudoMCP 的 `--client` 键 |
| `displayName` | `DeepSeek Harness` | 在 SudoMCP Tray 中显示的客户端名称 |
| `pollIntervalMs` | `200` | 状态轮询间隔（毫秒） |
| `rpcTimeoutMs` | `30000` | 单次 JSON-RPC 超时（毫秒） |

## 运行测试

```powershell
cd plugins/dsh-sudomcp-permission
npm test
```
