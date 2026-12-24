using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace CodexUsageMonitor
{
    internal sealed class AccountProfileInfo
    {
        public string Id { get; internal set; }
        public string ShortId { get; internal set; }
        public string DisplayName { get; internal set; }
        public string Label { get; internal set; }
        public string MaskedEmail { get; internal set; }
        public string ActiveEmail { get; internal set; }
        public string Plan { get; internal set; }
        public string Kind { get; internal set; }
        public bool IsActive { get; internal set; }
        public bool IsSaved { get; internal set; }
        public bool ProfileUnavailable { get; internal set; }
    }

    internal sealed partial class AccountProfileService
    {
        private const int MaxAuthBytes = 1024 * 1024;
        private static readonly object configGate = new object();
        private static string checkedHome, checkedDigest, checkedStore;
        private static DateTime refreshConfigAfter;
        private readonly string home;
        private readonly string vault;
        private readonly Action checkClients;
        private readonly Action<string, CancellationToken> login;

        public AccountProfileService()
            : this(LocalSessionReader.DefaultHome(), Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CodexUsageMonitor", "Accounts"), CheckClients, RunLogin) { }

        internal AccountProfileService(string codexHome, string accountsDirectory,
            Action checkClients, Action<string, CancellationToken> login)
        {
            home = Path.GetFullPath(codexHome);
            // Separate portable/custom homes even under the same Windows account.
            string normalized = home.TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant();
            vault = Path.Combine(accountsDirectory, Hash(normalized).Substring(0, 32));
            this.checkClients = checkClients;
            this.login = login;
        }

        private string AuthPath { get { return Path.Combine(home, "auth.json"); } }

        public static string GetActiveIdentity()
        {
            string ignored;
            return GetActiveIdentity(out ignored);
        }

        public static string GetActiveIdentity(out string accountId)
        {
            string ignored;
            return GetActiveIdentity(out accountId, out ignored);
        }

        internal static string GetActiveIdentity(out string accountId, out string plan)
        {
            var service = new AccountProfileService();
            service.CheckFileStore();
            Credential current = ReadLive(service.AuthPath);
            accountId = current == null ? null : current.AccountId;
            plan = current == null ? null : current.Info.Plan;
            return current == null ? string.Empty : current.Info.Id;
        }

        public bool LiveLoginDamaged { get; private set; }

        public IList<AccountProfileInfo> ListAccounts()
        {
            CheckFileStore();
            byte[] raw;
            Credential current = InspectLive(out raw, true);
            LiveLoginDamaged = raw != null && current == null;
            CheckPath(vault);
            Dictionary<string, AccountProfileInfo> result = new Dictionary<string, AccountProfileInfo>();
            if (Directory.Exists(vault))
            {
                CleanInterruptedLogins();
                var ids = Directory.EnumerateFiles(vault, "*.bin").Concat(Directory.EnumerateFiles(vault, "*.previous"))
                    .Select(Path.GetFileNameWithoutExtension).Where(ValidProfileId).Distinct(StringComparer.Ordinal);
                foreach (string id in ids)
                {
                    AccountProfileInfo info = ListProfile(id);
                    result.Add(info.Id, info);
                }
            }
            if (current != null)
            {
                AccountProfileInfo archived;
                if (result.TryGetValue(current.Info.Id, out archived))
                {
                    current.Info.IsSaved = archived.IsSaved;
                    current.Info.Label = archived.Label;
                    current.Info.ProfileUnavailable = archived.ProfileUnavailable;
                }
                current.Info.IsActive = true;
                result[current.Info.Id] = current.Info;
            }
            return result.Values.OrderByDescending(x => x.IsActive)
                .ThenBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        public void SaveCurrent()
        {
            CheckFileStore(true);
            using (LockVault())
            {
                Credential current = ReadLive(AuthPath);
                if (current == null)
                    throw new InvalidOperationException("未找到当前 Codex 文件登录。");
                Save(current);
            }
        }

        public void Login(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            CheckFileStore(true);
            EnsureVault();
            CleanInterruptedLogins();
            string isolatedHome = Path.Combine(vault, "login-" + Guid.NewGuid().ToString("N"));
            // The OS releases this lease on abnormal process exit. A subsequent visit
            // to the accounts tab can then remove any interrupted plaintext login.
            using (var lease = OpenLoginLease(isolatedHome))
            {
                CreatePrivateDirectory(isolatedHome);
                try
                {
                    login(isolatedHome, cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    Credential added = ReadLive(Path.Combine(isolatedHome, "auth.json"));
                    if (added == null)
                        throw new InvalidOperationException("官方 Codex 登录未生成文件凭据。");
                    using (LockVault())
                    {
                        cancellation.ThrowIfCancellationRequested();
                        Save(added, fromLogin: true);
                    }
                }
                finally
                {
                    DeleteLoginDirectory(isolatedHome);
                }
            }
        }

        private static FileStream OpenLoginLease(string directory)
        {
            string path = directory + ".lease";
            CheckPath(path);
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 4096, FileOptions.DeleteOnClose);
        }

        private void CleanInterruptedLogins()
        {
            foreach (string directory in Directory.GetDirectories(vault, "login-*"))
            {
                if (!Regex.IsMatch(Path.GetFileName(directory), @"\Alogin-[a-f0-9]{32}\z"))
                    continue;
                FileStream lease;
                try { lease = OpenLoginLease(directory); }
                catch (IOException) { continue; } // Another monitor still owns it.
                using (lease) { DeleteLoginDirectory(directory); }
            }
        }

        private void DeleteLoginDirectory(string directory)
        {
            if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(directory)), Path.GetFullPath(vault),
                StringComparison.OrdinalIgnoreCase) ||
                !Regex.IsMatch(Path.GetFileName(directory), @"\Alogin-[a-f0-9]{32}\z"))
                throw new InvalidOperationException("临时登录目录无效。");
            CheckPath(directory);
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }

        public void Switch(string id)
        {
            CheckFileStore(true);
            using (LockVault())
            {
                string path = ProfilePath(id);
                Credential target = ReadStored(path, id);
                checkClients();
                if (target == null)
                {
                    target = ReadStored(PreviousPath(id), id);
                    if (target == null)
                        throw new InvalidOperationException("此账号存档无法读取，请重新登录该账号，或从当前登录修复存档。");
                    StoreCredential(path, target);
                }
                byte[] expected;
                Credential current = InspectLive(out expected);
                if (expected != null && current == null)
                {
                    string recovery = Path.Combine(vault, "damaged-" + Guid.NewGuid().ToString("N") + ".dpapi");
                    CheckPath(recovery);
                    WriteAtomic(recovery, ProtectedData.Protect(expected, null, DataProtectionScope.CurrentUser), false, null);
                }
                FinishPendingPetSwitch(current);
                if (current != null)
                {
                    // Archive the outgoing identity first, including current refresh tokens.
                    Credential archived = Save(current);
                    if (current.Info.Id == id)
                        target = archived;
                    if (target.Bytes.SequenceEqual(current.Bytes))
                        return;
                }
                CheckPath(home);
                Directory.CreateDirectory(home);
                if (current == null || current.Info.Id != target.Info.Id)
                    PreparePetSwitch(current, target);
                WriteAtomic(AuthPath, target.Bytes, expected != null, delegate
                {
                    checkClients();
                    byte[] latest = ReadLiveBytes(AuthPath);
                    if (latest == null ? expected != null :
                        expected == null || !latest.SequenceEqual(expected))
                        throw new InvalidOperationException("Codex 登录已在外部更新，请刷新后再切换。");
                });
                FinishPendingPetSwitch(target);
            }
        }

        private void CheckFileStore(bool forWrite = false)
        {
            string config = Path.Combine(home, "config.toml");
            CheckPath(config);
            if (!Directory.Exists(home))
            {
                if (!forWrite) return;
                Directory.CreateDirectory(home);
            }
            lock (configGate)
            {
                string digest = ConfigDigest(config);
                // Managed policies can change without touching config.toml. Bound the
                // cache for polling, and always recheck the effective store before writing.
                if (forWrite || !string.Equals(checkedHome, home, StringComparison.OrdinalIgnoreCase) ||
                    checkedDigest != digest || DateTime.UtcNow >= refreshConfigAfter)
                {
                    checkedHome = home;
                    checkedDigest = digest;
                    checkedStore = null;
                    try
                    {
                        using (var client = new AppServerClient())
                        {
                            client.Start(home);
                            checkedStore = client.ReadCredentialStore();
                            refreshConfigAfter = DateTime.UtcNow.AddMinutes(5);
                        }
                    }
                    catch (Exception error)
                    {
                        if (!(error is Win32Exception || error is InvalidOperationException || error is TimeoutException ||
                              error is IOException || error is UnauthorizedAccessException || error is System.Security.SecurityException))
                            throw;
                        // A config/read error may quote the contents of config.toml. Only show a
                        // local diagnostic, and bound retries while a bad configuration persists.
                        refreshConfigAfter = DateTime.UtcNow.AddSeconds(30);
                    }
                    if (checkedDigest != ConfigDigest(config))
                    {
                        checkedHome = null;
                        checkedStore = null;
                        throw new InvalidOperationException("Codex 配置在读取过程中发生变化，请重试。");
                    }
                }
                if (checkedStore == null)
                    throw new InvalidOperationException("官方 Codex 未能读取有效配置，请检查 config.toml 和 CLI 版本后重试。");
                if (checkedStore != "file")
                    throw new InvalidOperationException("账号管理仅支持 Codex 的 file 凭据存储，请在官方客户端确认当前存储方式。");
            }
        }

        private static string ConfigDigest(string config)
        {
            try
            {
                using (var input = new FileStream(config, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sha = SHA256.Create())
                    return Convert.ToBase64String(sha.ComputeHash(input));
            }
            catch (FileNotFoundException) { return null; }
        }

        internal static void CheckClients()
        {
            var clients = CurrentClients();
            if (clients.Count != 0)
                throw new InvalidOperationException(ClientHint(clients.First()));
        }

        internal static string ClientHint(KeyValuePair<int, string> client)
        {
            return client.Value == "ChatGPT"
                ? "桌面进程 ChatGPT.exe（PID " + client.Key + "）仍在运行。请从托盘退出，或选择「切换并重启」。"
                : "codex.exe（PID " + client.Key + "）仍在运行。请退出独立 CLI，并等待后台进程结束。";
        }

        internal static Dictionary<int, string> CurrentClients()
        {
            var clients = new Dictionary<int, string>();
            int session;
            using (Process self = Process.GetCurrentProcess()) session = self.SessionId;
            SecurityIdentifier currentUser;
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent()) currentUser = identity.User;
            // The caller has already joined the monitor's own app-server.
            foreach (string processName in new[] { "ChatGPT", "codex" })
            {
                foreach (Process client in Process.GetProcessesByName(processName))
                {
                    using (client)
                    {
                        try
                        {
                            if (client.SessionId == session && IsUserProcess(client.Id, currentUser))
                                clients[client.Id] = processName;
                        }
                        catch (InvalidOperationException) { } // Already exited.
                    }
                }
            }
            return clients;
        }

        internal static bool IsUserProcess(int pid, SecurityIdentifier user)
        {
            // Process.Handle requests broad access. Query only the owner of the process token
            // so that another Windows user's Codex in the same terminal session is excluded.
            const int QueryLimitedInformation = 0x1000, TokenQuery = 8, InvalidParameter = 87;
            using (SafeFileHandle process = OpenProcess(QueryLimitedInformation, false, pid))
            {
                if (process.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == InvalidParameter) return false; // Process already exited.
                    throw new Win32Exception(error);
                }
                SafeFileHandle token;
                if (!OpenProcessToken(process, TokenQuery, out token))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                using (token)
                using (var owner = new WindowsIdentity(token.DangerousGetHandle()))
                    return user.Equals(owner.User);
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeFileHandle OpenProcess(int access, bool inherit, int processId);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(SafeFileHandle process, int access, out SafeFileHandle token);

        internal static void RunLogin(string isolatedHome, CancellationToken cancellation)
        {
            ProcessStartInfo start = new ProcessStartInfo
            {
                FileName = CodexLocator.FindExecutable(),
                Arguments = "login -c cli_auth_credentials_store=file",
                WorkingDirectory = isolatedHome,
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.EnvironmentVariables["CODEX_HOME"] = isolatedHome;
            foreach (string key in new[] { "OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_ACCESS_TOKEN" })
                start.EnvironmentVariables.Remove(key);
            using (Process child = new Process { StartInfo = start })
            {
                cancellation.ThrowIfCancellationRequested();
                if (!child.Start()) throw new InvalidOperationException("无法启动官方 Codex 登录。");
                try
                {
                    child.BeginOutputReadLine();
                    child.BeginErrorReadLine();
                    Stopwatch timer = Stopwatch.StartNew();
                    while (!child.WaitForExit(150))
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (timer.Elapsed > TimeSpan.FromMinutes(10))
                            throw new InvalidOperationException("浏览器登录已超时，请重新添加账号。");
                    }
                    cancellation.ThrowIfCancellationRequested();
                    if (child.ExitCode != 0)
                        throw new InvalidOperationException("官方 Codex 登录未完成，请重试。");
                }
                finally
                {
                    if (!child.HasExited)
                    {
                        try { child.Kill(); } catch (InvalidOperationException) { }
                        child.WaitForExit();
                    }
                }
            }
        }

        private sealed class Credential
        {
            public string AccountId;
            public string ChatGptUserId;
            public AccountProfileInfo Info;
            public DateTimeOffset Refreshed;
            public long? Issued;
            public string SessionToken;
            public byte[] Bytes;
        }

        private static Credential Parse(byte[] raw, bool includeActiveEmail = false)
        {
            try
            {
                JavaScriptSerializer parser = new JavaScriptSerializer { MaxJsonLength = MaxAuthBytes };
                var root = JsonValue.AsObject(parser.DeserializeObject(Encoding.UTF8.GetString(raw).TrimStart('\uFEFF')));
                string mode = JsonValue.Get(root, "auth_mode") as string;
                string apiKey = JsonValue.Get(root, "OPENAI_API_KEY") as string;
                string account = null;
                string chatGptUserId = null;
                var info = new AccountProfileInfo();
                long? issued = null;
                string sessionToken = null;
                if ((mode == null || mode == "apikey") && !string.IsNullOrWhiteSpace(apiKey))
                {
                    info.Id = "api-" + Hash(apiKey);
                    info.Kind = "API key";
                    info.Plan = "API key";
                }
                else
                {
                    if (mode != null && mode != "chatgpt") throw new FormatException();
                    var tokens = JsonValue.AsObject(JsonValue.Get(root, "tokens"));
                    account = Required(tokens, "account_id");
                    Required(tokens, "access_token");
                    sessionToken = Required(tokens, "refresh_token");
                    string[] token = Required(tokens, "id_token").Split('.');
                    if (token.Length != 3) throw new FormatException();
                    string part = token[1].Replace('-', '+').Replace('_', '/');
                    part = part.PadRight((part.Length + 3) / 4 * 4, '=');
                    var claims = JsonValue.AsObject(parser.DeserializeObject(Encoding.UTF8.GetString(Convert.FromBase64String(part))));
                    issued = JsonValue.GetInt64(claims, "iat");
                    // Claims identify a local profile only. Codex validates credentials online.
                    info.Id = "chatgpt-" + Hash(Required(claims, "sub") + "\0" + account);
                    info.Kind = "ChatGPT";
                    string email = JsonValue.Get(claims, "email") as string;
                    int at = string.IsNullOrEmpty(email) ? -1 : email.LastIndexOf('@');
                    if (at > 0 && at < email.Length - 1 && email.Length <= 254 && !email.Any(char.IsControl))
                    {
                        info.MaskedEmail = email[0] + "***" + email.Substring(at);
                        if (includeActiveEmail) info.ActiveEmail = email;
                    }
                    var auth = JsonValue.AsObject(JsonValue.Get(claims, "https://api.openai.com/auth"));
                    chatGptUserId = JsonValue.Get(auth, "chatgpt_user_id") as string;
                    if (string.IsNullOrWhiteSpace(chatGptUserId))
                        chatGptUserId = JsonValue.Get(auth, "user_id") as string;
                    string plan = JsonValue.Get(auth, "chatgpt_plan_type") as string;
                    if (plan != null && plan.Length <= 60 && !plan.Any(char.IsControl)) info.Plan = plan;
                }
                info.ShortId = info.Id.Substring(info.Id.IndexOf('-') + 1, 8);
                info.DisplayName = (info.MaskedEmail ?? info.Kind) + " · " + info.ShortId;
                DateTimeOffset refreshed;
                DateTimeOffset.TryParse(JsonValue.Get(root, "last_refresh") as string, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out refreshed);
                return new Credential { Info = info, AccountId = account, ChatGptUserId = chatGptUserId,
                    Bytes = raw, Refreshed = refreshed, Issued = issued, SessionToken = sessionToken };
            }
            catch (Exception error)
            {
                if (!(error is ArgumentException || error is InvalidOperationException || error is FormatException))
                    throw;
                // Parser messages can contain fragments of the input credential.
                throw new InvalidOperationException("无法识别 Codex 登录。请使用官方 ChatGPT 或 API key 文件登录。");
            }
        }

        private static string Required(IDictionary<string, object> values, string key)
        {
            string value = JsonValue.Get(values, key) as string;
            if (string.IsNullOrWhiteSpace(value)) throw new FormatException();
            return value;
        }

        private static Credential ReadLive(string path, bool includeActiveEmail = false)
        {
            byte[] raw = ReadLiveBytes(path);
            return raw == null ? null : Parse(raw, includeActiveEmail);
        }

        // Only content errors are recoverable. Path, size and sharing checks must
        // succeed before offering to replace even a zero-length credential.
        private Credential InspectLive(out byte[] raw, bool includeActiveEmail = false)
        {
            raw = ReadLiveBytes(AuthPath);
            if (raw == null) return null;
            try { return Parse(raw, includeActiveEmail); }
            catch (InvalidOperationException) { return null; }
        }

        private static byte[] ReadLiveBytes(string path)
        {
            CheckPath(path);
            try { return ReadBytes(path, allowEmpty: true); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private static byte[] ReadBytes(string path, int maxBytes = MaxAuthBytes, bool allowEmpty = false)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if ((!allowEmpty && file.Length == 0) || file.Length > maxBytes)
                    throw new InvalidOperationException("登录文件大小异常。");
                byte[] bytes = new byte[(int)file.Length];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int read = file.Read(bytes, offset, bytes.Length - offset);
                    if (read == 0) throw new EndOfStreamException();
                    offset += read;
                }
                return bytes;
            }
        }

        private string ProfilePath(string id)
        {
            if (!ValidProfileId(id))
                throw new InvalidOperationException("账号标识无效，请刷新列表。");
            string path = Path.Combine(vault, id + ".bin");
            CheckPath(path);
            return path;
        }

        private static bool ValidProfileId(string id)
        {
            return id != null && Regex.IsMatch(id, @"\A(?:api|chatgpt)-[a-f0-9]{64}\z");
        }

        private string PreviousPath(string id)
        {
            string path = Path.ChangeExtension(ProfilePath(id), ".previous");
            CheckPath(path);
            return path;
        }

        private AccountProfileInfo ListProfile(string id)
        {
            bool damaged = true;
            Credential credential = null;
            try
            {
                credential = ReadStored(ProfilePath(id), id);
                damaged = credential == null;
                if (damaged) credential = ReadStored(PreviousPath(id), id);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (InvalidOperationException) { } // A reparse point cannot be followed.
            var info = credential == null ? new AccountProfileInfo
            {
                Id = id,
                ShortId = id.Substring(id.IndexOf('-') + 1, 8),
                Kind = id.StartsWith("api-", StringComparison.Ordinal) ? "API key" : "ChatGPT"
            } : credential.Info;
            info.ProfileUnavailable = damaged;
            info.Label = ReadLabel(id);
            info.IsSaved = credential != null;
            return info;
        }

        // Read an existing DPAPI snapshot without exposing its contents. Missing, truncated,
        // undecryptable or mismatched data can be repaired. File permission/locking errors
        // propagate on writes, so they cannot accidentally authorize replacement.
        private static Credential ReadStored(string path, string id)
        {
            try
            {
                byte[] bytes = ReadBytes(path, MaxAuthBytes + 16384);
                Credential result = Parse(ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser));
                return result.Info.Id == id ? result : null;
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (InvalidOperationException) { return null; }
            catch (CryptographicException) { return null; }
        }

        private static void StoreCredential(string path, Credential value)
        {
            byte[] bytes = ProtectedData.Protect(value.Bytes, null, DataProtectionScope.CurrentUser);
            WriteAtomic(path, bytes, File.Exists(path), null);
        }

        private Credential Save(Credential current, bool fromLogin = false)
        {
            string id = current.Info.Id;
            string path = ProfilePath(id);
            string previousPath = PreviousPath(id);
            Credential saved = ReadStored(path, id);
            Credential displaced = saved;
            if (fromLogin)
            {
                // This credential just came from a successful independent official login.
                // Record exactly which active session it superseded, including on first save.
                byte[] ignored;
                Credential live = InspectLive(out ignored);
                if (live != null && live.Info.Id == id && !live.Bytes.SequenceEqual(current.Bytes))
                    displaced = live;
            }
            else if (saved != null)
            {
                if (saved.Bytes.SequenceEqual(current.Bytes)) return saved;
                Credential previous = ReadStored(previousPath, id);
                // A successful re-login supersedes the exact session it observed, including
                // legacy sessions without a reliable timestamp. A later rotation is distinct.
                if (previous != null && previous.Refreshed == current.Refreshed &&
                    previous.SessionToken == current.SessionToken && saved.SessionToken != current.SessionToken)
                    return saved;
                int order = 0;
                if (current.Refreshed != DateTimeOffset.MinValue && saved.Refreshed != DateTimeOffset.MinValue)
                    order = current.Refreshed.CompareTo(saved.Refreshed);
                if (order == 0 && current.Issued.HasValue && saved.Issued.HasValue)
                    order = current.Issued.Value.CompareTo(saved.Issued.Value);
                if (order < 0)
                {
                    StoreCredential(previousPath, current);
                    return saved;
                }
            }
            // Keep a usable copy before installing the winner, including when timestamps tie.
            // The previous file uses the same identity-checked DPAPI format as legacy .bin files.
            if (displaced != null && !displaced.Bytes.SequenceEqual(current.Bytes))
                StoreCredential(previousPath, displaced);
            if (saved == null || !saved.Bytes.SequenceEqual(current.Bytes))
                StoreCredential(path, current);
            return current;
        }

        private void EnsureVault()
        {
            CheckPath(vault);
            CreatePrivateDirectory(vault);
        }

        private IDisposable LockVault()
        {
            EnsureVault();
            string path = Path.Combine(vault, ".lock");
            CheckPath(path);
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { throw new InvalidOperationException("账号存档正在使用，请稍后重试。"); }
        }

        private static void CreatePrivateDirectory(string path)
        {
            if (Directory.Exists(path)) return;
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                var acl = new DirectorySecurity();
                acl.SetAccessRuleProtection(true, false);
                acl.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                Directory.CreateDirectory(path, acl);
            }
        }

        private static void WriteAtomic(string path, byte[] bytes, bool replace, Action beforeCommit)
        {
            string temp = Path.Combine(Path.GetDirectoryName(path), ".cum-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                FileSecurity acl;
                string expectedAccess = null;
                if (replace)
                {
                    acl = File.GetAccessControl(path);
                    expectedAccess = AccessIdentity(acl);
                }
                else
                {
                    acl = new FileSecurity();
                    acl.SetAccessRuleProtection(true, false);
                    using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                        acl.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.FullControl, AccessControlType.Allow));
                }
                const FileSystemRights stageRights = FileSystemRights.Write | FileSystemRights.ReadPermissions;
                using (var stream = new FileStream(temp, FileMode.CreateNew, stageRights, FileShare.None, 4096, FileOptions.None, acl))
                {
                    if (replace && AccessIdentity(stream.GetAccessControl()) != expectedAccess)
                        throw new InvalidOperationException("无法保留原文件的所有者或访问权限，已取消替换。");
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                // Some Windows readers briefly deny delete sharing. Keep the same staged
                // file, and check the live credentials and clients again before every commit.
                const int maxRetries = 7;
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (beforeCommit != null) beforeCommit();
                        if (replace)
                        {
                            VerifyReplacementAccess(path, temp, acl, expectedAccess);
                            File.Replace(temp, path, null);
                        }
                        else File.Move(temp, path);
                        break;
                    }
                    catch (IOException error)
                    {
                        if (!replace || attempt >= maxRetries || !IsRetryableReplaceError(error)) throw;
                        Thread.Sleep(30 * (attempt + 1));
                    }
                }
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        private static void VerifyReplacementAccess(string path, string temp, FileSecurity acl, string expectedAccess)
        {
            if (AccessIdentity(File.GetAccessControl(path)) != expectedAccess)
                throw new InvalidOperationException("原文件的访问权限已在外部更新，已取消替换。");
            if (acl.AreAccessRulesProtected) return;
            // ReplaceFile reapplies parent inheritance. A copied DACL can look
            // identical on the staged file yet lose stale inherited ACEs at commit.
            using (var sample = new FileStream(temp + ".acl", FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 4096, FileOptions.DeleteOnClose))
            {
                if (!InheritedRules(acl).SequenceEqual(InheritedRules(sample.GetAccessControl())))
                    throw new InvalidOperationException("原文件的继承权限与当前目录不一致，已取消替换。");
            }
        }

        private static string AccessIdentity(FileSecurity acl)
        {
            var descriptor = new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0);
            // NTFS may toggle this bookkeeping bit even when all ACEs and protection
            // flags remain identical. Keep every ACE, its order, the owner and group.
            descriptor.SetFlags(descriptor.ControlFlags & ~ControlFlags.DiscretionaryAclAutoInherited);
            return descriptor.GetSddlForm(AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access);
        }

        private static IEnumerable<GenericAce> InheritedRules(FileSecurity acl)
        {
            var dacl = new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl;
            return dacl == null ? Enumerable.Empty<GenericAce>() : dacl.Cast<GenericAce>().Where(ace => ace.IsInherited);
        }

        internal static bool IsRetryableReplaceError(IOException error)
        {
            // Only retry native errors for which both original filenames are intact.
            int result = Marshal.GetHRForException(error);
            return result == unchecked((int)0x80070020) || // ERROR_SHARING_VIOLATION
                result == unchecked((int)0x80070021) ||    // ERROR_LOCK_VIOLATION
                result == unchecked((int)0x80070497);      // ERROR_UNABLE_TO_REMOVE_REPLACED
        }

        private static void CheckPath(string path)
        {
            string fullPath = Path.GetFullPath(path);
            if (fullPath.StartsWith(@"\\", StringComparison.Ordinal) ||
                new DriveInfo(Path.GetPathRoot(fullPath)).DriveType == DriveType.Network)
                throw new InvalidOperationException("账号凭据仅支持本机磁盘目录。");
            for (string part = fullPath; part != null; part = Path.GetDirectoryName(part))
            {
                try
                {
                    if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidOperationException("为保护账号凭据，账号目录和文件不能经过符号链接或目录联接。");
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }

        private static string Hash(string value)
        {
            using (SHA256 sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
        }
    }
}
