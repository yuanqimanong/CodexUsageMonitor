<p align="center">
  <img src="src/CodexUsageMonitor/Assets/CodexUsageMonitor-256.png" width="88" height="88" alt="Codex Usage Monitor 图标">
</p>

<h1 align="center">Codex Usage Monitor</h1>

<p align="center">鼠标移到屏幕边缘，查看 Codex 剩余额度、切换账号、跟踪正在运行的会话。</p>

<p align="center">
  <strong>Windows 10 / 11 x64</strong> ·
  <a href="https://github.com/yuanqimanong/CodexUsageMonitor/releases/tag/v3.2.0">v3.2.0 发布说明</a> ·
  <a href="https://github.com/yuanqimanong/CodexUsageMonitor/tree/v3.2.0">源码标签</a> ·
  <a href="docs/USAGE.md">使用指南</a>
</p>

## 下载与启动

已安装并登录 Codex Desktop 的用户，下载 **[Windows x64 单文件 EXE](https://github.com/yuanqimanong/CodexUsageMonitor/releases/download/v3.2.0/CodexUsageMonitor.exe)**，核对校验值后双击运行。无需管理员权限、Python 或额外的 API Key。EXE 未签名，[查看校验步骤](docs/USAGE.md#下载校验)。

[**Releases**](https://github.com/yuanqimanong/CodexUsageMonitor/releases) · [便携 ZIP](https://github.com/yuanqimanong/CodexUsageMonitor/releases/download/v3.2.0/CodexUsageMonitor-windows-x64.zip) · [Codex 插件](https://github.com/yuanqimanong/CodexUsageMonitor/releases/download/v3.2.0/codex-usage-monitor-plugin.zip) · [SHA256SUMS.txt](https://github.com/yuanqimanong/CodexUsageMonitor/releases/download/v3.2.0/SHA256SUMS.txt)

- **首次使用**　将鼠标移到屏幕边缘的半圆上展开面板。看不到半圆时，双击系统托盘图标。
- **已有安装**　右键托盘图标，打开 **关于 → 更新升级**。程序只在点击按钮时检查更新。

## Windows 沙箱设置

> [!IMPORTANT]
> 切换账号或重启 Codex 后，如果命令启动时报 Windows 错误 `3` 或 `1920`，请先查看 [官方 Windows 沙箱指南（中文）](https://learn.chatgpt.com/zh-Hans/docs/windows/windows-sandbox)。
>
> 设备支持 MXC 且策略允许时，可在 `config.toml` 的 `[features]` 段设置 **`prefer_mxc = true`**，保留现有回退配置。监视器不会自动修改这些设置。

<details>
<summary>如何测试 MXC、配置回退并验证桌面端</summary>

个人账号在兼容设备上通常已自动优先使用 MXC。桌面端命令运行正常时，无需手动修改。

**1. 测试兼容性。** 在项目目录打开 PowerShell，使用 Codex CLI 0.162.0 或更高版本执行下列命令。这次测试不会更改已保存的配置。

```powershell
codex -c windows.sandbox=mxc sandbox --include-managed-config --permission-profile :workspace -- cmd.exe /d /c echo MXC_OK
$LASTEXITCODE
```

**2. 设置偏好。** 输出 `MXC_OK` 且退出码为 `0` 后，如需手动启用，请先备份 Codex 配置文件。默认路径为 `$HOME\.codex\config.toml`，设置过 `CODEX_HOME` 时使用 `$env:CODEX_HOME\config.toml`。

只需在已有的 `[features]` 段中添加或修改 `prefer_mxc`。下面以 `elevated` 为回退示例，已有同名段或键时请勿重复添加。

```toml
[features]
prefer_mxc = true

[windows]
sandbox = "elevated"
```

测试失败时保留原配置，按官方文档检查设备支持和组织策略。

**3. 验证桌面端。** 保存工作，完全退出并重新打开 Codex。在新对话中让 Codex 用普通权限执行 `Get-Location`。「健康检查」中的只读回显只验证独立 CLI，桌面端需要单独验证。要回退时，恢复改动前的配置并重新打开 Codex。

</details>

## 面板功能

| 页面 | 可以做什么 |
| --- | --- |
| **额度** | 查看 5 小时和每周的剩余比例、重置时间与消费上限。可开启近 7 天趋势、低额度提醒和恢复提醒。 |
| **会话** | 查看运行中的会话名称、模型、状态、Token/s，以及输入、缓存输入、输出和思考用量。 |
| **账号** | 区分个人版和团队版，查看工作空间额度，刷新并保存各账号的七天趋势。支持备注、健康检查、切换账号和恢复桌面宠物。 |

## 切换账号

1. 在 **账号** 页确认当前邮箱，首次点击 **保存登录**。
2. 点击 **登录新账号**，按官方浏览器提示登录。新账号会加入列表，当前登录保持不变。
3. 点击 **刷新额度** 比较各账号。保存工作、结束运行中的任务并退出其他 Codex CLI。
4. Microsoft Store 版可点 **切换并重启**，确认后自动请求退出并重新打开桌面端。如果选择 **手动切换**，请先完全退出 Codex，切换后自行打开。

切换前会核对目标登录，验证失败时保留当前账号。切换后旧额度会清空，收到新账号的读数后再显示。账号管理需要 `file` 凭据存储，存档由当前 Windows 用户的 DPAPI 加密。分享截图前请遮挡邮箱和会话名称。

## 相关文档

- [使用指南](docs/USAGE.md) · 吸附与开机启动、额度提醒、账号恢复、插件安装、回退与卸载
- [隐私说明](docs/PRIVACY.md) · [安全反馈](SECURITY.md) · [Windows 兼容性](docs/WINDOWS-COMPATIBILITY.md)
- [参与开发](CONTRIBUTING.md) · [构建与发布](docs/RELEASE-PROCESS.md) · [MIT 许可证](LICENSE)

本项目由社区维护，与 OpenAI 无隶属关系。会话面板参考了 [Codex Pulse](https://github.com/Yamazzzx/codex-speed-panel) 和 [Agent Speed](https://github.com/zoefix/agent-speed)。
