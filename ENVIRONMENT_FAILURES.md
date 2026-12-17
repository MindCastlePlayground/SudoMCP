# 环境故障记录

- 2026-10-30: installed coordinator regression was denied by the shell sandbox; outside it, server path verification still failed because an old admin child survived stopping its launcher task and its mapped executable had moved into the upgrade backup. A scoped elevated repair stopped that exact admin process and restarted the task. The test now catches exceptions and returns exit 1 instead of opening Windows' unhandled-exception dialog. Stopping the sandbox-launched failed test from a normal shell was denied; its existing dialog can be dismissed manually.

- 2026-10-30: sandbox scheduled-task reads returned access denied; protected install operations are queued through the existing tray approval channel. A literal `scripts/*.ps1` rg path was not expanded on Windows; use directory plus `-g`. An optional AdminProtocol.cs read guessed a missing file; the installed coordinator regression uses AdminClient directly, so no extra protocol lookup is needed.

- 2026-10-29: notification acceptance report is `ui-selftest.txt`, not `report.txt`; enumerate output files before reading. Release publish exited during restore without diagnostic output under the sandbox; identical scoped require_escalated publish succeeded, followed by serial package build and native window regression.

- 2026-10-29: sandbox allowed builds but rejected Git index.lock writes. Repeated only the scoped Git add/commit/push with require_escalated; succeeded. UI acceptance was then run independently.

- 2026-10-29: `rg src/PwshMcp.Shared/*.cs` treated the wildcard as a literal Windows path; search the directory with `-g '*.cs'`. Do not run overlapping WPF builds sharing obj: one transient build appeared successful while another reported MC3050; serial explicit-project builds give reliable diagnostics.

- 2026-10-29: optional `.impeccable` lookup found no directory; use Test-Path before optional reads. An append patch assumed an exact `#` heading and failed without applying its batch; re-read the actual heading and reapplied. Building the Tray directory returned MSB1050 while WPF temporary projects existed; pass the explicit PwshMcp.Tray.csproj path.

## 2026-10-27：并行 UI 目录尚未创建

- `rg --files src/PwshMcp.Tray` 在 Claude 尚在设计时返回目录不存在。
- 后续先 `Test-Path` 再枚举；属于并行工作时序，不重试为代码故障。

## 2026-10-27：apply_patch 重复目标拒绝

- 同一补丁中对 DESIGN.md 同时 Delete File 与 Add File 被工具拒绝：multiple operations target。
- 未执行该补丁；改用单独新建修订文档，并在原文添加修订入口。以后同路径改写使用 Update File。

## 2026-10-27：只读 shell 启动失败

- 操作：读取当前目录及检索文件、相关记忆。
- 错误：`CreateProcessAsUserW failed: 5 (拒绝访问。)`。
- 已显式指定系统 Windows PowerShell，但工具错误中实际启动路径仍为 WindowsApps 下的 pwsh.exe。
- 有效降级：保持原只读命令范围，使用 `sandbox_permissions=require_escalated`，成功返回。
- 此降级仅表示越过工具沙箱执行限制，不证明进程取得 Windows 管理员令牌；不要对相同失败反复重试默认沙箱。

## 2026-10-27：读取未确认文件路径

