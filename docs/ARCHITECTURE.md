# Architecture

## 目标

- 在 Windows 桌面持续显示 Codex rate-limit window 的已用比例和重置时间。
- 保持单文件、低依赖、按当前用户运行。
- 复用 Codex 的官方登录流程，支持在当前 Windows 用户下保存和切换文件凭据。
- 提供托盘、主题、置顶、侧边吸附、紧凑模式和开机启动。
- 允许 Codex 本地插件安全地启动、停止和检查状态。

## 非目标

- 不显示账单、余额、API 费用或消费金额。
- 不绕过 Codex 的限流、认证或客户端权限。
- 不抓取浏览器 cookie、Local Storage 或其他 Windows 用户的配置。
- 不提供远程控制、静默安装、遥测或云端账号系统。
- 不支持 Windows 32 位。

## 核心模块

| 模块 | 职责 |
| --- | --- |
| `App` | 单实例、显示/退出信号、后台启动和未处理异常日志 |
| `MainWindow` | WPF UI、托盘菜单、主题、方向化半圆状态和设置保存 |
| `AboutWindow` | 显示当前版本，响应用户手动发起的更新，关闭时丢弃尚未处理的查询和下载结果 |
| `UsageMonitorService` | 启动轮询、维护快照、重连和状态通知 |
| `AppServerClient` | 启动本地 `codex app-server`，执行初始化和 JSON-RPC 调用 |
| `AccountsPanel` / `AccountProfileService` | 在后台执行官方登录、保存 DPAPI 加密的账号存档、切换当前文件凭据 |
| `CodexDesktopRestart` | 核对本机应用包和进程所有者，正常关闭桌面客户端，等待退出后切换并重新激活 |
| `QuotaAlerts` | 按账号和额度窗口记录已提醒的最低阈值，所有账号共享 60 分钟低额度提醒间隔，恢复提醒独立判断 |
| `ReleaseUpdater` | 查询 GitHub 最新稳定版，校验摘要、清单和程序集，原位替换、启动确认及启动失败回退 |
| `CodexLocator` | 便携定位 `codex.exe`，支持可信环境变量覆盖 |
| `RateLimitParser` | 把 app-server 响应收敛为显示模型 |
| `ChatPanel` | 运行会话的单列卡片、速度与 Token 明细，可见时每 3 秒读取 |
| `LocalThreadCatalog` | 通过系统 winsqlite3 只读查询现存主会话，过滤删除、归档及后台会话 |
| `LocalSessionReader` | 活跃会话 JSONL 的尾部读取、增量跟随和缓存淘汰 |
| `SessionMetricsParser` | 新旧 Token 记录去重、调用耗时和工具间隔、缺失字段处理 |
| `SettingsStore` | 在当前用户的 LocalAppData 保存界面设置 |
| `StartupManager` | 管理当前用户的 `HKCU` Run 项 |
| `WindowEdgeSnapper` | 多显示器工作区、主边选择、边缘吸附、恢复和拖动状态 |
| `WindowBackdrop` / themes | Windows 背景效果和资源字典切换 |
| plugin scripts | 通过相对路径执行 bundled EXE，并输出稳定的状态对象 |

## 数据流

```text
Codex Desktop current-user installation
              │ portable executable discovery
              ▼
       trusted codex.exe
              │ child process: app-server
              ▼
        AppServerClient
              │ account/rateLimits/read
              ▼
        RateLimitParser
              │ in-memory display model
              ▼
     UsageMonitorService ─────► MainWindow / tray icon
```

显示模型只保存在内存。程序不会把原始 app-server 响应写入文件。

额度查询传入 `excludeResetCreditDetails` 跳过未展示的重置券详情，旧 CLI 返回无效参数时在剩余超时内改用无参数调用。每个连接只尝试一次参数降级。完整读取期间及响应后 250 ms 内的通知按同一次更新处理，独立通知触发的查询与上次读数至少相隔 5 秒。手动刷新和身份变化可提前唤醒查询，普通通知不会打断错误重试的等待。正常连接时仍每分钟兜底读取一次。确认文件凭据缺失后暂停额度客户端，保留本机身份检查。

账号切换先暂停额度服务，并等待本程序的 app-server 退出，再替换原 Codex 目录内的登录文件。额度服务按登录状态的版本丢弃旧查询响应，窗口同步清空主面板、贴边半圆和托盘。外部客户端更换文件凭据也会触发重连。

