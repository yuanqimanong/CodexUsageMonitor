using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace CodexUsageMonitor
{
    internal sealed partial class AccountProfileService
    {
        internal static void RequireIdle(SessionReadResult result)
        {
            if (result.Sessions.Count != 0)
                throw new InvalidOperationException("检测到 " + result.Sessions.Count +
                    " 个运行中的会话，未关闭 Codex。请等任务结束后再切换。");
            if (result.Error != null || result.UnreadableSession)
                throw new InvalidOperationException("无法确认会话状态，未关闭 Codex。请先手动退出 Codex，再点「手动切换」。");
        }

        // The caller pauses the live quota service until the verified client exits.
        internal string SwitchChecked(string id, bool restart)
        {
            Action ensureIdle = delegate { RequireIdle(new LocalSessionReader(home).Read()); };
            if (restart) CodexDesktopRestart.Preflight(ensureIdle);
            else checkClients();
            ValidateSwitchTarget(id);
            var target = ListAccounts().FirstOrDefault(item => item.Id == id);
            if (target == null || (restart && (target.IsActive || target.ProfileUnavailable)))
                throw new InvalidOperationException("请核对目标账号。恢复备份请先退出 Codex，再点「使用备份」。");
            if (!target.IsActive && !target.ProfileUnavailable && target.Kind == "ChatGPT")
            {
                try { ReadSavedQuota(id, CancellationToken.None); }
                catch (Exception error)
                {
                    bool invalid;
                    UsageMonitorService.BuildFriendlyError(error, out invalid);
                    throw new InvalidOperationException(invalid
                        ? "目标登录已失效，未切换账号。请用“登录新账号”重新登录该账号。"
                        : "无法验证目标账号额度，未切换账号。请检查网络、刷新额度后重试。");
                }
            }

            string policy;
            try
            {
                using (var client = new AppServerClient())
                {
                    client.Start(home);
                    policy = SandboxSettings(client.ReadConfiguration());
                }
            }
            catch (Exception)
            {
                throw new InvalidOperationException("未能读取切换前的沙箱配置，未切换账号。请检查 CLI。");
            }

            string report = null;
            Action apply = delegate
            {
                Switch(id);
                report = VerifySwitch(id, policy);
            };
            if (restart)
            {
                // A new turn may have started during the network preflight.
                CodexDesktopRestart.Switch(ensureIdle, apply);
            }
            else apply();
            return report;
        }

        internal static string SandboxSettings(IDictionary<string, object> config)
        {
            if (config == null) throw new InvalidOperationException("无法读取沙箱配置。");
            var windows = JsonValue.AsObject(JsonValue.Get(config, "windows"));
            return string.Join("\n", JsonValue.GetString(config, "sandbox_mode"),
                JsonValue.GetString(windows, "sandbox"), JsonValue.GetString(config, "approval_policy"),
                AppServerClient.PreferMxc(config).ToString());
        }

        private string VerifySwitch(string id, string before)
        {
            const string changed = "切换后登录已变化，请核对当前账号。";
            try
            {
                Credential active = ReadLive(AuthPath);
                if (active == null || active.Info.Id != id) return changed;
                using (var client = new AppServerClient())
                {
                    client.Start(home);
                    var results = new List<string>();
                    var policy = SandboxSettings(client.ReadConfiguration());
                    results.Add(policy == before ? "沙箱配置未变" : "沙箱配置已变化，请检查");
                    results.Add(client.ProbeWindowsSandbox());
                    var applied = ReadPetRecord(AppliedPetPath, "owner", "selection");
                    if (applied != null && applied["owner"] == id)
                        results.Add(client.ReadDesktopPetConfig().Selection == applied["selection"]
                            ? "宠物已核对" : "宠物选择已变化，请检查");
                    else results.Add("宠物无记录");
                    if (active.AccountId == null) results.Add("无订阅额度");
                    else
                    {
                        try
                        {
                            var response = client.ReadRateLimits(TimeSpan.FromSeconds(12));
                            var owner = JsonValue.Get(response, "accountId");
                            if (owner != null && !string.Equals(owner as string, active.AccountId, StringComparison.Ordinal))
                                results.Add("额度归属异常，请刷新");
                            else
                            {
                                var snapshot = RateLimitParser.ParseForAccount(response, active.Info.Plan);
                                results.Add(snapshot.MostConstrainedWindow == null && snapshot.UnlimitedCredits != true
                                    ? "额度暂无窗口" : "额度已读取");
                            }
                        }
                        catch (Exception) { results.Add("额度未确认，请刷新"); }
                    }
                    Credential latest = ReadLive(AuthPath);
                    if (latest == null || latest.Info.Id != id) return changed;
                    return "登录已核对 · " + string.Join(" · ", results);
                }
            }
            catch (Exception) { return "登录文件已更新，部分检查未完成，请运行健康检查。"; }
        }
    }
}
