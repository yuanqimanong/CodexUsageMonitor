# Codex Usage Monitor 使用指南

[返回首页](../README.md) · [下载 v3.0.0](https://github.com/yuanqimanong/CodexUsageMonitor/releases/tag/v3.0.0) · [隐私说明](PRIVACY.md)

## 下载校验

单文件版请同时下载 `CodexUsageMonitor.exe` 和 `SHA256SUMS.txt`。使用便携 ZIP 时，先核对下载页清单中的 ZIP 摘要，再完整解压。包内清单可用于核对解压后的 EXE。

在文件所在目录打开 PowerShell，执行对应的命令。

```powershell
Get-FileHash .\CodexUsageMonitor.exe -Algorithm SHA256
Get-FileHash .\CodexUsageMonitor-windows-x64.zip -Algorithm SHA256
```

将输出与清单中同名文件的值逐字比对。v3.0.0 的 EXE 未签名，Windows SmartScreen 可能显示提示。如果摘要不符，请勿运行，从项目发布页重新下载。

## 悬浮窗与开机启动

| 操作 | 效果 |
| --- | --- |
| 拖动面板顶部到屏幕边缘，松开鼠标 | 立即吸附并缩成贴边半圆 |
| 鼠标停在半圆上 | 短暂停留后展开，也可双击展开 |
| 鼠标移出面板 | 稍候自动收起 |
| 点击顶部的 `◇` | 保持展开，再点一次恢复自动收起 |
| 点击 `◈`，或右键半圆选择“切换皮肤” | 依次切换三种外观 |
| 点击 `◁` | 立即收起到边缘 |
| 拖住半圆向屏幕内移动 | 脱离吸附，恢复完整面板 |
| 点击 `×` | 隐藏到系统托盘 |
| 双击托盘图标 | 显示面板 |
| 右键托盘图标 | 刷新、置顶、切换主题、开关吸附或开机启动，也可查看关于信息或退出程序 |

面板会记住上次的页面、位置和主题。右键托盘图标，同时启用 **开机启动** 和 **屏幕边缘吸附**，下次登录 Windows 时会恢复停靠位置，首次默认靠右。关闭吸附时，开机启动后只显示托盘图标。

外观包括黑白极简、雾灰和赛博朋克。要完全关闭监视器，请在托盘菜单中选择 **退出**。

## 额度与提醒

- **对比账号**　点击 **账号 → 刷新额度**，监视器逐个查询已保存的 ChatGPT 账号，并显示剩余比例、重置时间和读取时间。其他账号的读数只保存在内存中。
- **查看窗口**　服务可能只返回周额度或个人额度。显示 `--` 代表当前没有可用读数。使用 API Key 登录时没有 ChatGPT 订阅窗口。
- **低额度提醒**　当前账号的剩余额度降至 20%、10% 或 5% 时触发。额度耗尽后，监视器须读到新的可用额度才会发送恢复提醒。两种提醒可在托盘菜单分别开关。
- **七天趋势**　进入 **额度 → 额度趋势** 手动开启。按本地日期累计同一窗口、同一重置周期内的降幅，单位为百分点。跨日、重置和缺失样本不补算。趋势用于观察变化，实际计费请查看账单。

趋势默认关闭。开启后仅为当前账号在本机加密保存，切换账号会关闭旧图表。选择停用并清空或移除该账号的存档会删除记录。

## 账号切换与恢复

账号管理支持 `file` 凭据存储。显式配置为 `keyring`、`auto` 或 `ephemeral` 时，账号页会提示不兼容。新账号通过官方登录流程在临时目录中登录，切换时更新原 Codex 数据目录中的 `auth.json`，共用原有项目和会话。

**切换前先保存工作。** 「切换并重启」会在预检前和关闭客户端前检查近期会话。仍有任务、无法确认状态或客户端未退出时会中止。长时间没有新日志的任务可能漏检，切换前请自行确认它们已结束。

| 现象 | 处理方法 |
| --- | --- |
| 需要区分相同邮箱的工作区 | 查看短标识并添加「备注」。当前账号需先「保存当前」，其他账号点「管理」。 |
| 验证目标登录失败 | 当前登录会保留。检查网络并「刷新额度」，提示「需登录」时用「登录新账号」重新授权。 |
| 提示「主存档不可用」 | 完全退出 Codex 后选择「使用备份」。当前账号可尝试「修复存档」。 |
| 当前登录文件损坏 | 选择已保存的账号或先登录新账号。监视器会加密保留损坏的文件。若文件被占用、无法读取或在切换中变动，会中止替换。 |
| 切换后未恢复宠物 | 完全退出 Codex，回到当前账号点击「重新应用」。各账号可以保留不同的自定义宠物或默认样式。 |
| 桌面端报 Windows 错误 3 或 1920 | 先按[首页的沙箱设置](../README.md#windows-沙箱设置)测试兼容性，再在新对话中验证。若仍报 `CreateProcessWithLogonW`，检查 Windows 事件查看器中的 AppXDeployment-Server 应用包注册错误。 |

**健康检查** 核对登录文件、最近的在线额度状态、存档和沙箱配置。独立 CLI 在禁网、只读条件下执行固定回显，不启动模型对话。切换后还会核对登录归属、额度响应、宠物选择、审批策略和 MXC 偏好。需要恢复宠物时，监视器通过官方配置接口更新 `desktop.selected-avatar-id`。详见[官方 Windows 沙箱指南](https://learn.chatgpt.com/zh-Hans/docs/windows/windows-sandbox)。

移除账号前先切走，再通过 **管理 → 移除存档** 删除该账号的本机存档、上一版凭据、备注、趋势和宠物偏好。Codex 本地会话和宠物文件会保留。

## 会话与 Token 统计

每张卡对应一条正在运行的主会话。面板每 3 秒刷新一次，超过 5 条或屏幕高度不足时可滚动查看。收起面板、隐藏或离开会话页后暂停读取。已结束、中断、删除、归档及后台审查会话会被过滤。连续 5 分钟没有新记录的会话会暂时隐藏，写入新记录后恢复。

| 指标 | 计算方式 |
| --- | --- |
| Token/s | 最近一次已完成调用的输出 Token 数除以可识别的响应耗时，计入等待和思考，扣除能识别的工具执行时间。 |
| 输入、缓存输入 | 输入已包含缓存命中的部分。 |
| 输出、思考输出 | 输出已包含推理用量。 |

累计总量只需将输入和输出相加。悬停可查看完整数值，`k` 表示千，`M` 表示百万。首次模型调用未完成或日志缺少时间边界时，速度显示 `—`。

会话列表为空时，确认本机有正在运行的任务。默认读取 `CODEX_HOME`，未设置时读取用户主目录下的 `.codex`。点 **数据目录** 选择包含 `state_*.sqlite` 和 `sessions` 的目录，再刷新列表。仅保存在云端的会话和压缩日志暂不支持。

## 安装 Codex 插件

1. 从 [v3.0.0 发布页](https://github.com/yuanqimanong/CodexUsageMonitor/releases/tag/v3.0.0) 下载 `Source code (zip)` 和 `codex-usage-monitor-plugin.zip`。
2. 解压源码包。将插件包的全部内容，包括隐藏目录 `.codex-plugin`，覆盖到源码中的 `plugins/codex-usage-monitor`。
3. 在包含 `.agents` 的源码根目录打开 PowerShell，执行以下命令。

```powershell
codex plugin marketplace add (Resolve-Path '.').Path
codex plugin add codex-usage-monitor@codex-usage-monitor-local
```

安装或更新后新建一个 Codex 对话，可要求「启动 Codex Usage Monitor」「查看运行状态」「停止 Codex Usage Monitor」或「启用开机启动」。卸载请使用 Codex 插件管理界面。

## 更新、回退与卸载

**直接运行版**　右键托盘图标，打开 **关于 → 更新升级**。同版本只核对本地文件与发布版的 SHA-256。发现新版并确认后，程序会核对 GitHub 附件摘要、校验清单、程序集名称和版本，再替换并重启。原位更新需要本机可写的固定磁盘目录，并保留文件名 `CodexUsageMonitor.exe`。

如需回退，退出监视器后移开当前 EXE，将同目录下的 `CodexUsageMonitor.exe.*.bak` 备份改回原文件名。卸载时先在托盘菜单关闭开机启动，再退出并移除程序文件。

**脚本安装版**　使用原安装方式更新。在仓库根目录执行安装命令前，先将示例路径替换为已校验的 EXE 路径。默认安装位置为 `%LOCALAPPDATA%\Programs\CodexUsageMonitor`。

```powershell
.\scripts\Install-CodexUsageMonitor.ps1 -SourceExecutable 'C:\Downloads\CodexUsageMonitor.exe' -Start
```

需要回退到上一版时，单独运行以下命令。

```powershell
.\scripts\Rollback-CodexUsageMonitor.ps1 -Start
```

卸载脚本安装的监视器时，单独运行以下命令。

```powershell
.\scripts\Uninstall-CodexUsageMonitor.ps1
```

卸载默认保留设置。添加 `-RemoveSettings` 时会清理设置、错误日志和回滚副本。账号存档仍会保留，如需删除请先在账号页移除。

## 本地数据

- 设置保存在 `%LOCALAPPDATA%\CodexUsageMonitor\settings.json`。账号存档位于同目录下的 `Accounts`，由当前 Windows 用户的 DPAPI 加密。
- 额度由本机 `codex app-server` 按官方流程联网查询。监视器只读打开会话数据库，在本地处理活跃会话的 JSONL 日志，处理后丢弃消息和工具内容。
- 截图或提交问题前，请检查邮箱、会话名称和本机路径。详见[隐私说明](PRIVACY.md)。
