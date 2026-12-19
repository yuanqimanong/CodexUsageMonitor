using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace CodexUsageMonitor
{
    internal static class QuotaAccountTests
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        private static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "app-server")
                return args.Length == 1 ? FakeServer() : 2; // Older CLIs reject the --stdio alias.
            string home = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "quota-fixture-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(home);
            try
            {
                Environment.SetEnvironmentVariable("CODEX_HOME", home);
                Environment.SetEnvironmentVariable("CODEX_USAGE_MONITOR_CODEX_EXE", Assembly.GetExecutingAssembly().Location);
                Environment.SetEnvironmentVariable("CODEX_ACCESS_TOKEN", "test-only-environment-override");
                CheckMalformedResponses();
                CheckFinalResponseBeforeExit(home);
                CheckSavedQuota(home);
                CheckSwitchProtection(home);
                CheckAlerts();
                CheckHistory(home);
                Run(home);
                Console.WriteLine("PASS response ownership, mismatch backoff, missing owner, personal/no-window quota, malformed responses, late replies, final reply before EOF, offline cache, revoked login, recovery, profile switch, API key, keyring and logout");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
            finally
            {
                Directory.Delete(home, true);
            }
        }

        private static void CheckFinalResponseBeforeExit(string home)
        {
            SetLogin(home, "A");
            string mode = Path.Combine(home, "response-mode");
            File.WriteAllText(mode, "final-response");
            using (var client = new AppServerClient())
            {
                client.RateLimitsUpdated += delegate
                {
                    int pid = int.Parse(File.ReadAllText(Path.Combine(home, "server-pid")));
                    using (var server = Process.GetProcessById(pid))
                    {
                        // Hold the stdout reader until the server has written its reply and exited.
                        File.WriteAllText(Path.Combine(home, "reader-busy"), "");
                        if (!server.WaitForExit(3000)) throw new TimeoutException("fake server exit");
                        client.ClosedWaitHandle.WaitOne(250);
                    }
                };
                client.Start(home);
                var response = client.ReadRateLimits(TimeSpan.FromSeconds(5));
                if (RateLimitParser.Parse(response).MostConstrainedWindow.RemainingPercent != 87 ||
                    !client.ClosedWaitHandle.WaitOne(3000))
                    throw new Exception("Final quota reply or subsequent EOF was lost.");
            }
            File.Delete(mode);
        }

        private static void CheckSavedQuota(string home)
        {
            string vault = Path.Combine(home, "overview");
            var accounts = new AccountProfileService(home, vault, delegate { }, null);
            SetLogin(home, "B");
            accounts.SaveCurrent();
            string id = AccountProfileService.GetActiveIdentity();
            bool rejected = false;
            try { accounts.ReadSavedQuota(id, CancellationToken.None); }
            catch (InvalidOperationException) { rejected = true; }
            if (!rejected) throw new Exception("Active credential queried twice");
            SetLogin(home, "A");
            string path = Path.Combine(home, "auth.json");
            string original = File.ReadAllText(path);
            try
            {
                Environment.SetEnvironmentVariable("QUOTA_ISOLATED_TEST", "renew-error");
                bool failed = false;
                try { accounts.ReadSavedQuota(id, CancellationToken.None); }
                catch (InvalidOperationException) { failed = true; }
                if (!failed) throw new Exception("Missing simulated quota failure");
                foreach (string mode in new[] { "wrong-owner", "foreign-login" })
                {
                    Environment.SetEnvironmentVariable("QUOTA_ISOLATED_TEST", mode);
                    rejected = false;
                    try { accounts.ReadSavedQuota(id, CancellationToken.None); }
                    catch (InvalidOperationException) { rejected = true; }
                    if (!rejected) throw new Exception("Quota accepted " + mode);
                }
                Environment.SetEnvironmentVariable("QUOTA_ISOLATED_TEST", "wait");
                using (var stop = new CancellationTokenSource())
                {
                    string signal = Path.Combine(home, "query-pending");
                    Environment.SetEnvironmentVariable("QUOTA_FIXTURE", home);
                    var cancel = new Thread(new ThreadStart(delegate
                    {
                        for (int i = 0; i < 250 && !File.Exists(signal); i++) Thread.Sleep(20);
                        stop.Cancel();
                    }));
                    cancel.Start();
                    bool interrupted = false;
                    try { accounts.ReadSavedQuota(id, stop.Token); }
                    catch (Exception) { interrupted = stop.IsCancellationRequested; }
                    cancel.Join();
                    if (!interrupted || !File.Exists(signal)) throw new Exception("Saved quota request was not interrupted");
                    File.Delete(signal);
                }
                Environment.SetEnvironmentVariable("QUOTA_ISOLATED_TEST", "external");
                rejected = false;
                try { accounts.ReadSavedQuota(id, CancellationToken.None); }
                catch (InvalidOperationException) { rejected = true; }
                if (!rejected || AccountProfileService.GetActiveIdentity() != id)
                    throw new Exception("External login during an inactive query went unnoticed");
                SetLogin(home, "A");
                Environment.SetEnvironmentVariable("QUOTA_FIXTURE", null);
                Environment.SetEnvironmentVariable("QUOTA_ISOLATED_TEST", null);
                UsageSnapshot reading = accounts.ReadSavedQuota(id, CancellationToken.None);
                if (reading.ProfileId != id || reading.MostConstrainedWindow.RemainingPercent != 72 ||
                    File.ReadAllText(path) != original || Directory.GetDirectories(vault, "login-*", SearchOption.AllDirectories).Length != 0)
                    throw new Exception("Lost rotated login, changed active credentials or retained temporary login");
                Environment.SetEnvironmentVariable("QUOTA_ISOLATED_TEST", "revoked");
                bool blocked = false;
                try { accounts.SwitchChecked(id, false); }
                catch (InvalidOperationException ex) { blocked = ex.Message.Contains("登录已失效"); }
                if (!blocked || File.ReadAllText(path) != original)
                    throw new Exception("Revoked target replaced the live credential");
                Environment.SetEnvironmentVariable("QUOTA_ISOLATED_TEST", null);
                string report = accounts.SwitchChecked(id, false);
                if (!report.Contains("登录已核对") || !report.Contains("沙箱配置未变") ||
                    !report.Contains("CLI 只读回显通过，桌面端未验证") || !report.Contains("宠物已核对") || !report.Contains("额度已读取"))
                    throw new Exception("Switch verification failed: " + report);
                if (!File.ReadAllText(path).Contains("fixture-renewed")) throw new Exception("Switch lost renewed credential");
            }
            finally { Environment.SetEnvironmentVariable("QUOTA_ISOLATED_TEST", null); }
            Console.WriteLine("PASS inactive quota isolation, rotation on RPC failure, owner mismatch, cleanup and next switch");
        }

        private static void CheckSwitchProtection(string home)
        {
            var profiles = new AccountProfileService(home, Path.Combine(home, "overview"), delegate { }, null);
            var features = new Dictionary<string, object>();
            var windows = new Dictionary<string, object> { { "sandbox", "elevated" } };
            var config = new Dictionary<string, object> {
                { "windows", windows },
                { "features", features }
            };
            string original = AccountProfileService.SandboxSettings(config);
            features["prefer_mxc"] = true;
            if (profiles.DescribeWindowsSandbox(config) != "优先 MXC，回退 elevated")
                throw new Exception("Legacy marker check hid MXC preference.");
            string preferred = AccountProfileService.SandboxSettings(config);
            features["prefer_mxc"] = false;
            string disabled = AccountProfileService.SandboxSettings(config);
            if (original == preferred || preferred == disabled || original == disabled)
                throw new Exception("Switch checks did not distinguish automatic, preferred and disabled MXC.");
            windows["sandbox"] = "mxc";
            if (profiles.DescribeWindowsSandbox(config) != "MXC")
                throw new Exception("Explicit MXC configuration was not recognized.");

            var read = new SessionReadResult { Sessions = new List<RunningSession>() };
            AccountProfileService.RequireIdle(read);
            foreach (string state in new[] { "busy", "unreadable", "missing" })
            {
                read.Sessions.Clear();
                if (state == "busy") read.Sessions.Add(new RunningSession());
                read.UnreadableSession = state == "unreadable";
                read.Error = state == "missing" ? "missing" : null;
                try { AccountProfileService.RequireIdle(read); }
                catch (InvalidOperationException) { continue; }
                throw new Exception("Restart allowed with " + state + " sessions.");
            }
            using (var client = new AppServerClient())
            {
                client.Start(home);
                string probe = Path.Combine(home, "probe-mode");
                try
                {
                    File.WriteAllText(probe, "updateRequired");
                    if (!client.ProbeWindowsSandbox().Contains("需要更新")) throw new Exception("Readiness ignored.");
                    File.WriteAllText(probe, "wrong-marker");
                    if (!client.ProbeWindowsSandbox().Contains("回显失败")) throw new Exception("Invalid echo accepted.");
                    foreach (string code in new[] { "3", "1920", "32" })
                    {
                        File.WriteAllText(probe, "error-" + code);
                        string failure = client.ProbeWindowsSandbox();
                        if (!failure.Contains("回显失败") || failure.Contains("private-fixture") ||
                            (code == "32" ? failure.Contains("Windows 错误") : !failure.Contains("Windows 错误 " + code + "）")))
                            throw new Exception("Incorrect or unsanitized sandbox error for " + code);
                    }
                }
                finally { File.Delete(probe); }
            }
            Console.WriteLine("PASS restart guard, login, sandbox readiness and read-only echo, pet and quota readback");
        }

        private static void CheckAlerts()
        {
            var alerts = new QuotaAlerts();
            var snapshot = new UsageSnapshot { ProfileId = "a" };
            var window = new RateWindow { WindowDurationMinutes = 300, ResetsAt = DateTimeOffset.UtcNow.AddHours(1) };
            snapshot.Windows.Add(window);
            Func<int, int> read = percent => { window.RemainingPercent = percent; return alerts.Observe(snapshot); };
            if (read(21) != 0 || read(20) != 20 || read(15) != 0 || read(10) != 10 ||
                read(5) != 5 || read(0) != 0 || alerts.Observe(null) != 0 || read(5) != 0)
                throw new Exception("Incorrect alert thresholds");
            snapshot.ProfileId = "b";
            if (read(4) != 5) throw new Exception("Alert suppressed for B");
            snapshot.ProfileId = "a";
            if (read(4) != 0) throw new Exception("Switch repeated alert");
            window.ResetsAt = window.ResetsAt.Value.AddHours(5);
            if (read(9) != 10) throw new Exception("New cycle alert suppressed");
            Console.WriteLine("PASS 20/10/5 alerts, skipped thresholds, reconnect, distinct accounts and new window");

            read(0);
            snapshot.ProfileId = "b";
            read(55);
            if (alerts.Recovered) throw new Exception("Other account generated a recovery");
            snapshot.ProfileId = "a";
            var week = new RateWindow { WindowDurationMinutes = 10080, RemainingPercent = 0 };
            snapshot.Windows.Add(week);
            read(80);
            if (alerts.Recovered) throw new Exception("Recovery despite a blocked weekly window");
            alerts.Observe(null);
            week.RemainingPercent = 20;
            read(80);
            if (!alerts.Recovered) throw new Exception("Missing actual recovery");
            read(81);
            if (alerts.Recovered) throw new Exception("Duplicate recovery");
            Console.WriteLine("PASS recovery is scoped to an exhausted account and all confirmed windows");
        }

        private static void CheckHistory(string home)
        {
            var vault = Path.Combine(home, "history-test");
            var service = new AccountProfileService(home, vault, delegate { }, null);
            SetLogin(home, "A");
            service.SaveCurrent();
            string id = AccountProfileService.GetActiveIdentity();
            DateTimeOffset start = new DateTimeOffset(DateTime.Today.AddHours(9));
            var sample = new UsageSnapshot { ProfileId = id, FetchedAt = start };
            var shortLimit = new RateWindow { WindowDurationMinutes = 300, RemainingPercent = 87, ResetsAt = start.AddHours(3) };
            var weekly = new RateWindow { WindowDurationMinutes = 10080, RemainingPercent = 34, ResetsAt = start.AddDays(5) };
            sample.Windows.Add(weekly);
            sample.Windows.Add(shortLimit);
            string comparison = sample.ComparisonText();
            if (!comparison.Contains("5h 87%") || !comparison.Contains("周 34%") ||
                !comparison.Contains(weekly.ResetsAt.Value.ToString("MM-dd HH:mm")) ||
                !comparison.Contains(shortLimit.ResetsAt.Value.ToString("MM-dd HH:mm")))
                throw new Exception("Window comparison is ambiguous");
            var mixed = new UsageSnapshot { ProfileId = id, FetchedAt = start };
            mixed.Windows.Add(weekly);
            mixed.Windows.Add(new RateWindow { Kind = RateWindowKind.SpendingLimit, RemainingPercent = 74,
                ResetsAt = start.AddDays(2) });
            if (mixed.ComparisonText().Contains("5h") || !mixed.ComparisonText().Contains("个人 74%") ||
                !mixed.ComparisonText().Contains("周 34%")) throw new Exception("Missing-window comparison failed");
            var mixedDays = new List<QuotaDay>();
            QuotaDay.Observe(mixedDays, mixed);
            mixed.FetchedAt = start.AddMinutes(5);
            mixed.PersonalLimit.RemainingPercent = 70;
            QuotaDay.Observe(mixedDays, mixed);
            if (mixedDays[0].Personal.Observed != 4 || mixedDays[0].Short.Remaining.HasValue)
                throw new Exception("Personal usage mixed with 5h window");
            if (service.History(sample, HistoryAction.Record) != null || Directory.GetFiles(vault, "*.history", SearchOption.AllDirectories).Length != 0)
                throw new Exception("History enabled without opt-in");
            service.History(sample, HistoryAction.Enable);
            shortLimit.RemainingPercent = 81;
            weekly.RemainingPercent = 32;
            sample.FetchedAt = start.AddMinutes(10);
            var days = service.History(sample, HistoryAction.Record);
            if (days.Count != 1 || days[0].Short.Observed != 6 || days[0].Week.Observed != 2)
                throw new Exception("Wrong observed quota deltas");
            sample.FetchedAt = start.AddHours(4);
            shortLimit.ResetsAt = start.AddHours(8);
            shortLimit.RemainingPercent = 70;
            days = service.History(sample, HistoryAction.Record);
            if (days[0].Short.Observed != 6) throw new Exception("Reset counted as consumption");
            sample.FetchedAt = start.AddMinutes(20);
            days = service.History(sample, HistoryAction.Record);
            if (days[0].At != start.AddHours(4).UtcTicks) throw new Exception("Late sample overwrote history");
            string file = Directory.GetFiles(vault, "*.history", SearchOption.AllDirectories)[0];
            if (File.ReadAllText(file).Contains("Remaining")) throw new Exception("Plaintext history");
            SetLogin(home, "B");
            sample.ProfileId = AccountProfileService.GetActiveIdentity();
            if (service.History(sample, HistoryAction.Read) != null) throw new Exception("History mixed accounts");
            service.History(sample, HistoryAction.Enable);
            service.History(sample, HistoryAction.Clear);
            if (service.History(sample, HistoryAction.Record) != null) throw new Exception("History recreated after clear");
            service.RemoveSaved(id);
            if (File.Exists(file)) throw new Exception("Removed account retained history");
            for (int n = 1; n <= 10; n++)
            {
                sample.FetchedAt = start.AddDays(n);
                shortLimit.ResetsAt = sample.FetchedAt.AddHours(2);
                QuotaDay.Observe(days, sample);
            }
            if (days.Count != 7 || days[0].Date != QuotaDay.DayKey(start.AddDays(4).LocalDateTime) ||
                days[6].Short.Observed.HasValue) throw new Exception("Seven-day retention or midnight reset failed");
            Console.WriteLine("PASS comparison, seven local dates, protected opt-in history, resets, late replies, clearing and removal");
        }

        private static void Run(string home)
        {
            var accounts = new AccountProfileService(home, Path.Combine(home, "vault"), delegate { }, null);
            SetLogin(home, "C");
            accounts.SaveCurrent();
            string accountC = AccountProfileService.GetActiveIdentity();
            SetLogin(home, "A");
            object gate = new object();
            int? remaining = null;
            bool lateResultAccepted = false;
            MonitorStatus status = null;
            UsageSnapshot latest = null;
            bool wrongOwnerAccepted = false;
            var mismatches = new List<DateTime>();
            using (UsageMonitorService service = new UsageMonitorService())
            {
                service.SnapshotChanged += delegate(object sender, UsageSnapshotEventArgs args)
                {
                    lock (gate)
                    {
                        latest = args.Snapshot;
                        RateWindow displayed = latest == null ? null : latest.MostConstrainedWindow;
                        remaining = displayed == null ? (int?)null : displayed.RemainingPercent;
                        if (remaining == 3) lateResultAccepted = true;
                        if (remaining == 2) wrongOwnerAccepted = true;
                    }
                };
                service.StatusChanged += delegate(object sender, MonitorStatusEventArgs args)
                {
                    lock (gate)
                    {
                        status = args.Status;
                        if (status.Message.Contains("属于其他账号")) mismatches.Add(DateTime.UtcNow);
                    }
                };
                service.Start();
                WaitFor(delegate { lock (gate) return remaining == 87; }, "initial A quota");

                string mode = Path.Combine(home, "response-mode");
                File.WriteAllText(mode, "offline");
                service.Refresh();
                WaitFor(delegate { lock (gate) return status.IsStale && remaining == 87; }, "offline preserves A's last quota");
                File.WriteAllText(mode, "revoked");
                service.Refresh();
                WaitFor(delegate { lock (gate) return status.Message.Contains("登录"); }, "server rejects unchanged credentials");
                lock (gate) if (remaining != null || status.IsStale)
                    throw new Exception("The rejected login retained its cached quota.");
                File.Delete(mode);
                service.Refresh();
                WaitFor(delegate { lock (gate) return remaining == 87 && status.IsConnected; }, "A recovers after authentication error");

                File.WriteAllText(mode, "auth-required");
                service.Refresh();
                WaitFor(delegate { lock (gate) return status.Message.Contains("登录") && !status.IsStale && remaining == null; },
                    "current CLI authentication-required response clears stale quota");
                File.Delete(mode);
                service.Refresh();
                WaitFor(delegate { lock (gate) return remaining == 87 && status.IsConnected; }, "A recovers after login");

                File.WriteAllText(mode, "wrong-owner");
                service.Refresh();
                WaitFor(delegate { lock (gate) return mismatches.Count >= 2; }, "rejected owner on two consecutive connections");
                lock (gate)
                {
                    if (latest != null || status.IsStale || wrongOwnerAccepted)
                        throw new Exception("Mismatched response published or retained cached quota.");
                    if ((mismatches[1] - mismatches[0]).TotalMilliseconds < 700)
                        throw new Exception("Mismatched responses led to immediate repeated reconnections.");
                }
                File.WriteAllText(mode, "legacy"); // Older responses lack accountId.
                WaitFor(delegate { lock (gate) return remaining == 87; }, "recovery without switching files");
                File.WriteAllText(mode, "personal");
                service.Refresh();
                WaitFor(delegate { lock (gate) return remaining == 42 && status.IsConnected; }, "personal limit without time windows");
                File.WriteAllText(mode, "no-windows");
                service.Refresh();
                WaitFor(delegate { lock (gate) return latest != null && latest.PlanType == "plus" &&
                    remaining == null && status.IsConnected && !status.IsStale; }, "successful quota response without windows clears previous percentage");
                File.Delete(mode);

                File.WriteAllText(Path.Combine(home, "hold"), "");
                service.Refresh();
                WaitFor(delegate { return File.Exists(Path.Combine(home, "pending")); }, "pending A query");
                File.WriteAllText(Path.Combine(home, "offline"), "");
                SetLogin(home, "B");
                File.Delete(Path.Combine(home, "hold"));
                WaitFor(delegate
                {
                    lock (gate) return remaining == null && status != null && !status.IsStale && status.Message.Contains("重试");
                }, "B offline clears A's cached quota");
                lock (gate) if (lateResultAccepted) throw new Exception("An obsolete A reply updated the snapshot.");
                File.Delete(Path.Combine(home, "offline"));
                service.Refresh();
                WaitFor(delegate { lock (gate) return remaining == 34; }, "B quota after recovery");

                int previousGeneration = service.Generation;
                SetLogin(home, "B", true);
                WaitFor(delegate { lock (gate) return remaining == 72 && service.Generation != previousGeneration; },
                    "fresh credentials for the same account");

                using (service.PauseForAccountSwitch())
                {
                    lock (gate) if (remaining != null) throw new Exception("Quota was not cleared before switch.");
                    // The stub keeps this file locked for its entire lifetime.
                    using (File.Open(Path.Combine(home, "process.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                    accounts.Switch(accountC);
                    if (AccountProfileService.GetActiveIdentity() != accountC || !accounts.ListAccounts()[0].IsSaved)
                        throw new Exception("Switch did not activate the saved profile.");
                }
                WaitFor(delegate { lock (gate) return remaining == 56; }, "C quota after protected switch");

                SetLogin(home, "key");
                WaitFor(delegate { lock (gate) return remaining == null && status.Message.Contains("API key"); },
                    "external switch to API key without a manual refresh");
                // A legacy file must not override the auth store that the official CLI actually uses.
                string config = Path.Combine(home, "config.toml");
                File.WriteAllText(config, "cli_auth_credentials_store = \"keyring\"");
                WaitFor(delegate { lock (gate) return remaining == 56; }, "keyring overrides the stale API key file");
                File.Delete(config);
                SetLogin(home, null);
                WaitFor(delegate { lock (gate) return remaining == null && status.Message.Contains("登录"); },
                    "logout without a manual refresh");
            }
        }

        private static void SetLogin(string home, string account, bool renewed = false)
        {
            string path = Path.Combine(home, "auth.json");
            if (account == null) { File.Delete(path); return; }
            string payload = "{\"sub\":\"user-" + account + "\",\"email\":\"fixture@example.test\"}";
            string token = "eyJhbGciOiJub25lIn0." + Convert.ToBase64String(Encoding.UTF8.GetBytes(payload))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".fixture";
            string contents = account == "key" ? "{\"auth_mode\":\"apikey\",\"OPENAI_API_KEY\":\"test-key\"}" :
                Json.Serialize(new { auth_mode = "chatgpt", tokens = new { id_token = token,
                    access_token = token, refresh_token = renewed ? "fixture-renewed" : "fixture-refresh", account_id = account } });
            string temporary = path + ".new";
            File.WriteAllText(temporary, contents);
            if (!File.Exists(path)) { File.Move(temporary, path); return; }
            // A live Windows reader may briefly prevent ReplaceFile in the fixture too.
            for (int attempt = 0; ; attempt++)
            {
                try { File.Replace(temporary, path, null); return; }
                catch (IOException error)
                {
                    if (attempt >= 7 || !AccountProfileService.IsRetryableReplaceError(error)) throw;
                    Thread.Sleep(30 * (attempt + 1));
                }
            }
        }

        private static void WaitFor(Func<bool> predicate, string description)
        {
            Stopwatch clock = Stopwatch.StartNew();
            while (!predicate())
            {
                if (clock.Elapsed.TotalSeconds > 12) throw new TimeoutException(description);
                Thread.Sleep(25);
            }
        }

        private static void CheckMalformedResponses()
        {
            var unavailable = Json.Deserialize<Dictionary<string, object>>("{\"rateLimits\":{}}");
            if (RateLimitParser.Parse(unavailable).MostConstrainedWindow != null)
                throw new Exception("No-window quota unexpectedly has a percentage.");
            foreach (string invalid in new[] { "{}", "{\"rateLimits\":null}", "{\"rateLimits\":false}",
                "{\"rateLimits\":{\"primary\":[]}}", "{\"rateLimits\":{\"primary\":{}}}",
                "{\"rateLimits\":{\"individualLimit\":{\"remainingPercent\":\"unknown\"}}}" })
            {
                try { RateLimitParser.Parse(Json.Deserialize<Dictionary<string, object>>(invalid)); }
                catch (InvalidOperationException) { continue; }
                throw new Exception("Malformed RPC was accepted: " + invalid);
            }
        }

        // Model a real long-lived server that binds its identity when launched.
        private static int FakeServer()
        {
            // JSONL on the app-server pipes is UTF-8, independent of the console code page.
            var utf8 = new UTF8Encoding(false, true);
            Console.SetIn(new StreamReader(Console.OpenStandardInput(), utf8, false));
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
            string home = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (Environment.GetEnvironmentVariable("CODEX_ACCESS_TOKEN") != null ||
                !string.Equals(Directory.GetCurrentDirectory(), home, StringComparison.OrdinalIgnoreCase)) return 2;
            FileStream quotaLock = null;
            try
            {
                string path = Path.Combine(home, "auth.json");
                string account = null;
                bool renewed = false;
                if (File.Exists(path))
                {
                    var auth = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
                    var tokens = JsonValue.AsObject(JsonValue.Get(auth, "tokens"));
                    if (tokens != null)
                    {
                        account = JsonValue.GetString(tokens, "account_id");
                        renewed = JsonValue.GetString(tokens, "refresh_token") == "fixture-renewed";
                    }
                }
                if (File.Exists(Path.Combine(home, "config.toml"))) account = "C";
                string line;
                while ((line = Console.ReadLine()) != null)
                {
                    var request = Json.Deserialize<Dictionary<string, object>>(line);
                    object id;
                    if (!request.TryGetValue("id", out id)) continue;
                    if (Equals(request["method"], "initialize"))
                        Console.WriteLine(Json.Serialize(new { id = id, result = new { } }));
                    else if (Equals(request["method"], "config/read"))
                    {
                        string pathToConfig = Path.Combine(home, "config.toml");
                        string store = File.Exists(pathToConfig) ? "keyring" : "file";
                        var layer = new { name = new { type = "user", file = pathToConfig }, version = "quota-fixture-v1", config = new { } };
                        Console.WriteLine(Json.Serialize(new { id = id, result = new {
                            config = new { cli_auth_credentials_store = store }, layers = new[] { layer } } }));
                    }
                    else if (Equals(request["method"], "windowsSandbox/readiness"))
                    {
                        string mode = Path.Combine(home, "probe-mode");
                        string status = File.Exists(mode) && File.ReadAllText(mode) == "updateRequired" ? "updateRequired" : "ready";
                        Console.WriteLine(Json.Serialize(new { id = id, result = new { status = status } }));
                    }
                    else if (Equals(request["method"], "command/exec"))
                    {
                        var parameters = JsonValue.AsObject(request["params"]);
                        var policy = JsonValue.AsObject(parameters["sandboxPolicy"]);
                        var command = (System.Collections.IList)parameters["command"];
                        if (!Equals(policy["networkAccess"], false) || !Equals(policy["type"], "readOnly") ||
                            command.Count != 5 || !Equals(command[3], "echo") || !Equals(command[4], "CodexUsageMonitor-PROBE"))
                            throw new Exception("Unsafe probe parameters.");
                        string probe = Path.Combine(home, "probe-mode");
                        string mode = File.Exists(probe) ? File.ReadAllText(probe) : null;
                        if (mode != null && mode.StartsWith("error-", StringComparison.Ordinal))
                        {
                            Console.WriteLine(Json.Serialize(new { id = id, error = new {
                                message = "private-fixture CreateProcessWithLogonW failed: " + mode.Substring(6) } }));
                            continue;
                        }
                        string marker = mode == null ? "CodexUsageMonitor-PROBE\r\n" : "wrong";
                        Console.WriteLine(Json.Serialize(new { id = id, result = new { exitCode = 0, stdout = marker } }));
                    }
                    else if (Equals(request["method"], "account/rateLimits/read"))
                    {
                        if (quotaLock == null)
                            quotaLock = File.Open(Path.Combine(home, "process.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                        int used = renewed ? 28 : account == "A" ? 13 : account == "B" ? 66 : 44;
                        if (File.Exists(Path.Combine(home, "hold")))
                        {
                            File.WriteAllText(Path.Combine(home, "pending"), "");
                            WaitFor(delegate { return !File.Exists(Path.Combine(home, "hold")); }, "release delayed reply");
                            used = 97;
                        }
                        if (account == null || (account == "B" && File.Exists(Path.Combine(home, "offline"))))
                            Console.WriteLine(Json.Serialize(new { id = id, error = new { message = account == null ?
                                "codex account authentication required to read rate limits" : "offline" } }));
                        else
                        {
                            string modePath = Path.Combine(home, "response-mode");
                            string mode = File.Exists(modePath) ? File.ReadAllText(modePath) : null;
                            if (Path.GetFileName(home).StartsWith("login-", StringComparison.Ordinal))
                            {
                                mode = Environment.GetEnvironmentVariable("QUOTA_ISOLATED_TEST");
                                string fixture = Environment.GetEnvironmentVariable("QUOTA_FIXTURE");
                                if (mode == "wait")
                                {
                                    File.WriteAllText(Path.Combine(fixture, "query-pending"), "");
                                    Console.ReadLine();
                                    return 0;
                                }
                                if (mode == "external") SetLogin(fixture, account, true);
                                if (mode == "renew-error") { SetLogin(home, account, true); mode = "offline"; }
                                if (mode == "foreign-login") SetLogin(home, "C");
                            }
                            if (mode == "auth-required")
                            {
                                Console.WriteLine(Json.Serialize(new { id = id, error = new { code = -32600,
                                    message = "codex account authentication required to read rate limits" } }));
                                continue;
                            }
                            if (mode == "revoked" || mode == "offline")
                            {
                                Console.WriteLine(Json.Serialize(new { id = id, error = new {
                                    code = mode == "revoked" ? 401 : 503, message = mode } }));
                                continue;
                            }
                            if (mode == "final-response")
                            {
                                File.WriteAllText(Path.Combine(home, "server-pid"), Process.GetCurrentProcess().Id.ToString());
                                Console.WriteLine(Json.Serialize(new { method = "account/rateLimits/updated" }));
                                WaitFor(delegate { return File.Exists(Path.Combine(home, "reader-busy")); }, "busy stdout reader");
                            }
                            if (mode == "wrong-owner")
                                Console.WriteLine(Json.Serialize(new { method = "account/rateLimits/updated" }));
                            var result = new Dictionary<string, object>();
                            if (mode != "legacy")
                                result["accountId"] = mode == "wrong-owner" ? "other-workspace" : account;
                            if (mode == "personal")
                                result["rateLimits"] = new { individualLimit = new { remainingPercent = 42, used = 58, limit = 100, resetsAt = 1800000000 } };
                            else if (mode == "no-windows")
                                result["rateLimits"] = new { planType = "plus", primary = (object)null, secondary = (object)null };
                            else
                                result["rateLimits"] = new { primary = new { usedPercent = mode == "wrong-owner" ? 98 : used, windowDurationMins = 300 } };
                            Console.WriteLine(Json.Serialize(new { id = id, result = result }));
                            if (mode == "final-response") return 0;
                        }
                    }
                }
            }
            finally { if (quotaLock != null) quotaLock.Dispose(); }
            return 0;
        }
    }
}