账号管理通过官方 `config/read` 确认凭据存储为 `file`，写入前重新查询。读取额度后，如果响应包含 `accountId` 且能读取当前文件登录的 `tokens.account_id`，监视器会比较两者。归属不一致时清空额度并延迟重连。

其他账号仅在用户请求时串行读取。每次查询持有本机存档锁，通过私有临时目录隔离凭据和工作目录，防止与保存、移除或切换并发。客户端退出后即使 RPC 失败也检查是否续期，核对身份和原存档后保存新凭据，然后清理临时目录。读数以账号指纹关联，当前账号卡片只显示身份匹配的实时快照。

健康检查复用最近两分钟内的实时查询结果和登录失败时的身份标识。检查沙箱配置和设置标记后，调用 `windowsSandbox/readiness`，仅就绪时通过 `command/exec` 在禁网只读策略下验证固定回显。切换完成后，在恢复常驻服务前核对账号、额度归属、沙箱策略和宠物选择。外部更改的宠物选择优先。

「切换并重启」在预检前后检查当前用户和会话内的进程树，核对桌面主进程的包族、应用标识及可执行文件。存在额外的独立进程时中止。桌面端运行时检查近期主会话，无法确认空闲时不请求退出。通过 Windows Restart Manager 按进程号和创建时间请求正常退出，不使用强制关闭标记。若客户端已退出，复用手动切换的进程检查，避免未配对的旧任务记录误阻止切换。写入前仍会复查进程和登录文件。

额度响应的 `individualLimit` 表示消费上限。团队成员使用的是工作空间点数，成员上限单独展示和记录，不参与团队套餐余量或恢复提醒判定。兼容旧版历史中的消费窗口标识。

额度趋势按 Codex 主目录和账号隔离。账号页「刷新额度」为当前账号的下一次匹配读数和其他账号的已验证读数创建或更新加密摘要。当前账号的后台轮询仅更新已开启的历史。其他账号在隔离查询完成、凭据和响应归属校验通过、临时目录清理后，仍持有存档锁时写入。切换预检不保存趋势。停用后通过空的 `.history-off` 标记阻止刷新重建历史，重新开启或移除账号时清理标记。查看历史仅按账号标识读取本地摘要。

## 状态与持久化

界面状态：

```text
Expanded ⇄ Compact (edge snap)
Visible ⇄ Hidden (tray)
Running → Exit (tray or --shutdown)
```

持久化文件：

