using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace CodexUsageMonitor
{
    internal static class AccountProfileTests
    {
        private static readonly Encoding Utf8 = new UTF8Encoding(false);

        private static string OAuth(string user, string workspace, string refresh, string stamp,
            string email = "canal@example.test", int? issued = null, string chatGptUserId = null, string authUserId = null)
        {
            string payload = "{\"sub\":\"" + user + "\"," +
                (issued.HasValue ? "\"iat\":" + issued.Value + "," : "") +
                (email == null ? "" : "\"email\":\"" + email + "\",") +
                "\"https://api.openai.com/auth\":{" +
                (chatGptUserId == null ? "" : "\"chatgpt_user_id\":\"" + chatGptUserId + "\",") +
                (authUserId == null ? "" : "\"user_id\":\"" + authUserId + "\",") +
                "\"chatgpt_plan_type\":\"plus\"}}";
            string encoded = Convert.ToBase64String(Utf8.GetBytes(payload)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return "{\"auth_mode\":\"chatgpt\",\"tokens\":{\"id_token\":\"eyJfake." + encoded + ".fake\"," +
                "\"access_token\":\"fake-access\",\"refresh_token\":\"" + refresh + "\",\"account_id\":\"" +
                workspace + "\"}" + (stamp == null ? "" : ",\"last_refresh\":\"" + stamp + "\"") + "}";
        }

        // Launched as a child in place of codex.exe; no browser, network or real account.
        private static int FakeLogin(string[] args)
        {
            string isolated = Environment.GetEnvironmentVariable("CODEX_HOME");
            string testRoot = Environment.GetEnvironmentVariable("ACCOUNT_TEST_ROOT");
            if (string.IsNullOrEmpty(testRoot) || isolated == null ||
                !Path.GetFullPath(isolated).StartsWith(testRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(isolated).StartsWith("login-", StringComparison.Ordinal) ||
                !args.SequenceEqual(new[] { "login", "-c", "cli_auth_credentials_store=file" }) ||
                Environment.GetEnvironmentVariable("OPENAI_API_KEY") != null)
                return 2;
            File.WriteAllText(Path.Combine(isolated, "auth.json"),
                Environment.GetEnvironmentVariable("ACCOUNT_TEST_AUTH"), Utf8);
            if (Environment.GetEnvironmentVariable("ACCOUNT_TEST_WAIT") == "1")
            {
                File.WriteAllText(Path.Combine(testRoot, "waiting"), "started");
                Thread.Sleep(20000);
            }
            return 0;
        }

        private static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "app-server") return ConfigReadStub.Run();
            if (args.Length > 0 && args[0] == "login") return FakeLogin(args);
            if (args.Length == 1 && args[0] == "--stand-in") { Thread.Sleep(20000); return 0; }
            string root = Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location),
                "accounts-" + Guid.NewGuid().ToString("N").Substring(0, 12));
            Directory.CreateDirectory(root);
            try
            {
                Test(root);
                TestFileSecurity(root);
                TestRotationAndRecovery(root);
                TestDamagedLiveFile(root);
                TestLabelsAndRemoval(root);
                TestDesktopRestart();
                TestReplaceContention(root);
                DesktopPetHistoryTests.Run(root);
                TestPetSelection(root);
                TestUpgradeWithPetHistory(root);
                Console.WriteLine("PASS account profiles, isolated login, DPAPI, switching, race and sandbox preservation");
                Console.WriteLine("PASS missing/equal refresh times, independent re-login, damaged profile isolation and recovery");
                Console.WriteLine("PASS transient and persistent sharing conflicts, external credential update during retry");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                return 1;
            }
            finally { Directory.Delete(root, true); }
        }

        private static void Test(string root)
        {
            string home = Path.Combine(root, "shared");
            string vault = Path.Combine(root, "accounts");
            // On NTFS this parent can yield D:(...ID...) on creation and D:AI(...ID...)
            // after ReplaceFile. Both operations must keep the same inherited permissions.
            var parentAcl = new DirectorySecurity();
            using (var identity = WindowsIdentity.GetCurrent())
                parentAcl.SetSecurityDescriptorSddlForm("D:P(A;OICI;FA;;;" + identity.User.Value + ")");
            Directory.CreateDirectory(home, parentAcl);
            string auth = Path.Combine(home, "auth.json");
            string config = Path.Combine(home, "config.toml");
            string sandbox = Path.Combine(home, ".sandbox");
            Directory.CreateDirectory(sandbox);
            string policy = Path.Combine(sandbox, "settings.json");
            string originalConfig = "cli_auth_credentials_store = 'file' # test\n[windows]\nsandbox = 'elevated'\n";
            File.WriteAllText(config, originalConfig, Utf8);
            File.WriteAllText(policy, "fixture sandbox sentinel", Utf8);
            Environment.SetEnvironmentVariable("CODEX_HOME", home);
            Environment.SetEnvironmentVariable("CODEX_USAGE_MONITOR_CODEX_EXE", Assembly.GetExecutingAssembly().Location);
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", "synthetic-inherited-key");
            Environment.SetEnvironmentVariable("ACCOUNT_TEST_ROOT", root);
            var service = new AccountProfileService(home, vault, delegate { }, AccountProfileService.RunLogin);
            Encoding originalEncoding = Console.InputEncoding;
            try
            {
                Console.InputEncoding = new UTF8Encoding(true);
                Check(service.ListAccounts().Count == 0 && !Directory.Exists(vault), "listing without credentials wrote files");
                Check(Console.InputEncoding.GetPreamble().SequenceEqual(Encoding.UTF8.GetPreamble()),
                    "starting the app-server changed the caller's console encoding");
            }
            finally { Console.InputEncoding = originalEncoding; }
            string a = OAuth("person", "workspace-a", "fake-refresh-a", "2026-01-01T00:00:00Z");
            string b = OAuth("person", "workspace-b", "fake-refresh-b", "2026-02-01T00:00:00Z", "canal+work@example.test");
            File.WriteAllText(auth, a, Utf8);
            FileSecurity originalAcl = File.GetAccessControl(auth);
            string aId = AccountProfileService.GetActiveIdentity();
            AccountProfileInfo current = service.ListAccounts().Single();
            Check(current.IsActive && !current.IsSaved && current.ActiveEmail == "canal@example.test" &&
                current.MaskedEmail == "c***@example.test" && current.ShortId.Length == 8 &&
                current.Plan == "plus", "unsaved or displayed identity");
            Environment.SetEnvironmentVariable("ACCOUNT_TEST_AUTH", b);
            service.Login(CancellationToken.None);
            var bAccount = service.ListAccounts().Single(x => x.IsSaved);
            Check(bAccount.Id != aId && !bAccount.IsActive && File.ReadAllText(auth) == a, "login touched active workspace");
            Check(bAccount.ActiveEmail == null && bAccount.MaskedEmail == current.MaskedEmail && bAccount.ShortId != current.ShortId &&
                !bAccount.DisplayName.Contains("canal+work"), "inactive profile exposed full email");
            string ciphertext = Utf8.GetString(File.ReadAllBytes(Directory.GetFiles(vault, "*.bin", SearchOption.AllDirectories).Single()));
            Check(!ciphertext.Contains("fake-refresh-b") && !ciphertext.Contains("access_token"), "stored plaintext");
            service.Switch(bAccount.Id);
            Check(File.ReadAllText(auth) == b && service.ListAccounts().Count == 2, "A not backed up before switch");
            CheckFileSecurity(originalAcl, File.GetAccessControl(auth));
            var switched = service.ListAccounts();
            Check(switched.Single(x => x.IsActive).Id == bAccount.Id &&
                switched.Single(x => x.IsActive).ActiveEmail == "canal+work@example.test" &&
                switched.Single(x => x.Id == aId).ActiveEmail == null, "switched profile email did not follow active login");
            service.Switch(aId);
            Check(File.ReadAllText(auth) == a && File.ReadAllText(config) == originalConfig &&
                File.ReadAllText(policy) == "fixture sandbox sentinel" &&
                Directory.GetFileSystemEntries(home).Length == 3, "rollback or sandbox preservation");
            string newerA = OAuth("person", "workspace-a", "fake-new-refresh", "2026-03-01T00:00:00Z");
            Environment.SetEnvironmentVariable("ACCOUNT_TEST_AUTH", newerA);
            service.Login(CancellationToken.None);
            service.SaveCurrent();
            service.Switch(aId);
            Check(File.ReadAllText(auth) == newerA && service.ListAccounts().Count == 2, "fresh re-login was lost");

            var blocked = new AccountProfileService(home, vault,
                delegate { throw new InvalidOperationException("external client"); }, null);
            Reject(delegate { blocked.Switch(bAccount.Id); });
            Check(File.ReadAllText(auth) == newerA, "busy Codex client allowed replacement");
            string mockCli = Path.Combine(root, "codex.exe");
            File.Copy(Assembly.GetExecutingAssembly().Location, mockCli);
            using (var mock = Process.Start(new ProcessStartInfo(mockCli, "--stand-in")
                { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden }))
            {
                try
                {
                    var guarded = new AccountProfileService(home, vault, AccountProfileService.CheckClients, null);
                    Reject(delegate { guarded.Switch(bAccount.Id); });
                    Check(!mock.HasExited && File.ReadAllText(auth) == newerA && File.ReadAllText(config) == originalConfig,
                        "live client guard disrupted another process or changed credentials");
                }
                finally { if (!mock.HasExited) mock.Kill(); mock.WaitForExit(); }
            }
            int attempts = 0;
            var raced = new AccountProfileService(home, vault, delegate
            {
                if (++attempts == 2) File.WriteAllText(auth, a, Utf8);
            }, null);
            Reject(delegate { raced.Switch(bAccount.Id); });
            Check(File.ReadAllText(auth) == a && Directory.GetFiles(home, "*.tmp").Length == 0, "raced write lost or temp retained");
            Reject(delegate { service.Switch(@"..\escape"); });
            File.WriteAllText(config, "\"cli_auth_credentials_store\" = \"keyring\"\n", Utf8);
            Reject(delegate { service.Switch(bAccount.Id); });
            Check(File.ReadAllText(auth) == a, "keyring config allowed replacement");
            File.WriteAllText(config, originalConfig, Utf8);
            service.ListAccounts();
            string managedStore = Path.Combine(home, "managed-keyring");
            File.WriteAllText(managedStore, "simulated machine policy", Utf8);
            var configExpiry = typeof(AccountProfileService).GetField("refreshConfigAfter", BindingFlags.NonPublic | BindingFlags.Static);
            Check(configExpiry != null && (DateTime)configExpiry.GetValue(null) > DateTime.UtcNow,
                "successful credential-store reads must have a bounded cache lifetime");
            configExpiry.SetValue(null, DateTime.MinValue);
            Reject(delegate { service.ListAccounts(); });
            File.Delete(managedStore);
            configExpiry.SetValue(null, DateTime.MinValue);
            Check(service.ListAccounts().Any(x => x.IsActive), "file store did not recover after external policy was removed");
            var remote = new AccountProfileService(@"\\unreachable.invalid\accounts", vault, delegate { }, null);
            Reject(delegate { remote.ListAccounts(); });
            string partition = Directory.GetDirectories(vault).Single();
            string orphan = Path.Combine(partition, "login-" + Guid.NewGuid().ToString("N"));
            string concurrent = Path.Combine(partition, "login-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(orphan);
            Directory.CreateDirectory(concurrent);
            File.WriteAllText(Path.Combine(orphan, "auth.json"), b);
            using (new FileStream(concurrent + ".lease", FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 4096, FileOptions.DeleteOnClose))
            {
                service.ListAccounts();
                Check(!Directory.Exists(orphan) && Directory.Exists(concurrent), "orphan cleanup interfered with active login");
            }
            service.ListAccounts();
            Environment.SetEnvironmentVariable("ACCOUNT_TEST_WAIT", "1");
            using (var cancel = new CancellationTokenSource())
            {
                Thread signal = new Thread(delegate()
                {
                    for (int attempt = 0; attempt < 150 && !File.Exists(Path.Combine(root, "waiting")); attempt++)
                        Thread.Sleep(50);
                    cancel.Cancel();
                });
                signal.Start();
                bool cancelled = false;
                try { service.Login(cancel.Token); }
                catch (OperationCanceledException) { cancelled = true; }
                signal.Join();
                Check(cancelled && File.Exists(Path.Combine(root, "waiting")) &&
                    Directory.GetDirectories(vault, "login-*", SearchOption.AllDirectories).Length == 0,
                    "cancelled child or isolated credentials left behind");
            }
            string api = "{\"OPENAI_API_KEY\":\"synthetic-api-key\"}";
            File.Delete(auth);
            Check(service.ListAccounts().All(x => !x.IsActive && x.ActiveEmail == null),
                "sign-out left a full email in the account list");
            File.WriteAllText(auth, OAuth("person", "workspace-a", "fake-no-email", "2026-04-01T00:00:00Z", null), Utf8);
            var withoutEmail = service.ListAccounts().Single(x => x.IsActive);
            Check(withoutEmail.ActiveEmail == null && withoutEmail.MaskedEmail == null &&
                withoutEmail.DisplayName.StartsWith("ChatGPT"), "current login without email inherited a stored email");
            File.WriteAllText(auth, api, Utf8);
            service.SaveCurrent();
            string apiId = AccountProfileService.GetActiveIdentity();
            var apiAccount = service.ListAccounts().Single(x => x.IsActive);
            Check(apiId.StartsWith("api-") && apiAccount.ActiveEmail == null && !apiAccount.DisplayName.Contains("synthetic"),
                "API key identity exposed");
            string archivedApi = Directory.GetFiles(vault, apiId + ".bin", SearchOption.AllDirectories).Single();
            File.WriteAllBytes(archivedApi, new byte[] { 1, 2, 3 });
            Reject(delegate { service.Switch(apiId); });
            Check(File.ReadAllText(auth) == api, "corrupt archive replaced live auth");
        }

        private static void TestFileSecurity(string root)
        {
            string sid;
            using (var identity = WindowsIdentity.GetCurrent()) sid = identity.User.Value;
            var parent = new DirectorySecurity();
            parent.SetSecurityDescriptorSddlForm("D:P(A;;FA;;;" + sid + ")");
            string home = Directory.CreateDirectory(Path.Combine(root, "custom-acl"), parent).FullName;
            string vault = Path.Combine(root, "acl-vault");
            string auth = Path.Combine(home, "auth.json");
            string a = OAuth("acl-a", "workspace", "fixture-a", null);
            string b = OAuth("acl-b", "workspace", "fixture-b", null);
            var protectedAcl = new FileSecurity();
            protectedAcl.SetSecurityDescriptorSddlForm("D:P(D;;GW;;;BG)(A;;FA;;;" + sid + ")(A;;FR;;;SY)");
            using (var stream = new FileStream(auth, FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
                4096, FileOptions.None, protectedAcl))
            using (var writer = new StreamWriter(stream, Utf8)) writer.Write(a);
            var service = new AccountProfileService(home, vault, delegate { },
                (isolated, token) => File.WriteAllText(Path.Combine(isolated, "auth.json"), b, Utf8));
            var original = File.GetAccessControl(auth);
            service.Login(CancellationToken.None);
            string bId = service.ListAccounts().Single(x => !x.IsActive).Id;
            service.Switch(bId);
            Check(File.ReadAllText(auth) == b, "protected ACL blocked a lossless replacement");
            CheckFileSecurity(original, File.GetAccessControl(auth));

            string aId = service.ListAccounts().Single(x => !x.IsActive).Id;
            int checks = 0;
            FileSecurity externalAcl = null;
            var race = new AccountProfileService(home, vault, delegate
            {
                if (++checks != 2) return;
                var changed = File.GetAccessControl(auth);
                changed.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    FileSystemRights.Delete, AccessControlType.Allow));
                File.SetAccessControl(auth, changed);
                externalAcl = File.GetAccessControl(auth);
            }, null);
            Reject(delegate { race.Switch(aId); });
            Check(externalAcl != null && File.ReadAllText(auth) == b, "concurrent ACL update did not prevent credential replacement");
            CheckFileSecurity(externalAcl, File.GetAccessControl(auth));

            // Reproduce a file whose recorded inherited ACE does not exist in its current parent.
            File.Delete(auth);
            var stale = new FileSecurity();
            stale.SetSecurityDescriptorSddlForm("D:(A;;FA;;;" + sid + ")(A;ID;FR;;;SY)");
            using (var stream = new FileStream(auth, FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
                4096, FileOptions.None, stale))
            using (var writer = new StreamWriter(stream, Utf8)) writer.Write(a);
            original = File.GetAccessControl(auth);
            Check(original.GetAccessRules(false, true, typeof(SecurityIdentifier)).Count == 1,
                "fixture did not retain its historical inherited ACE");
            Reject(delegate { service.Switch(bId); });
            Check(File.ReadAllText(auth) == a && service.ListAccounts().Count(x => x.IsSaved) == 2 &&
                !Directory.EnumerateFiles(home, ".cum-*").Any(), "unsafe ACL replacement changed credentials or left a staged file");
            CheckFileSecurity(original, File.GetAccessControl(auth));
            Console.WriteLine("PASS protected owner, group and ordered allow/deny rules; historical inheritance refused before replacement");
        }

        private static void CheckFileSecurity(FileSecurity original, FileSecurity current)
        {
            var before = new RawSecurityDescriptor(original.GetSecurityDescriptorBinaryForm(), 0);
            var after = new RawSecurityDescriptor(current.GetSecurityDescriptorBinaryForm(), 0);
            bool owners = before.Owner.Equals(after.Owner) && before.Group.Equals(after.Group);
            bool flags = ((before.ControlFlags ^ after.ControlFlags) & ~ControlFlags.DiscretionaryAclAutoInherited) == 0;
            bool rules = before.DiscretionaryAcl.Cast<GenericAce>().SequenceEqual(after.DiscretionaryAcl.Cast<GenericAce>());
            Check(owners && flags && rules, "live auth ACL changed: owner/group equal=" + owners +
                ", control flags=" + before.ControlFlags + " -> " + after.ControlFlags +
                ", ordered ACEs equal=" + rules + ", ACE counts=" + before.DiscretionaryAcl.Count + " -> " + after.DiscretionaryAcl.Count);
        }

        private static void TestRotationAndRecovery(string root)
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "rotations")).FullName;
            string auth = Path.Combine(home, "auth.json");
            string vault = Path.Combine(root, "snapshots");
            const string stamp = "2026-06-01T11:30:00Z";
            string original = OAuth("person", "work", "old", null);
            string dated = OAuth("person", "work", "first-rotation", stamp);
            string tied = OAuth("person", "work", "second-rotation", stamp, issued: 20);
            string b = OAuth("other", "second", "b-fixture", stamp);
            string official = b;
            var service = new AccountProfileService(home, vault, delegate { },
                (isolated, cancellation) => File.WriteAllText(Path.Combine(isolated, "auth.json"), official, Utf8));
            File.WriteAllText(auth, original, Utf8);
            service.SaveCurrent();
            string aId = service.ListAccounts().Single().Id;
            service.Login(CancellationToken.None);
            string bId = service.ListAccounts().Single(x => !x.IsActive).Id;
            foreach (string rotated in new[] { OAuth("person", "work", "undated", null), dated,
                OAuth("person", "work", "undated-again", null), OAuth("person", "work", "dated-again", stamp), tied })
            {
                File.WriteAllText(auth, rotated, Utf8);
                service.Switch(bId);
                service.Switch(aId);
                Check(File.ReadAllText(auth) == rotated, "roundtrip lost rotated refresh token");
            }
            foreach (string older in new[] { OAuth("person", "work", "older-issue-time", null, issued: 10),
                OAuth("person", "work", "older-refresh-time", "2025-01-01T00:00:00Z", issued: 30) })
            {
                File.WriteAllText(auth, older, Utf8);
                service.Switch(bId);
                service.Switch(aId);
                Check(File.ReadAllText(auth) == tied, "roundtrip restored a demonstrably older credential");
            }
            // The file stays unchanged during a separate login. Switching away from this
            // older live file must keep the just-authenticated snapshot even when dates tie.
            official = OAuth("person", "work", "independent-session", stamp);
            service.Login(CancellationToken.None);
            service.Switch(bId);
            service.Switch(aId);
            Check(File.ReadAllText(auth) == official, "independent login lost during ambiguous rotation");
            string archivedA = Directory.GetFiles(vault, aId + ".bin", SearchOption.AllDirectories).Single();
            string archivedB = Directory.GetFiles(vault, bId + ".bin", SearchOption.AllDirectories).Single();
            string previousA = Path.ChangeExtension(archivedA, ".previous");
            Check(Utf8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(archivedA), null, DataProtectionScope.CurrentUser)) == official &&
                Utf8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(previousA), null, DataProtectionScope.CurrentUser)) == tied,
                "primary and previous credentials must retain the legacy raw DPAPI format");
            service.Switch(bId);
            File.WriteAllBytes(archivedA, new byte[0]);
            var accounts = service.ListAccounts();
            Check(accounts.Single(x => x.Id == bId).IsActive && accounts.Single(x => x.Id == aId).ProfileUnavailable &&
                accounts.Single(x => x.Id == aId).IsSaved, "damaged inactive profile hid healthy login or usable backup");
            service.Switch(aId);
            Check(File.ReadAllText(auth) == tied && !service.ListAccounts().Single(x => x.Id == aId).ProfileUnavailable,
                "unable to restore the previous encrypted account snapshot");
            File.WriteAllBytes(archivedA, new byte[] { 2 });
            File.Delete(previousA);
            Check(service.ListAccounts().Single(x => x.IsActive).ProfileUnavailable, "current damaged profile unreported");
            service.SaveCurrent();
            Check(service.ListAccounts().Single(x => x.IsActive).IsSaved &&
                !service.ListAccounts().Single(x => x.IsActive).ProfileUnavailable, "live login did not repair its snapshot");
            File.WriteAllBytes(archivedB, new byte[] { 3 });
            File.Copy(archivedA, Path.ChangeExtension(archivedB, ".previous"));
            var damagedB = service.ListAccounts().Single(x => x.Id == bId);
            Check(damagedB.ProfileUnavailable && !damagedB.IsSaved && damagedB.ShortId.Length == 8,
                "unrecoverable inactive profile not identifiable");
            Reject(delegate { service.Switch(bId); });
            Check(File.ReadAllText(auth) == tied, "damaged snapshot replaced active login");
            byte[] healthyA = File.ReadAllBytes(archivedA);
            official = b;
            service.Login(CancellationToken.None);
            Check(service.ListAccounts().Single(x => x.Id == bId).IsSaved &&
                !service.ListAccounts().Single(x => x.Id == bId).ProfileUnavailable &&
                File.ReadAllBytes(archivedA).SequenceEqual(healthyA), "official re-login failed to repair only the damaged identity");
            service.Switch(bId);
            Check(File.ReadAllText(auth) == b, "official re-login did not restore the selected account");
        }

        private static void TestDamagedLiveFile(string root)
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "damaged-live")).FullName;
            string auth = Path.Combine(home, "auth.json");
            string vault = Path.Combine(root, "recover-profiles");
            string a = OAuth("a", "work", "original", null);
            string b = OAuth("b", "work", "new-login", null);
            File.WriteAllText(auth, a, Utf8);
            var service = new AccountProfileService(home, vault, delegate { },
                (isolated, cancellation) => File.WriteAllText(Path.Combine(isolated, "auth.json"), b, Utf8));
            service.SaveCurrent();
            string id = service.ListAccounts().Single().Id;
            byte[] damaged = Utf8.GetBytes("{\"partial\":\"fake-secret");
            File.WriteAllBytes(auth, damaged);
            Reject(service.SaveCurrent);
            Check(service.CheckHealth(null, null).Contains("登录文件异常"), "missing damaged login diagnostic");
            service.Login(CancellationToken.None);
            Check(service.ListAccounts().Count == 2 && service.LiveLoginDamaged &&
                File.ReadAllBytes(auth).SequenceEqual(damaged), "malformed login blocked isolated login or listing");
            service.Switch(id);
            string recovery = Directory.GetFiles(vault, "damaged-*.dpapi", SearchOption.AllDirectories).Single();
            Check(File.ReadAllText(auth) == a && ProtectedData.Unprotect(File.ReadAllBytes(recovery), null,
                DataProtectionScope.CurrentUser).SequenceEqual(damaged), "damaged login was not backed up before recovery");
            File.WriteAllBytes(auth, new byte[0]);
            int attempts = 0;
            var raced = new AccountProfileService(home, vault, delegate
            {
                if (++attempts == 2) File.WriteAllText(auth, b, Utf8);
            }, null);
            Reject(delegate { raced.Switch(id); });
            Check(File.ReadAllText(auth) == b, "recovery replaced a concurrent login");
            using (File.Open(auth, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                try { service.Switch(id); throw new Exception("sharing failure interpreted as damage"); }
                catch (IOException) { }
            }
            Console.WriteLine("PASS damaged live login, independent login, encrypted recovery and concurrent replacement");
        }

        private static void TestLabelsAndRemoval(string root)
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "labels")).FullName;
            string auth = Path.Combine(home, "auth.json");
            string vault = Path.Combine(root, "labels-vault");
            string a = OAuth("a", "work", "a", null);
            File.WriteAllText(auth, a, Utf8);
            var service = new AccountProfileService(home, vault, delegate { }, null);
            service.SaveCurrent();
            string id = service.ListAccounts().Single().Id;
            Reject(delegate { service.RemoveSaved(id); });
            Check(service.CheckHealth(null, id).Contains("登录失效") &&
                !service.CheckHealth(null, "another account").Contains("登录失效") &&
                service.CheckHealth(id, null).Contains("已通过额度查询"), "incorrect active account health");
            Reject(delegate { service.RenameSaved(id, new string('a', 25)); });
            service.RenameSaved(id, "  personal-alias ");
            string label = Directory.GetFiles(vault, "*.label", SearchOption.AllDirectories).Single();
            Check(service.ListAccounts().Single().Label == "personal-alias" &&
                !Utf8.GetString(File.ReadAllBytes(label)).Contains("personal-alias"), "unencrypted or lost label");
            service.RenameSaved(id, "");
            Check(!File.Exists(label), "clearing label failed");
            service.RenameSaved(id, "主号");
            File.WriteAllText(auth, OAuth("a", "work", "renewed", null), Utf8);
            service.SaveCurrent();
            string b = OAuth("b", "work", "b", null);
            File.WriteAllText(auth, b, Utf8);
            service.SaveCurrent();
            Check(service.ListAccounts().Single(x => x.Id == id).Label == "主号", "lost label after rotation");
            service.RemoveSaved(id);
            Check(File.ReadAllText(auth) == b && service.ListAccounts().Single().IsActive &&
                Directory.GetFiles(vault, id + ".*", SearchOption.AllDirectories).Length == 0, "profile removal leaked or removed active data");
            Console.WriteLine("PASS encrypted account labels, clearing, active guard and permanent local archive removal");
        }

        private static void TestDesktopRestart()
        {
            var calls = new List<string>();
            Func<bool> close = () => { calls.Add("close"); return true; };
            Action wait = () => calls.Add("wait");
            Action apply = () => calls.Add("apply");
            Action launch = () => calls.Add("launch");
            Action fail = () => { throw new InvalidOperationException("blocked"); };
            CodexDesktopRestart.CheckActivity(false, fail, wait);
            Check(string.Join(",", calls) == "wait", "closed client was blocked by a stale session record");
            calls.Clear();
            Reject(() => CodexDesktopRestart.CheckActivity(false, apply, fail));
            Reject(() => CodexDesktopRestart.CheckActivity(true, fail, apply));
            Check(calls.Count == 0, "restart passed a CLI or active session guard");
            Check(AccountProfileService.ClientHint(new KeyValuePair<int, string>(42, "codex")).Contains("PID 42"),
                "missing blocking client identifier");
            CodexDesktopRestart.Execute(close, wait, apply, launch);
            Check(string.Join(",", calls) == "close,wait,apply,launch", "restart order");
            calls.Clear();
            Reject(() => CodexDesktopRestart.Execute(close, fail, apply, launch));
            Check(string.Join(",", calls) == "close,launch", "busy CLI still switched");
            calls.Clear();
            Reject(() => CodexDesktopRestart.Execute(close, wait, fail, launch));
            Check(string.Join(",", calls) == "close,wait,launch", "failed switch did not restore desktop");
            calls.Clear();
            Reject(() => CodexDesktopRestart.Execute(() => false, fail, apply, launch));
            Check(calls.Count == 0, "unrelated client restarted");
            calls.Clear();
            Reject(() => CodexDesktopRestart.Execute(() => false, wait, apply, fail));
            Check(string.Join(",", calls) == "wait,apply", "launch failure repeated switch");
            Console.WriteLine("PASS desktop restart sequencing, busy CLI, recovery and launch failure (injected clients)");
        }

        private static void TestReplaceContention(string root)
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "file-sharing")).FullName;
            string auth = Path.Combine(home, "auth.json");
            string vault = Path.Combine(root, "sharing-profiles");
            string a = OAuth("a", "work", "original", null);
            string b = OAuth("b", "work", "selected", null);
            string external = OAuth("b", "work", "external-rotation", null);
            File.WriteAllText(auth, a, Utf8);
            var service = new AccountProfileService(home, vault, delegate { },
                (isolated, cancellation) => File.WriteAllText(Path.Combine(isolated, "auth.json"), b, Utf8));
            service.SaveCurrent();
            service.Login(CancellationToken.None);
            var accounts = service.ListAccounts();
            string aId = accounts.Single(x => x.IsActive).Id;
            string bId = accounts.Single(x => !x.IsActive).Id;

            // The initial client check and first commit see a real Windows handle that
            // permits reading but denies delete sharing. Release it on the first retry.
            int checks = 0;
            using (var reader = new FileStream(auth, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var retry = new AccountProfileService(home, vault, delegate
                {
                    if (++checks == 3) reader.Close();
                }, null);
                retry.Switch(bId);
            }
            Check(checks >= 3 && File.ReadAllText(auth) == b, "failed to switch after a transient sharing conflict");

            checks = 0;
            using (var reader = new FileStream(auth, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var raced = new AccountProfileService(home, vault, delegate
                {
                    if (++checks != 3) return;
                    reader.Close();
                    File.WriteAllText(auth, external, Utf8);
                }, null);
                Reject(delegate { raced.Switch(aId); });
            }
            Check(checks == 3 && File.ReadAllText(auth) == external, "retry overwrote an external credential update");

            checks = 0;
            using (var reader = new FileStream(auth, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                bool failed = false;
                var blocked = new AccountProfileService(home, vault, delegate { checks++; }, null);
                try { blocked.Switch(aId); }
                catch (IOException) { failed = true; }
                Check(failed && checks > 2 && checks <= 10, "persistent lock must stop after bounded retries");
            }
            Check(File.ReadAllText(auth) == external && Directory.GetFiles(home, "*.tmp").Length == 0,
                "persistent lock changed credentials or retained staged plaintext");
        }

        private static string PetConfig(string selection)
        {
            string field = selection == null ? "" : "selected-avatar-id = \"" + selection + "\"\n";
            return "# keep this comment\ncli_auth_credentials_store = 'file'\n[windows]\nsandbox = 'elevated'\n" +
                "[desktop]\n" + field + "theme = 'dark'\n";
        }

        private static void TestPetSelection(string root)
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "pet-selection")).FullName;
            string vault = Path.Combine(root, "pet-profiles");
            string auth = Path.Combine(home, "auth.json");
            string config = Path.Combine(home, "config.toml");
            string rejectWrite = Path.Combine(home, "reject-pet-write");
            string a = OAuth("primary-owner", "primary-workspace", "a-fixture", null);
            string b = OAuth("other-owner", "other-workspace", "b-fixture", null);
            string primaryPet = "pet_00000000000000000000000000000011";
            string[] secondCollection = { "pet_00000000000000000000000000000021", "pet_00000000000000000000000000000022" };
            var service = new AccountProfileService(home, vault, delegate { },
                (isolated, cancellation) => File.WriteAllText(Path.Combine(isolated, "auth.json"), b, Utf8));
            File.WriteAllText(auth, a, Utf8);
            File.WriteAllText(config, PetConfig(primaryPet), Utf8);
            service.Login(CancellationToken.None);
            var accounts = service.ListAccounts();
            string aId = accounts.Single(x => x.IsActive).Id;
            string bId = accounts.Single(x => !x.IsActive).Id;
            Check(File.ReadAllText(config) == PetConfig(primaryPet), "isolated login changed the active pet");

            service.Switch(bId);
            Check(File.ReadAllText(auth) == b && File.ReadAllText(config) == PetConfig(null),
                "first switch leaked A's pet into B or lost unrelated desktop settings");
            // Simulate the official desktop selecting the second member of B's private collection.
            File.WriteAllText(config, PetConfig(secondCollection[1]), Utf8);
            service.Switch(bId);
            Check(File.ReadAllText(config) == PetConfig(secondCollection[1]), "reapply discarded a new desktop selection");
            service.Switch(aId);
            Check(File.ReadAllText(config) == PetConfig(primaryPet), "switch back did not restore the only pet selected by A");
            service.Switch(bId);
            Check(File.ReadAllText(config) == PetConfig(secondCollection[1]), "B's second pet did not survive a round trip");

            service.Switch(aId);
            File.WriteAllText(auth, b, Utf8);
            service = new AccountProfileService(home, vault, delegate { }, null);
            Check(service.ListAccounts().Single(x => x.IsActive).Id == bId, "external login not detected");
            service.Switch(aId);
            service.Switch(bId);
            Check(File.ReadAllText(config) == PetConfig(secondCollection[1]), "external login stole A's selection for B");
            Console.WriteLine("PASS external login preserves pet ownership across restart");

            File.WriteAllText(config, PetConfig("default"), Utf8);
            File.WriteAllText(rejectWrite, "injected", Utf8);
            Reject(delegate { service.Switch(aId); });
            Check(File.ReadAllText(auth) == a && File.ReadAllText(config) == PetConfig("default"),
                "injected failure was not reached after committing the new login");
            File.Delete(rejectWrite);
            // Reopen the monitor after the partial failure and retry the already-active account.
            service = new AccountProfileService(home, vault, delegate { }, null);
            service.Switch(aId);
            Check(File.ReadAllText(auth) == a && File.ReadAllText(config) == PetConfig(primaryPet),
                "same-account retry permanently attributed B's selection to A");
            service.Switch(bId);
            Check(File.ReadAllText(config) == PetConfig("default"), "explicit default was not restored for B");

            File.WriteAllText(config, PetConfig(null), Utf8);
            service.Switch(aId);
            service.Switch(bId);
            Check(File.ReadAllText(config) == PetConfig(null), "a removed pet choice was restored from an older snapshot");

            // A home upgraded with neither a selected pet nor pet snapshots must not write config.toml.
            File.WriteAllText(config, PetConfig(null), Utf8);
            string c = OAuth("new-owner", "new-workspace", "c-fixture", null);
            var additionalLogin = new AccountProfileService(home, vault, delegate { },
                (isolated, cancellation) => File.WriteAllText(Path.Combine(isolated, "auth.json"), c, Utf8));
            additionalLogin.Login(CancellationToken.None);
            string cId = additionalLogin.ListAccounts().Single(x => x.Id != aId && x.Id != bId).Id;
            File.WriteAllText(rejectWrite, "reject even a redundant write", Utf8);
            additionalLogin.Switch(cId);
            Check(File.ReadAllText(auth) == c && File.ReadAllText(config) == PetConfig(null), "unnecessary pet write on upgrade");
            Console.WriteLine("PASS per-account pet selections, missing/default choice, unchanged config and retry after a partial switch");
        }

        private static void TestUpgradeWithPetHistory(string root)
        {
            const string petA = "pet_primary";
            const string petB = "pet_secondary_first";
            const string secondPetB = "pet_secondary_second";
            // Both users belong to the same workspace. Only their ChatGPT user IDs
            // identify the desktop history rows; their OIDC subjects are different.
            string a = OAuth("subject-alpha", "work", "refresh-a", null, chatGptUserId: "user-A", authUserId: "unused");
            string b = OAuth("subject-beta", "work", "refresh-b", null, authUserId: "user-B");
            foreach (string shared in new[] { petB, null })
            {
                string home = Directory.CreateDirectory(Path.Combine(root, "legacy-" + (shared ?? "missing"))).FullName;
                string vault = Path.Combine(root, "vault-" + Path.GetFileName(home));
                string auth = Path.Combine(home, "auth.json");
                string config = Path.Combine(home, "config.toml");
                string database = Path.Combine(home, ".codex-global-state.sqlite");
                LocalSqlite.sqlite3_close(DesktopPetHistoryTests.CreateSelectionDatabase(home, petA, petB));
                byte[] originalHistory = File.ReadAllBytes(database);
                File.WriteAllText(auth, a, Utf8);
                File.WriteAllText(config, PetConfig(shared), Utf8);
                var service = new AccountProfileService(home, vault, delegate { },
                    (isolated, cancel) => File.WriteAllText(Path.Combine(isolated, "auth.json"), b, Utf8));
                service.SaveCurrent();
                service.Login(CancellationToken.None);
                Check(Directory.GetFiles(vault, "*.pet.json", SearchOption.AllDirectories).Length == 0,
                    "upgrade fixture must start without monitor pet preferences");
                var accounts = service.ListAccounts();
                string aId = accounts.Single(x => x.IsActive).Id;
                string bId = accounts.Single(x => !x.IsActive).Id;
                service.Switch(bId);
                Check(File.ReadAllText(auth) == b && File.ReadAllText(config) == PetConfig(petB),
                    "first visit to B did not restore B's selection from native history");
                // B selects its other pet. The desktop's last cloud observation may lag
                // behind the new config value when the desktop is closed immediately.
                File.WriteAllText(config, PetConfig(secondPetB), Utf8);
                service.Switch(aId);
                Check(File.ReadAllText(auth) == a && File.ReadAllText(config) == PetConfig(petA),
                    "A lost its native selection after upgrading with a " + (shared == null ? "missing" : "foreign") + " shared choice");
                service.Switch(bId);
                Check(File.ReadAllText(auth) == b && File.ReadAllText(config) == PetConfig(secondPetB),
                    "B lost its newly selected pet to an older cloud observation on return");
                string partition = Directory.GetDirectories(vault).Single();
                string snapshot = Path.Combine(partition, aId + ".pet.json");
                File.WriteAllText(snapshot, shared == null ? "{broken" : "{\"selection\":42,\"observed\":null}", Utf8);
                string pending = Path.Combine(partition, "pending-pet-switch.json");
                File.WriteAllText(pending, shared == null ? "{}" : "{\"target\":\"" + bId + "\",\"before\":null}", Utf8);
                service.Switch(bId);
                Check(!File.Exists(pending) && File.ReadAllText(config) == PetConfig(secondPetB),
                    "invalid pending pet record blocked reapply or modified the user's selection");
                service.Switch(aId);
                Check(File.ReadAllText(auth) == a && File.ReadAllText(config) == PetConfig(petA),
                    "damaged preference blocked the account or overrode its native pet history");
                service.Switch(bId);
                Check(File.ReadAllText(config) == PetConfig(secondPetB), "repair overwrote the other account's pet selection");
                Check(File.ReadAllBytes(database).SequenceEqual(originalHistory), "switch altered the desktop's native pet history");
            }
            Console.WriteLine("PASS legacy pet upgrade, namespaced identities, missing/foreign shared choice and A-B-A-B restoration");
            Console.WriteLine("PASS invalid pet preference and incomplete journal recovery with unchanged native history");
        }

        private static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }
        private static void Reject(Action action)
        {
            try { action(); }
            catch (InvalidOperationException) { return; }
            throw new Exception("expected operation to be rejected");
        }
    }
}
