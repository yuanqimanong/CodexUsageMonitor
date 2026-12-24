using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace CodexUsageMonitor
{
    internal sealed partial class AccountProfileService
    {
        public string CheckHealth(string confirmedId, string rejectedId)
        {
            var results = new List<string>();
            try
            {
                CheckPath(Path.Combine(home, "config.toml"));
                using (var client = new AppServerClient())
                {
                    client.Start(home);
                    var config = client.ReadConfiguration();
                    if (AppServerClient.CredentialStore(config) != "file")
                        return "凭据存储非 file，账号管理不可用。请检查官方客户端的存储设置。";
                    string mode = JsonValue.GetString(config, "sandbox_mode");
                    string policy = mode == "read-only" || mode == "workspace-write" || mode == "danger-full-access"
                        ? mode : "默认或自定义";
                    results.Add("沙箱配置 " + policy + " / " + DescribeWindowsSandbox(config));
                    results.Add(client.ProbeWindowsSandbox());
                }
            }
            catch (Exception)
            {
                // RPC errors can contain fragments of user configuration.
                return "无法读取官方配置，请检查 CLI、目录权限和 config.toml。";
            }
            var accounts = ListAccounts();
            var active = accounts.FirstOrDefault(item => item.IsActive);
            results.Insert(0, LiveLoginDamaged ? "登录文件异常，请重新登录或切换存档" :
                active == null ? "未找到文件登录" : active.Kind == "API key" ? "API key 文件可读" :
                active.Id == confirmedId ? "当前登录已通过额度查询" :
                active.Id == rejectedId ? "登录失效，请重新登录" : "登录文件可读，在线状态待确认");
            int damaged = accounts.Count(item => item.ProfileUnavailable);
            results.Add(damaged == 0 ? "未发现损坏存档" : damaged + " 个存档异常，请检查备份或重新登录");
            return string.Join("。", results) + "。";
        }

        internal string DescribeWindowsSandbox(IDictionary<string, object> config)
        {
            var windows = JsonValue.AsObject(JsonValue.Get(config, "windows"));
            string sandbox = JsonValue.GetString(windows, "sandbox");
            if (sandbox == "mxc") return "MXC";
            bool preferMxc = AppServerClient.PreferMxc(config) == true;
            if (sandbox != "elevated" && sandbox != "unelevated")
                return preferMxc ? "优先 MXC" : "未指定或其他模式";

            // Legacy setup markers cannot tell us whether MXC is available.
            if (preferMxc) return "优先 MXC，回退 " + sandbox;
            if (sandbox == "unelevated") return sandbox;
            bool configured = File.Exists(Path.Combine(home, ".sandbox", "setup_marker.json")) &&
                Directory.Exists(Path.Combine(home, ".sandbox-secrets")) &&
                Directory.Exists(Path.Combine(home, ".sandbox-bin"));
            return configured ? "elevated · 已找到设置标记" : "elevated · 设置标记或目录缺失，请检查 Windows 设置";
        }

        internal void ValidateSwitchTarget(string id)
        {
            CheckFileStore(true);
            using (LockVault())
            {
                if (ReadStored(ProfilePath(id), id) == null && ReadStored(PreviousPath(id), id) == null)
                    throw new InvalidOperationException("目标账号存档不可用，请重新登录。");
            }
        }

        private string LabelPath(string id)
        {
            string path = Path.ChangeExtension(ProfilePath(id), ".label");
            CheckPath(path);
            return path;
        }

        private string ReadLabel(string id)
        {
            try
            {
                byte[] data = ProtectedData.Unprotect(ReadBytes(LabelPath(id), 8192), null,
                    DataProtectionScope.CurrentUser);
                string label = Encoding.UTF8.GetString(data);
                return ValidLabel(label) ? label : null;
            }
            catch (IOException) { }
            catch (CryptographicException) { }
            catch (InvalidOperationException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }

        private static bool ValidLabel(string value)
        {
            return value.Length <= 24 && !value.Any(char.IsControl);
        }

        public void RenameSaved(string id, string label)
        {
            label = (label ?? "").Trim();
            if (!ValidLabel(label)) throw new InvalidOperationException("备注最多 24 个字符，不允许换行。");
            using (LockVault())
            {
                string path = LabelPath(id);
                if (!File.Exists(ProfilePath(id)) && !File.Exists(PreviousPath(id)))
                    throw new InvalidOperationException("账号存档已变化，请刷新后重试。");
                if (label.Length == 0) File.Delete(path);
                else WriteAtomic(path, ProtectedData.Protect(Encoding.UTF8.GetBytes(label), null,
                    DataProtectionScope.CurrentUser), File.Exists(path), null);
            }
        }

        private string HistoryPath(string id)
        {
            string path = Path.ChangeExtension(ProfilePath(id), ".history");
            CheckPath(path);
            return path;
        }

        private string HistoryOffPath(string id)
        {
            string path = Path.ChangeExtension(ProfilePath(id), ".history-off");
            CheckPath(path);
            return path;
        }

        public void RemoveSaved(string id)
        {
            CheckFileStore(true);
            using (LockVault())
            {
                string primary = ProfilePath(id);
                string previous = PreviousPath(id);
                string label = LabelPath(id);
                string pet = PetPreferencePath(id);
                string history = HistoryPath(id);
                string historyOff = HistoryOffPath(id);
                Credential live = ReadLive(AuthPath);
                if (live != null && live.Info.Id == id)
                    throw new InvalidOperationException("不能移除当前账号，请先切换到其他账号。");
                // Delete the backup first so it cannot resurrect the profile. The
                // live login, sandbox, native pet files and sessions are never targets.
                File.Delete(label);
                File.Delete(history);
                File.Delete(historyOff);
                File.Delete(pet);
                File.Delete(previous);
                File.Delete(primary);
            }
        }
    }
}