- 读取 Claude 项目的 `App.xaml.cs` 失败；实际文件为 `App.cs`。后续先 `rg --files` 确认，不根据模板推测文件名。
- 一次追加本记录的补丁使用不存在的 `#` 上下文而校验失败；改用已读取的末行定位，未造成文件修改。
- 桌面技能的 API 文档在插件根目录 `docs/api.md`，不在 `skills/computer-use/docs`；已通过 `rg --files` 定位，后续使用真实路径。
- recovery_tests 子代理首条默认沙箱读取再次遇到错误 5；同范围 `require_escalated` 成功。主代理已给出故障背景，但子代理仍先触发默认路径；后续委派明确首条即使用已验证的执行通道。
- 桌面工具可枚举到已打开的 PwshMCP 窗口，但首次 `get_window_state` 返回 `Computer Use app approval timed out`；未获得截图。需要用户完成工具的应用访问许可后重试，不通过其他截图路径绕过许可。
- 后续应用访问已可读取控件，但截图先报 `FrameArrived timed out: timed out waiting on channel`，刷新窗口身份并激活后的单次恢复仍报 `window capture timed out: timed out waiting on channel`。点击请求页报 `coordinate input geometry is unavailable`。停止该输入路径；只将控件读取记为通过，视觉和点击验收待人工/捕获工具恢复。
- 后续审计字段任务首条只读命令仍遇到 `CreateProcessAsUserW failed: 5`；同范围 require_escalated 重跑成功，不重复默认启动路径。
- 2026-10-28：显式系统PowerShell仍被执行器映射到WindowsApps pwsh，默认沙箱CreateProcessAsUserW失败5；原命令require_escalated成功。
- 2026-10-28：读取尚未交付的tasks/readable-api-result.md导致组合检查返回1；后续先Test-Path再读取。发布代理误写UI已真实渲染，主代理回读后按原验收证据更正Release说明。
- 2026-10-28：Claude UI任务最终403额度不足，进程退出1；stream result的subtype=success不足以判断完成，必须检查is_error及result。未重试耗尽渠道或替换模型；半成品保存到wip/bilingual-ui-0.3，待额度恢复继续。
- 2026-10-28：PowerShell 命令行中使用了 Bash 风格的 `{a,b}` 路径展开，触发 ParserError（“参数列表中缺少参数”）；后续使用 PowerShell 数组或逐个明确路径，不再使用该写法。
- 2026-10-28：apply_patch 同一补丁中删除并新增同一路径被拒绝（multiple operations target）；改为单个 Update File，原文件未被更改。
- 2026-10-28：gh release create 的 --target 使用短 SHA 返回 HTTP 422 target_commitish invalid；改为 git rev-parse HEAD 取得完整 SHA，后续发布固定使用完整 SHA。
- 2026-10-28 本机安装：默认沙箱首条读取仍报 CreateProcessAsUserW failed: 5；同范围 require_escalated 成功。新托盘启动被旧 artifacts/app 实例的单实例机制拦截；先核对旧 broker 无活动任务和有效授权，再关闭旧实例、启动安装版，并回读进程路径验证。
- 2026-10-28 0.4.0：安装器/验收脚本子代理的默认沙箱读取再次失败 CreateProcessAsUserW 5，require_escalated 成功；后续委派需明确首次使用已验证通道。Claude UI 调用遇到上游 503，保留原进程等待其有界重试，不并发重启或替换模型。
- 2026-10-28 0.4.0：137a363 提交后的 git push 遇到 GitHub SSL_ERROR_SYSCALL（443），本地提交成功、远端未更新；保留提交后单次重试推送。
- 2026-10-28 0.4.0 UI：读取尚未产出的 UI-0.4.0.md 返回退出码 1；改为 Test-Path 后读取。Claude 的复合 Bash 渲染命令因包含 head/echo 超出允许命令而被拒绝，改为已允许的 dotnet 直接构建与运行检查；未扩大工具权限。首次渲染检查 4 项失败为离线视觉树的 IsVisible 判断问题，Claude 改为 Visibility 判断后 190 项全部通过。
- 2026-10-28 0.4.0 安装前检查：对尚不存在的 Program Files/PwshMCP 使用 Get-Item，即使指定 SilentlyContinue 仍使组合命令退出 1；后续用 Test-Path 作为存在性判断，不把路径尚未安装记为构建失败。
- 2026-10-28 实机验收：安装完成但任务退出 1，协调器管道连接超时；已有授权 MCP 诊断得到 IOException: 客户端没有所需的特权。原因是整份 SACL 创建要求额外安全特权，改为仅设置 mandatory label（LABEL_SECURITY_INFORMATION / WRITE_OWNER）。只读代码图文件搜索无匹配返回 1；一次故障记录补丁上下文不存在导致整份补丁未应用，核对后重做。
- 2026-10-28：71c8fbe 首次推送遇 GitHub SSL_ERROR_SYSCALL，单次重试成功；修复构建与安装后的真实协调器测试通过。
- 2026-10-28 晚间实机批准：requires_user_elevation；只读进程令牌证实协调器 Elevated=1。Peer.Read 在原生 RunAsClient 内访问 WindowsIdentity.Name，触发 .NET RunImpersonated 的 AsyncLocal 捕获，后续 await 恢复普通客户端令牌。修复为回调内只捕获令牌，退出模拟后读取身份字段。读取误猜 Store.cs 路径失败后，通过 rg --files 找到 StateStore.cs，后续不猜路径。
- 2026-10-28 有效期弹出 UI：Claude Opus 5.5/CCTQ 返回 524 origin_response_timeout，result.is_error=true、CLI 退出 1，未产生 UI 改动；服务要求至少退避 120 秒后重试，不替换模型或并发重启。
- 2026-10-28 Peer 回归测试：子代理默认启动仍遇 CreateProcessAsUserW 5，同范围 require_escalated 可运行；初版管道握手挂起并占用构建输出，停止对应测试进程后改为先启动服务端读取，并加 10 秒连接超时。最终当前实现与旧逻辑对照均通过，细节见 tests/PwshMcp.Peer.Tests/NOTES.md。
- 2026-10-28 README 改版：搜索尚不存在的 .github 目录及误猜的 Host/FreshEnvironment.cs 报路径错误，后续先用 rg --files 确认。apply_patch 同一补丁删除再新增 README 再次被拒绝，原文件未修改；备份后拆为独立操作完成。不得再将同一路径的删除/新增放在一个补丁中。
- 2026-10-29 TaskHub 接入：默认沙箱 CreateProcessAsUserW 5，原范围 require_escalated 重试成功。误猜 App.xaml.cs 失败后经 rg --files 定位 App.cs；TaskHub 根目录没有 AGENTS.md / .git，后续先检查存在性，不对其执行 Git 操作。
- 2026-10-29 TaskHub 接入：rg 的路径参数含未展开 Mcp* 导致 Windows 路径语法错误，后续直接传已确认的 Mcp.cs 或使用 -g 过滤。
- 2026-10-29 恢复入口：读取 Claude 尚未创建的 RecoveryWindow.xaml 返回退出码 1；后续仅在文件存在后读取。诊断旧协调器任务 LastTaskResult=1，但旧版本未持久化异常；不得将推测当作已确认根因。
- 2026-10-29: plain `git push` failed because main has no upstream. Use explicit `git push origin main` for this checkout.
- 2026-10-29: diagnostic read included absent Tray/Runtime.cs and returned exit 1 despite suppressed output. Use rg --files/Test-Path before optional reads; no runtime action failed.
- 2026-10-29: Claude JSONL summary assumed message.content always contains block objects. Some events use strings; filter for dict blocks before accessing tool fields.
- 2026-10-29: optional source read assumed Shared/AdminNames.cs existed; constants are grouped elsewhere. Avoid guessed source filenames; enumerate paths before reading.
- 2026-10-29: packaging verification used unsupported --dir, and an optional Models.cs search guessed a missing file. Tray checks accept the output directory directly after --self-test; locate Args with a directory-scoped rg search.
- 2026-10-29: installed ctl status raced an intentional upgrade restart and returned empty stdout; use detached installer receipt across runtime replacement. Computer Use screenshot capture timed out; refreshed window selection and text-only accessibility succeeded.
- 2026-10-29: sandbox command startup again failed CreateProcessAsUserW 5; scoped require_escalated worked. Go was absent from PATH; use TaskHub tools/go_setup.py SDK discovery. Missing guessed TaskHub/scripts and Tray/MainVm.cs paths failed; MainVm is in Vms.cs. Avoid recursive TaskHub work enumeration because it contains SDK/cache trees.
- 2026-10-29: installed UI automation click failed with `coordinate input geometry is unavailable`; fresh window selection/activation followed by screenshot capture timed out. Stopped UI inputs; accessibility still verified the main window and status entries. Installed command acceptance initially read redacted `status.job.result.output`; use the separate `output` operation to retrieve command output.
- 2026-10-29: read-only recovery/status explanation initially assumed Tray/Copy.cs and RecoveryVm.cs; neither exists. File enumeration located text in Consts.cs and FixVm in Vms.cs. Reuse these verified paths.
- 2026-11-01 托盘内存与通知优化：首条只读命令显式指定系统 PowerShell，执行器仍映射 WindowsApps pwsh，CreateProcessAsUserW 5；原范围 require_escalated 成功。本轮后续命令复用该通道。Pinterest 参考刷新时 cua.getState 返回浏览器列表为空和 browser access host unavailable，保留既有索引，未声称完成账号核对或刷新。
- 2026-11-01 Claude 界面集成修复在代码写入后返回 HTTP 403 用户额度不足；停止继续调用，主代理对已落盘代码执行构建、通知与原生窗口测试，均通过。后续需要 Claude 开发时先恢复服务额度，不静默换模型。
- 2026-11-01 原生交互验收：隔离窗口启动成功，但 cua.getApp 返回 Computer Use app approval timed out；未取得点击验收结果，停止测试进程，复用已通过的自动原生窗口检查。再次交互前需完成应用授权。
- 2026-11-03 Grok 排障：默认沙箱启动仍报 CreateProcessAsUserW 5，显式系统 PowerShell 被执行器映射到 WindowsApps pwsh；原范围 require_escalated 成功，后续优先使用已连接的 pwsh MCP。通过 request_access 获得托盘批准后，管理员授权生效。

