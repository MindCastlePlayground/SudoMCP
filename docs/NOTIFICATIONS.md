# 请求通知与快捷批准 / Request notifications

## 使用方式

**通行模式**默认关闭，打开后会批准本机和所有配对主机现有及新到的待批请求。每次确认自动批准后提示 4 秒，免打扰或全屏时静默通过。退出托盘后关闭。详见[多主机与授权范围](MULTI-HOST.md)。

- 新请求显示一个原生 WPF 窗口，位于鼠标所在屏幕工作区右下角，不抢键盘焦点，也不把批准设为默认回车按钮。默认开启音效，保留已有静音选择。托盘菜单可分别试听 0.75 秒的标准请求音和 0.40 秒的通行音。
- 弹窗展示任务名、客户端、授权范围和高亮命令，可选择有效期后直接批准，或进入详情。“稍后处理”和关闭只隐藏提醒，不拒绝请求；之后新到的请求仍会提醒。
- 同时只展示一个请求窗口。其他请求合并为数量提示；当前请求批准或失效后显示下一条。新请求不会替换鼠标下方的批准目标。
- 托盘右键 → **批准指定请求**，按任务名和客户端选择；或批量批准当前本机请求。本机快捷批准默认至注销，可在菜单调整。Linux 快捷批准仅限本次。
- 批量目标固定为打开菜单时的待处理请求；执行期间的新申请不会被批准。已处理或失效的请求会跳过，最后汇报批准数与未批准数。
- 手动免打扰与自动免打扰可分别开关，保存于当前用户的托盘设置。全屏始终静默；自动模式控制演示等其他 Windows 通知状态，默认开启。普通最大化窗口保留任务栏时不算全屏。
- 全屏或免打扰期间关闭自动弹窗和请求音效、保留待处理标记；退出后用一个窗口继续提醒，不批量弹出。免打扰不会批准、拒绝或延长请求。全屏时也抑制操作结果气泡。
- 提醒出现前预加载主窗口；隐藏或最小化闲置 10 秒后释放窗口和已加载输出。可见弹窗、正在批准或修复时暂缓回收，托盘与后台任务继续运行。
- 批准沿用受信任执行器通道，不自动唤起 UAC。离线时无法批准，可通过主窗口恢复入口修复。快捷批准与主窗口批准的授权范围一致，不限于展示的任务。

## English

New requests share one non-activating native window near the pointer's monitor corner. It shows the task, client, actual grant scope and highlighted commands. Choose a lifetime and approve, inspect details, or dismiss without denying. Approval has no default Enter shortcut.

The tray menu offers individual approval and a fixed batch of current Windows requests. The Windows duration defaults to sign-out and is adjustable. Linux quick approval covers one request. New arrivals never join a batch already selected. Results report approved and unapproved counts.

Full screen always suppresses popups, result balloons and request sounds. Manual muting and automatic muting for other Windows quiet states are independent, remembered options. Automatic muting is enabled by default. Deferred requests remain pending and resume in one window after muting ends. Sound is on by default and respects an existing mute setting. Preview either chime in the tray menu. Auto-approve is a separate switch, initially off. It approves pending and incoming requests on all paired hosts and this PC. A four-second notification follows each automatic approval unless muted or full screen. Exiting the tray turns auto-approve off.

The main window is preloaded before a new notification and released after 10 idle seconds while hidden or minimized. Visible notices and ongoing approval or repair operations defer teardown. Loaded output is released with the window and fetched again when requested.

## 设计与验收边界

沿用现有深浅色主题、字体、按钮、高亮与滚动条；中英文控件采用相同排列。内容区可滚动，操作区固定。使用纯内存传输验证授权，不通过测试批准本机真实申请。

新功能需要安装新版托盘后生效；源码测试、离线渲染和本机安装验收分别记录，不互相替代。

2026-10-30 本机安装：19 个发布文件全部与候选包 SHA256 一致，新托盘进程已运行；现有 MCP 连接执行普通命令成功。升级中发现停止管理员启动任务未结束旧协调器子进程，已通过一次管理员修复结束该旧进程并重启协调器。实际管道验收确认执行器就绪、非托盘批准/恢复均被拒绝。TaskHub 私有 host 哈希保持不变。新增 `scripts/update-notifications.ps1` 保存此次更新逻辑，替换文件前显式清理安装路径下的 admin 子进程；脚本须与 package 目录一起暂存到受保护目录，由管理员更新任务运行，不作为首次安装入口。

管理员验收工具现在捕获异常并返回退出码 1，不再触发 Windows 未处理异常弹窗。真实全屏切换、弹窗点击批准及免打扰交互仍待用户场景验收。

2026-10-29 验证：通知队列、免打扰默认值、过时请求与离线保护、批准结果及批量快照的内存测试通过；中英文离线渲染检查 1049 项通过；Release 发布包自检 821 项通过。原生窗口创建、重入激活、隐藏/显示和关闭/重开回归通过。发布包位于 `artifacts/notification-package`，本轮未替换本机安装版，真实全屏通知与安装后的批准流程尚未验收。
