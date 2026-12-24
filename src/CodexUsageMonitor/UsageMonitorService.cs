using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace CodexUsageMonitor
{
    internal sealed class UsageMonitorService : IDisposable
    {
        private readonly object gate = new object();
        private readonly ManualResetEvent stopEvent = new ManualResetEvent(false);
        private readonly AutoResetEvent refreshEvent = new AutoResetEvent(false);
        private readonly AutoResetEvent quotaUpdateEvent = new AutoResetEvent(false);
        private readonly Stopwatch sinceQuotaRead = new Stopwatch();
        private readonly Random random = new Random();
        private readonly string codexHome = Path.GetFullPath(LocalSessionReader.DefaultHome());
        private Thread worker;
        private Timer accountTimer;
        private AppServerClient activeClient;
        private int activeClientGeneration;
        private int generation;
        private bool probingCredentials;
        private bool paused;
        private bool disposed;
        private string credentialRevision;
        private bool missingFileLogin;
        private string activeProfileId;
        private string activePlan;
        private long authWriteTime;
        private long configWriteTime;
        private DateTime verifyIdentityBy;
        private UsageSnapshot lastSnapshot;

        public event EventHandler<UsageSnapshotEventArgs> SnapshotChanged;
        public event EventHandler<MonitorStatusEventArgs> StatusChanged;

        public int Generation { get { return Thread.VolatileRead(ref generation); } }

        public void Start()
        {
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException(GetType().FullName);
                if (worker != null) return;
                worker = new Thread(Run) { IsBackground = true, Name = "Codex Usage Monitor Service" };
                worker.Start();
                accountTimer = new Timer(delegate { CheckCredentials(skipBusy: true); }, null, 2000, 2000);
            }
        }

        public void Refresh()
        {
            lock (gate)
            {
                if (!disposed) refreshEvent.Set();
            }
        }

        // Perform credential writes while the old app-server is fully stopped. This also
        // prevents an in-flight OAuth renewal from writing the old login back after a switch.
        public IDisposable PauseForAccountSwitch()
        {
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException(GetType().FullName);
                if (paused) throw new InvalidOperationException("账号切换正在进行。");
                paused = true;
                InvalidateLocked("正在切换账号…");
                DateTime deadline = DateTime.UtcNow.AddSeconds(20);
                while (activeClient != null || probingCredentials)
                {
                    TimeSpan remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero || !Monitor.Wait(gate, remaining))
                    {
                        ResumeAfterSwitch();
                        throw new InvalidOperationException("额度查询进程仍在退出，请稍后重试切换。");
                    }
                }
                if (disposed) throw new ObjectDisposedException(GetType().FullName);
                return new SwitchPause(this);
            }
        }

        private void ResumeAfterSwitch()
        {
            lock (gate)
            {
                paused = false;
                if (disposed) return;
                credentialRevision = null;
                InvalidateLocked("正在读取当前账号额度…");
            }
        }

        private string CheckCredentials(bool verifyIdentity = false, bool skipBusy = false)
        {
            long authWrite;
            long configWrite;
            int readGeneration;
            lock (gate)
            {
                while (probingCredentials && !paused && !disposed)
                {
                    if (skipBusy) return null;
                    Monitor.Wait(gate);
                }
                if (disposed || paused) return null;
                authWrite = LastWriteTime(Path.Combine(codexHome, "auth.json"));
                configWrite = LastWriteTime(Path.Combine(codexHome, "config.toml"));
                // Poll only file metadata in the common idle case. Periodically recheck
                // identity even on filesystems/copy tools that preserve modification times.
                if (!verifyIdentity && credentialRevision != null && authWrite == authWriteTime &&
                    configWrite == configWriteTime && DateTime.UtcNow < verifyIdentityBy) return null;
                probingCredentials = true;
                readGeneration = generation;
            }
            // Resolving a changed config can launch a temporary official app-server.
            // Do not hold the UI/service gate while waiting for that process.
            try
            {
                string identity;
                string accountId = null;
                string plan = null;
                try
                {
                    identity = AccountProfileService.GetActiveIdentity(out accountId, out plan);
                }
                catch (Exception ex)
                {
                    // The official client can still handle logins outside the profile manager's format.
                    if (!(ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException ||
                          ex is InvalidOperationException || ex is FormatException || ex is ArgumentException ||
                          ex is TimeoutException || ex is System.ComponentModel.Win32Exception || ex is NotSupportedException)) throw;
                    identity = "unavailable";
                }
                string revision = identity + ":" + authWrite;
                lock (gate)
                {
                    if (readGeneration != generation || paused || disposed) return null;
                    authWriteTime = authWrite;
                    configWriteTime = configWrite;
                    verifyIdentityBy = DateTime.UtcNow.AddSeconds(identity == "unavailable" ? 2 : 15);
                    bool changed = credentialRevision != null && credentialRevision != revision;
                    credentialRevision = revision;
                    // Only an explicitly checked file store with no auth.json
                    // yields an empty identity. Unknown stores still use the CLI.
                    missingFileLogin = identity.Length == 0;
                    activeProfileId = identity.StartsWith("chatgpt-", StringComparison.Ordinal) ? identity : null;
                    activePlan = activeProfileId == null ? null : plan;
                    if (changed) InvalidateLocked("账号登录已更新，正在读取额度…");
                    return accountId;
                }
            }
            finally
            {
                lock (gate)
                {
                    probingCredentials = false;
                    Monitor.PulseAll(gate);
                }
            }
        }

        private static long LastWriteTime(string path)
        {
            try { return File.GetLastWriteTimeUtc(path).Ticks; }
            catch (IOException) { return -1; }
            catch (UnauthorizedAccessException) { return -1; }
            catch (System.Security.SecurityException) { return -1; }
            catch (ArgumentException) { return -1; }
            catch (NotSupportedException) { return -1; }
        }

        private void InvalidateLocked(string message)
        {
            if (activeClient != null) activeClient.InterruptQueries();
            refreshEvent.Set();
            ClearSnapshotLocked(message);
        }

        private void ClearSnapshotLocked(string message, bool loginRequired = false)
        {
            generation++;
            lastSnapshot = null;
            PublishSnapshot(null, generation);
            PublishStatus(message, false, false, generation, loginRequired);
        }

        private void Run()
        {
            int attempt = 0;
            WaitHandle[] wake = { stopEvent, refreshEvent };
            while (!stopEvent.WaitOne(0))
            {
                CheckCredentials();
                AppServerClient client = null;
                int current;
                lock (gate)
                {
                    if (disposed) return;
                    current = generation;
                    if (!paused && credentialRevision != null)
                    {
                        if (missingFileLogin)
                            PublishStatus("请先登录 Codex Desktop", false, false, current, true);
                        else if (credentialRevision.StartsWith("api-", StringComparison.Ordinal))
                            PublishStatus("API key 没有 ChatGPT 订阅额度", false, false, current);
                        else
                        {
                            activeClient = client = new AppServerClient();
                            activeClientGeneration = current;
                        }
                    }
                }
                if (client == null)
                {
                    WaitHandle.WaitAny(wake);
                    continue;
                }

                int retryDelay = 0;
                try
                {
                    lock (gate)
                    {
                        if (generation != current || disposed) continue;
                        PublishStatus("正在连接 Codex…", false, lastSnapshot != null, current);
                    }
                    client.RateLimitsUpdated += HandleRateLimitsUpdated;
                    client.Start(codexHome);
                    WaitHandle[] clientWake = { stopEvent, refreshEvent, client.ClosedWaitHandle, quotaUpdateEvent };
                    WaitHandle[] urgentWake = { stopEvent, refreshEvent, client.ClosedWaitHandle };
                    while (!stopEvent.WaitOne(0) && current == Generation)
                    {
                        lock (gate)
                        {
                            if (disposed || current != generation) break;
                            // The full read covers any updates queued before its response.
                            refreshEvent.Reset();
                            quotaUpdateEvent.Reset();
                            sinceQuotaRead.Reset();
                        }
                        IDictionary<string, object> response = client.ReadRateLimits(TimeSpan.FromSeconds(15));
                        lock (gate) sinceQuotaRead.Restart();
                        // Verify the file after the RPC. The local identity and workspace ID
                        // must come from the same read in case another client switched accounts.
                        string expectedAccountId = CheckCredentials(true);
                        lock (gate)
                        {
                            if (current != generation || disposed) break;
                            object responseAccountId = JsonValue.Get(response, "accountId");
                            if (expectedAccountId != null && responseAccountId != null &&
                                !string.Equals(expectedAccountId, responseAccountId as string, StringComparison.Ordinal))
                            {
                                ClearSnapshotLocked("额度响应属于其他账号，正在重新连接…");
                                current = generation;
                                retryDelay = GetRetryDelaySeconds(++attempt);
                                break;
                            }
                            UsageSnapshot snapshot = RateLimitParser.ParseForAccount(response, activePlan);
                            snapshot.ProfileId = activeProfileId;
                            lastSnapshot = snapshot;
                            attempt = 0;
                            PublishSnapshot(snapshot, current);
                            PublishStatus("实时连接", true, false, current);
                        }
                        int reason = WaitHandle.WaitAny(clientWake, TimeSpan.FromMinutes(1));
                        if (reason == 3)
                        {
                            // Coalesce independent pushes. Manual refresh and
                            // credential changes bypass this cooldown.
                            TimeSpan remaining = TimeSpan.FromSeconds(5) - sinceQuotaRead.Elapsed;
                            if (remaining > TimeSpan.Zero) reason = WaitHandle.WaitAny(urgentWake, remaining);
                        }
                        if (reason == 2)
                            throw new IOException("Codex app-server connection closed.");
                        if (reason == 1 && current == Generation) stopEvent.WaitOne(250);
                        CheckCredentials();
                    }
                }
                catch (Exception error)
                {
                    CheckCredentials(true);
                    lock (gate)
                    {
                        if (!disposed && current == generation)
                        {
                            bool loginRequired;
                            string message = BuildFriendlyError(error, out loginRequired);
                            if (loginRequired && lastSnapshot != null)
                            {
                                ClearSnapshotLocked(message, true);
                                current = generation;
                            }
                            else PublishStatus(message, false, lastSnapshot != null, current, loginRequired);
                            retryDelay = GetRetryDelaySeconds(++attempt);
                        }
                    }
                }
                finally
                {
                    client.RateLimitsUpdated -= HandleRateLimitsUpdated;
                    client.Dispose();
                    lock (gate)
                    {
                        activeClient = null;
                        Monitor.PulseAll(gate);
                    }
                }

                if (current != Generation) attempt = 0;
                if (retryDelay > 0) WaitHandle.WaitAny(wake, TimeSpan.FromSeconds(retryDelay));
            }
        }

        private void HandleRateLimitsUpdated(object sender, EventArgs eventArgs)
        {
            lock (gate)
            {
                // Some CLI versions echo the update directly before or after
                // every reply. Debouncing alone would keep that loop alive.
                if (!disposed && sender == activeClient && activeClientGeneration == generation &&
                    sinceQuotaRead.IsRunning && sinceQuotaRead.ElapsedMilliseconds >= 250)
                    quotaUpdateEvent.Set();
            }
        }

        private int GetRetryDelaySeconds(int attempt)
        {
            int[] delays = { 1, 2, 5, 10, 30, 60 };
            int index = Math.Min(Math.Max(0, attempt - 1), delays.Length - 1);
            int baseDelay = delays[index];
            return baseDelay + random.Next(0, Math.Max(1, baseDelay / 4 + 1));
        }

        internal static string BuildFriendlyError(Exception error, out bool loginRequired)
        {
            loginRequired = false;
            string message = error.Message ?? string.Empty;
            string normalized = message.ToLowerInvariant();

            if (normalized.Contains("找不到 codex") ||
                error is System.IO.FileNotFoundException)
            {
                return "未找到 Codex Desktop";
            }

            if (normalized.Contains("401") ||
                normalized.Contains("unauthorized") ||
                normalized.Contains("authentication required") ||
                normalized.Contains("not logged in") ||
                normalized.Contains("sign in") ||
                normalized.Contains("登录"))
            {
                loginRequired = true;
                return "请先登录 Codex Desktop";
            }

            if (normalized.Contains("timed out") ||
                normalized.Contains("timeout"))
            {
                return "连接超时，正在重试";
            }

            if (normalized.Contains("method") &&
                normalized.Contains("not found"))
            {
                return "当前 Codex 版本不兼容";
            }

            return "连接中断，正在重试";
        }

        private void PublishSnapshot(UsageSnapshot snapshot, int current)
        {
            EventHandler<UsageSnapshotEventArgs> handler = SnapshotChanged;
            if (handler != null) handler(this, new UsageSnapshotEventArgs(snapshot, current));
        }

        private void PublishStatus(string message, bool connected, bool stale, int current, bool loginRequired = false)
        {
            EventHandler<MonitorStatusEventArgs> handler = StatusChanged;
            if (handler != null)
                handler(this, new MonitorStatusEventArgs(new MonitorStatus(message, connected, stale)
                    { ProfileId = activeProfileId, LoginRequired = loginRequired }, current));
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                if (accountTimer != null) accountTimer.Dispose();
                stopEvent.Set();
                if (activeClient != null) activeClient.InterruptQueries();
            }
            if (worker == null || (worker != Thread.CurrentThread && worker.Join(6000)))
            {
                refreshEvent.Close();
                quotaUpdateEvent.Close();
                stopEvent.Close();
            }
        }

        private sealed class SwitchPause : IDisposable
        {
            private UsageMonitorService owner;
            public SwitchPause(UsageMonitorService owner) { this.owner = owner; }
            public void Dispose()
            {
                UsageMonitorService service = Interlocked.Exchange(ref owner, null);
                if (service != null) service.ResumeAfterSwitch();
            }
        }
    }

    internal sealed class UsageSnapshotEventArgs : EventArgs
    {
        public UsageSnapshotEventArgs(UsageSnapshot snapshot, int generation)
        {
            Snapshot = snapshot;
            Generation = generation;
        }

        public UsageSnapshot Snapshot { get; private set; }
        public int Generation { get; private set; }
    }

    internal sealed class MonitorStatusEventArgs : EventArgs
    {
        public MonitorStatusEventArgs(MonitorStatus status, int generation)
        {
            Status = status;
            Generation = generation;
        }

        public MonitorStatus Status { get; private set; }
        public int Generation { get; private set; }
    }
}
