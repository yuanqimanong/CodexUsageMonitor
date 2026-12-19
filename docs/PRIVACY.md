# Privacy

## 结论

Codex Usage Monitor 通过本地 `codex app-server` 查询当前账号的额度。使用账号页时，
浏览器登录由官方 `codex login` 完成，监视器负责保存和切换本机文件凭据。
会话页以只读方式读取所选 Codex 数据目录，在本机统计速度和 Token 用量。

## 处理的数据

| 数据 | 用途 | 持久化 |
| --- | --- | --- |
| 额度比例、窗口标识、读取和重置时间 | 实时额度、倒计时和可选的七天趋势 | 默认仅内存。手动开启后仅当前账号的窗口摘要和按日累计降幅写入 DPAPI 加密的 `.history` 文件 |
| 用户自定义备注 | 区分本机账号 | 当前用户 DPAPI 加密的 `.label` 文件 |
| Codex 文件登录凭据、身份标识 | 识别当前账号、保存及切换账号 | 存档使用当前 Windows 用户的 DPAPI 加密。切换时先存档原账号 |
| 当前 ChatGPT 账号的完整邮箱、其他账号的脱敏邮箱、套餐、身份摘要 | 在账号页区分账号与工作区 | 从本机凭据读取，仅在界面显示 |
| 现存会话名称、日志路径、模型、事件时间、Token 数字 | 运行状态、速度和用量统计 | 否，仅内存 |
| 窗口位置、主题、置顶、吸附开关、沿边位置、页面、数据目录 | 恢复 UI | 是，`settings.json` |
| 未处理异常文本 | 本地排障 | 仅异常时写入 `last-error.txt` |
| EXE 版本和进程 ID | 本地状态检查 | 否 |
| 开机启动命令 | 当前用户登录时启动 | 是，HKCU Run 项 |
| 安装标记与可选旧启动命令 | 安全升级、卸载和恢复被显式替换的 Run 值 | 是，程序安装目录 |

## 不应收集的数据

- 浏览器密码、cookie 或浏览器存储
- Authorization header
- 付款信息或账单内容
- 聊天正文、提示词、工具参数和结果的持久副本
- 另一个 Windows 用户的资料
- 原始 app-server 响应日志

会话页通过 Windows 自带的 SQLite 以只读方式打开 `state_*.sqlite`，查询现存主会话的
编号、名称、模型、日志路径、更新时间和归档标记。只跟随其中近期更新的 `sessions` JSONL 日志，
不从遗留日志重建已删除会话。数据库读取使用正常 WAL 视图，可能由 SQLite 协调共享内存锁。
解析会经过包含消息和工具内容的行，临时对象处理后丢弃，仅保留统计所需的时间、计数和工具编号。
数据目录来自手动选择、`CODEX_HOME` 或当前用户的 `.codex`。
会话页不可见时暂停新的读取。真实名称会显示在面板中，公开截图前请检查。

## 数据位置

当前用户本地目录：

```text
%LOCALAPPDATA%\CodexUsageMonitor\settings.json
%LOCALAPPDATA%\CodexUsageMonitor\last-error.txt
%LOCALAPPDATA%\CodexUsageMonitor\rollback\
%LOCALAPPDATA%\CodexUsageMonitor\Accounts\
```

每个 Codex 主目录对应独立的账号存档子目录。存档使用 Windows DPAPI，只有同一 Windows 用户才能解密。
当前凭据损坏时，切换前会把原始文件加密保存为 `damaged-*.dpapi`，无法归属到具体账号。确认已恢复后可手动清理这些备份。
低额度和恢复提醒通过系统托盘显示，开关保存在窗口设置中。趋势文件在记录时滚动保留七个本地日期，停用并清空或移除账号存档会删除对应文件。长时间未使用的账号不会后台唤醒清理。健康检查与切换验证仅通过官方沙箱运行本地固定回显，不发送提示词。
宠物选择另存在同一私有目录下的 `.pet.json` 中，只记录样式标识。切换中断时会暂存恢复所需的目标账号指纹与样式标识，完成后清理。桌面宠物历史从本机 Codex 数据库只读获取。
更新凭据时，每个账号最多保留一份同样加密的上一版（`.previous`）。如果主存档损坏，监视器会核对备份的账号身份，核对成功后可用它切换。重新登录也能修复该账号的存档。
官方 CLI 在登录期间将文件凭据写到私有临时目录，操作完成后监视器清理该目录。若程序异常退出，下一次打开账号页或添加账号时会清理中断的登录目录。
点击“刷新额度”或切换到已保存的 ChatGPT 账号时，所查询的其他账号会短暂使用独立的私有目录和官方 app-server。客户端退出后核对账号并保存续期结果，再清理临时目录。只有用户请求时才查询其他账号。
切换时将目标凭据写入原 `CODEX_HOME\auth.json`；凭据不会写入 `settings.json`。

当前用户注册表：

```text
HKCU\Software\Microsoft\Windows\CurrentVersion\Run\CodexUsageMonitor
```

开机启动默认不强制开启。禁用或卸载时，仅当该值仍指向本项目安装路径才会移除。
如果用户显式使用 `-ForceStartupReplace`，安装标记会保存原 Run 命令，并在安全卸载时
恢复；普通安装不会保存其他程序的命令。恢复字段只在格式版本 2、安装路径和其他固定
字段全部有效时使用；实际恢复前还会再次确认当前 Run 值仍由本次安装持有。

## 网络边界

应用不含遥测或广告。它启动本地
`codex app-server` 子进程；该子进程会按照 Codex Desktop 的正常认证和服务流程与
OpenAI 通信。用户仍受其 Codex 产品条款和隐私政策约束。

只有在「关于」窗口点击「更新升级」后，监视器才会通过 HTTPS 请求 GitHub 上本项目的最新正式版信息。启动和打开「关于」窗口均不会查询更新。同版本会下载校验清单并在本机比对 SHA-256，确认安装新版时才下载 EXE。请求带有应用版本，GitHub 及其文件分发服务可见来源 IP。更新检查不会发送本机文件摘要、Codex 登录、账号备注、会话内容、设备标识或本地目录。直接运行版升级备份保留在 EXE 同目录。

## 日志风险

`last-error.txt` 可能包含异常堆栈、文件名或本机路径。它不应主动记录凭据，但公开
提交前仍需人工检查并移除：

- Windows 用户名和用户目录
- 内部项目路径
- 账号标识
- token、cookie、header 和原始响应

## 移除数据

保留设置卸载：

```powershell
.\scripts\Uninstall-CodexUsageMonitor.ps1
```

删除程序及本项目的设置、日志、回滚副本：

```powershell
.\scripts\Uninstall-CodexUsageMonitor.ps1 -RemoveSettings
```

卸载及 `-RemoveSettings` 都会保留账号存档。若要清除本工具保存的所有账号，先退出监视器，
再删除 `%LOCALAPPDATA%\CodexUsageMonitor\Accounts`。Codex 自己的当前登录由官方客户端管理。