- 2026-11-03 界面修复委派：agy 已核实 gemini-4-argon-medium，但首轮返回 RESOURCE_EXHAUSTED/429、Individual quota reached（约 142 小时后恢复），无代码改动；等待用户决定本次替代执行者。CUA 读取 PwshMCP 可访问性树成功，但截图 FrameArrived 超时，点击缺少坐标几何；不重复发送点击。rg 的 Windows 路径通配符未展开且猜测 CodeView.cs 路径失败；先枚举确认实现位于 Code.cs。首次 git push 无 upstream，使用 git push --set-upstream origin main 成功。

- 2026-12-14 管理员权限自诊断验收时，隔离通道首次 dotnet build 返回失败（0 警告、0 错误），未显示具体原因。按仓库构建脚本使用 -m:1 并将输出级别改为 minimal 后构建成功，12 项集成检查通过。
- 2026-12-14 托盘更新时守护进程自动拉起旧实例，直接复制遇到文件锁。更新脚本的字符串参数 $Task 与局部变量 $task 同名，导致启动任务时名称为空。已区分变量并核对计划任务 Running，安装后实测权限标签及修复窗口。agy 目录未列出 gemini-3.8-flash-high，Chrome 标签列表未确认 YuC Profile，未刷新 Pinterest 或引用外部案例。
- 2026-12-14 热更新隔离测试在沙箱中首次提交命令时，命名管道访问返回 UnauthorizedAccessException。以沙箱外普通用户运行同一隔离测试通过。签名测试使用内存临时证书，未更改本机发布者配置。