- `%LOCALAPPDATA%\CodexUsageMonitor\settings.json`
- `%LOCALAPPDATA%\CodexUsageMonitor\last-error.txt`（仅未处理异常）
- `%LOCALAPPDATA%\CodexUsageMonitor\rollback\`（package installer）
- `<install directory>\.codex-usage-monitor-install.json`（安装所有权与可选启动项恢复信息）

可持久化的设置包括窗口位置、置顶、主题、吸附边缘、当前页面、沿边位置和数据目录。认证材料和 rate-limit 原始
响应不应写入设置。

会话页以只读 SQLite 查询结果为唯一清单，不扫描遗留日志发现会话。名称优先使用 `name`，空名称或旧版数据库回退到 `title`。
候选会话取数据库 `updated_at` 和文件修改时间中较新的活动时间，避免 Windows 延迟刷新文件时间造成漏显。运行状态由 JSONL 事件判断。每个候选日志首次
读取末尾 1 MiB，此后增量跟随，单轮最多读取 8 MiB，单行最多 2 MiB。半行和拆分的
UTF-8 字符等待后续追加，截断或替换后重新读取尾部。已完成、中断、删除、归档、后台
子会话和连续 5 分钟无更新的会话不显示。长时间静默的工具或思考可能暂时被隐藏。
卡片通过 ObservableCollection 原位更新，避免每轮重建控件导致滚动跳动。
窗口按最多 5 张卡片计算高度，超过 5 条时滚动。屏幕工作区不足时限制窗口高度并允许滚动，空列表使用紧凑提示区。
速度使用本地观测时间，在工具开始前结束计时，全部工具返回后开启下一段。
隐藏、收起和离开会话页后取消正在进行的扫描并暂停新任务。日志串行共用 64 KiB 读取缓冲区，跨块行单独暂存，处理后释放。文件未变化时跳过打开和解析，卡片仅在指标或元数据变化时更新。保留运行中的会话和最多 64 个近期非运行会话的解析状态。

透明主窗保留 `WindowStyle.None`，在 `SourceInitialized` 为原生窗口设置 `WS_EX_TOOLWINDOW` 并清除 `WS_EX_APPWINDOW`。趋势和关于窗口使用 WPF 的工具窗口样式。窗口仍支持点击激活和键盘输入。额度页仅在可见且重置时间未到时安排下一次倒计时更新，按实际显示的秒、分或小时边界唤醒。托盘图标仅在百分比或主题颜色改变时重绘。

吸附布局使用物理像素和当前显示器工作区，展开、收起共享稳定的沿边锚点。
悬停 180 ms 展开，离开 900 ms 后收起。窗口尺寸一次更新到位，展开内容使用 120 ms 淡入，遵循系统动画设置。
拖动吸附后立即收起。若鼠标仍在半圆内，等待移出后再允许悬停展开，避免松手后马上反弹。
拖拽事件与鼠标捕获归属同一个 Grid。空白区域移动超过系统拖动阈值后进入原生窗口移动循环，点击控件正常交互。松开、失去捕获、窗口失活或隐藏时清理待拖动状态。

## 异常处理

- 找不到 Codex：显示可恢复错误，等待用户安装、登录或设置可信覆盖路径。
- app-server 超时或退出：停止当前连接并由 service 进入重试。
- UI 未处理异常：尽力写入 `last-error.txt`，然后安全释放子进程和托盘资源。
- 第二实例：向已有实例发送显示信号后退出。
- `--shutdown`：向已有实例发送退出信号；生命周期脚本等待其自然退出，不强杀。
- 吸附或显示器变化：把窗口限制在当前工作区，并保存可恢复位置。

## 安全边界

可信：

- 当前发布包中的 EXE、脚本和静态资源
- 用户明确安装并信任的 Codex Desktop / `codex.exe`
- 当前 Windows 用户自己的 LocalAppData 和 HKCU

不可信或需要验证：

- 下载文件和 release hash
- `PATH` 中同名可执行文件
- `CODEX_USAGE_MONITOR_CODEX_EXE` 指定的路径
- app-server 输出长度、结构和字段值
- 用户准备公开分享的错误日志

程序以 `asInvoker` 运行，不需要提权。安装和开机启动均为 per-user 范围。
文件变更只接受不含 reparse point 的本机盘符路径。卸载使用 owned allowlist，并且只在
目录为空时删除目录本身；安装标记不是递归删除任意目录的授权。格式版本 2 的标记绑定
规范化安装目录并验证固定字段，损坏或路径不匹配的标记不授予修改权限。文件写入和删除
前会重新检查完整祖先链；HKCU Run 值也会在实际变更前重新读取。

## 部署

Standalone：

```text
%LOCALAPPDATA%\Programs\CodexUsageMonitor\CodexUsageMonitor.exe
```

Codex plugin：

```text
plugins\codex-usage-monitor\
  .codex-plugin\plugin.json
  assets\CodexUsageMonitor.exe
  scripts\
  skills\
```

两种部署包含相同的 Release EXE。PDB、源码构建目录和账号状态不进入部署包。

## 验收标准

- 干净 Windows 10/11 x64 当前用户无需管理员权限即可运行。
- 自动定位 Codex Desktop 时不依赖开发机用户名、盘符或安装版本哈希。
- Codex 已登录时能显示至少一个受支持的 rate-limit window。
- 未安装、未登录、超时和 app-server 退出时可恢复且不泄露凭据。
- 左右边使用 `30×52` DIP 纵向半圆，上下边使用 `52×30` DIP 横向半圆。
- 角落只保留一个主边，方向菜单切换时不继承旧的正交边状态。
- 半圆可双击展开，也可向屏幕内部拖离后恢复完整面板并继续移动。
- `100`、`--`、`∞` 等半圆数字完整显示，悬浮提示保留完整百分比。
- 安装、升级、回滚和卸载不会删除不属于本项目的文件或注册表值。
- 最终发布目录通过敏感信息复扫，且 EXE SHA-256 与清单一致。
