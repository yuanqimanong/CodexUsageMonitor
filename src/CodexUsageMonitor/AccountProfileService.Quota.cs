using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace CodexUsageMonitor
{
    internal sealed partial class AccountProfileService
    {
        // Never query an active token through a second client. Holding the vault
        // lease serializes renewals with login, removal and account switches.
        public UsageSnapshot ReadSavedQuota(string id, CancellationToken cancellation)
        {
            bool ignored;
            return ReadSavedQuota(id, cancellation, false, out ignored);
        }

        internal UsageSnapshot ReadSavedQuota(string id, CancellationToken cancellation, bool recordHistory,
            out bool historyFailed)
        {
            historyFailed = false;
            cancellation.ThrowIfCancellationRequested();
            CheckFileStore();
            lock (historyGate)
            using (LockVault())
            {
                cancellation.ThrowIfCancellationRequested();
                string path = ProfilePath(id);
                Credential original = ReadStored(path, id);
                if (original == null || original.AccountId == null)
                    throw new InvalidOperationException("此存档无法读取订阅额度。");
                RequireInactive(id);
                string isolated = Path.Combine(vault, "login-" + Guid.NewGuid().ToString("N"));
                using (OpenLoginLease(isolated))
                {
                    CreatePrivateDirectory(isolated);
                    UsageSnapshot snapshot;
                    try
                    {
                        string auth = Path.Combine(isolated, "auth.json");
                        WriteAtomic(auth, original.Bytes, false, null);
                        IDictionary<string, object> response;
                        try
                        {
                            using (var client = new AppServerClient())
                            using (cancellation.Register(client.InterruptQueries))
                            {
                                cancellation.ThrowIfCancellationRequested();
                                client.Start(isolated);
                                if (client.ReadCredentialStore() != "file")
                                    throw new InvalidOperationException("临时目录的凭据存储不可用。");
                                RequireInactive(id);
                                response = client.ReadRateLimits(TimeSpan.FromSeconds(12));
                            }
                        }
                        finally
                        {
                            // The official client can rotate a token even if its
                            // subsequent quota RPC fails. Read it only after exit.
                            Credential latest = ReadLive(auth);
                            Credential stored = ReadStored(path, id);
                            if (latest == null || latest.Info.Id != id || stored == null ||
                                !stored.Bytes.SequenceEqual(original.Bytes))
                                throw new InvalidOperationException("账号存档已变化，请重新检查。");
                            if (!latest.Bytes.SequenceEqual(original.Bytes))
                            {
                                StoreCredential(PreviousPath(id), original);
                                StoreCredential(path, latest);
                            }
                        }
                        cancellation.ThrowIfCancellationRequested();
                        RequireInactive(id);
                        object owner = JsonValue.Get(response, "accountId");
                        if (owner != null && !string.Equals(owner as string, original.AccountId, StringComparison.Ordinal))
                            throw new InvalidOperationException("额度归属不符。");
                        snapshot = RateLimitParser.ParseForAccount(response, original.Info.Plan);
                        snapshot.ProfileId = id;
                    }
                    finally { DeleteLoginDirectory(isolated); }
                    cancellation.ThrowIfCancellationRequested();
                    if (recordHistory)
                    {
                        try { HistoryLocked(id, HistoryAction.Refresh, snapshot); }
                        catch (Exception) { historyFailed = true; } // Preserve a valid quota even if local storage fails.
                    }
                    return snapshot;
                }
            }
        }

        private void RequireInactive(string id)
        {
            Credential active = ReadLive(AuthPath);
            if (active != null && active.Info.Id == id)
                throw new InvalidOperationException("账号已变为当前登录，请使用实时额度。");
        }
    }

    // Remember the deepest threshold reported for each account and window.
    // Rotation of credentials and brief disconnects do not reset these markers.
    internal sealed class QuotaAlerts
    {
        private sealed class Alert
        {
            public DateTimeOffset? Reset;
            public int Level;
        }

        private sealed class Exhaustion
        {
            public readonly HashSet<string> Windows = new HashSet<string>();
            public bool AwaitingPermission;
        }

        private readonly Dictionary<string, Alert> alerts = new Dictionary<string, Alert>();
        private readonly Dictionary<string, Exhaustion> depleted = new Dictionary<string, Exhaustion>();

        public bool Recovered { get; private set; }
        public long LastLowAlertUtcTicks { get; private set; }

        public QuotaAlerts(long lastLowAlertUtcTicks = 0)
        {
            if (lastLowAlertUtcTicks > 0 && lastLowAlertUtcTicks <= DateTime.UtcNow.Ticks)
                LastLowAlertUtcTicks = lastLowAlertUtcTicks;
        }

        private void ObserveRecovery(UsageSnapshot snapshot, RateWindow lowest)
        {
            Exhaustion blocked;
            if (!depleted.TryGetValue(snapshot.ProfileId, out blocked))
            {
                if (lowest == null || lowest.RemainingPercent != 0) return;
                depleted[snapshot.ProfileId] = blocked = new Exhaustion();
            }
            // Once the server explicitly denies ordinary use, a percentage
            // increase alone cannot confirm recovery. Older CLIs omit this flag.
            if (snapshot.OrdinaryUsageAllowed.HasValue)
                blocked.AwaitingPermission = !snapshot.OrdinaryUsageAllowed.Value;
            if (lowest == null) return;
            foreach (var group in snapshot.Windows.Where(w => w.Kind == lowest.Kind)
                         .GroupBy(w => w.Identity))
            {
                if (group.Any(w => w.RemainingPercent == 0)) blocked.Windows.Add(group.Key);
                else blocked.Windows.Remove(group.Key);
            }
            if (blocked.Windows.Count > 0 || blocked.AwaitingPermission || snapshot.IncludedQuotaBlocked) return;
            depleted.Remove(snapshot.ProfileId);
            Recovered = true;
        }

        public int Observe(UsageSnapshot snapshot, DateTimeOffset? now = null,
            bool lowEnabled = true, bool recoveryEnabled = true)
        {
            Recovered = false;
            if (snapshot == null || string.IsNullOrEmpty(snapshot.ProfileId)) return 0;
            RateWindow window = snapshot.MostConstrainedWindow;
            ObserveRecovery(snapshot, window);
            if (window == null) return 0;
            string key = snapshot.ProfileId + "/" + window.Identity;
            Alert alert;
            if (!alerts.TryGetValue(key, out alert) || alert.Reset != window.ResetsAt)
                alerts[key] = alert = new Alert { Reset = window.ResetsAt, Level = 100 };
            int percent = window.RemainingPercent;
            if (percent > 20)
            {
                if (!alert.Reset.HasValue) alert.Level = 100;
                return 0;
            }
            int level = percent <= 5 ? 5 : percent <= 10 ? 10 : 20;
            if (level >= alert.Level || !lowEnabled || (recoveryEnabled && Recovered)) return 0;
            // One rolling hour across all profiles and windows. Leave any lower
            // threshold pending until a fresh reading confirms it after the hour.
            long ticks = (now ?? DateTimeOffset.UtcNow).UtcTicks;
            if (LastLowAlertUtcTicks != 0 && ticks - LastLowAlertUtcTicks < TimeSpan.TicksPerHour) return 0;
            alert.Level = level;
            LastLowAlertUtcTicks = ticks;
            return level;
        }
    }
}