### 2026-12-18 Windows 0.6.1 断管与执行器恢复

- 以下时间均为北京时间。12 月 17 日 23:34 左右执行器心跳停止，此时普通 Broker 仍在运行。23:39 两个 MCP 进程记录内存不足。23:58:40、次日 00:02:46 和 00:04:19 等多次 Broker 退出都有 `fatal IOException 800700E8` 和托盘退出码 1。单条 `client_disconnected IOException 80131620` 或状态探测超时不能证明进程退出。无法从旧版日志确定首次心跳停止的直接原因。
- Windows 隔离管道在服务端等待接入前关闭客户端，复现相同的 800700E8。修复后后续连接成功，300 次断连后同一进程仍能查询。暂停测试 Broker 9 秒，结果恢复回传，文件只追加一行。重启后未发出的任务过期，已经派发且缺少结果的任务保持 outcomeUnknown。同一请求没有再次执行。授权过期、撤销、晚到轮询、签名和热更新交接测试通过。
- 本机旧基线没有发布者证书，使用已获批的 SudoMCP 更新。00:20:01 旧执行器和旧 Broker 在安装结果回传前退出，保留 outcomeUnknown，未重放。独立核对 24 个文件与构建包一致，24 个原文件均已备份。移动运行中的映像会使 Windows 返回备份路径，旧管理员进程因此未通过路径校验。停止计划任务后仍有旧子进程占用管理员管道。确认空闲并核实映像身份后结束旧子进程，通过原 SudoMCP-Admin 任务启动新版。00:22:30 托盘记录 Broken → Ready。后续基线切换需留意启动器和实际管理员子进程的生命周期。
- 0.6.1 安装版连续查询通过。仅结束本次验收的空闲管理员执行器，下一条只读命令从 queued 自动恢复到 succeeded，管理员令牌和新版路径核验通过，授权 ID 与到期时间均未改变。真实主面板的连接和后台修复按钮均可用。中英文 WPF 检查共 1061 项通过。

### 2026-12-18 Windows 0.6.2 本机连续热更新

- 本机 0.6.1 已支持签名更新，但未固定发布者。首次启用脚本因管理员执行环境为 Windows PowerShell 5.1 而在版本检查处停止。调整启用和签名脚本后，通过已授权的 SudoMCP 原地固定本机发布者。私钥不可导出，仅允许管理员和 SYSTEM 访问，普通用户打开私钥被拒绝。
- 北京时间 00:52:33 切换至序号 1。旧版管理员执行器 16564 正在执行 65 秒的命令，新版执行器 84360 在旧命令结束前已成功完成另一条管理员命令。旧命令成功后旧执行器退出。原 MCP 连接发出的普通命令在新版以普通权限完成。
- 首次切换后，留驻的旧托盘启动器可能接收面板唤起信号。托盘退出前注销监听，并按版本区分信号。00:56:29 通过原托盘更新脚本切至序号 2，原启动入口成功打开 0.6.2 主面板，连接和管理员后台修复按钮可用。管理员命令在 releases\2 的 0.6.2 执行器 33376 上成功完成。
- 两次更新均保留 0.6.1 Broker 5936 和管理员协调进程 68976，托盘均显示 Online、Ready，授权标识与到期时间不变。未触发 UAC，未切换本机通行模式。通行模式交接、篡改与旧包拒绝及新版协调进程更新期间的并发状态查询在隔离环境验证。常驻组件自身的升级仍需维护安装。
