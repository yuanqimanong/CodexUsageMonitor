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
            cancellation.ThrowIfCancellationRequested();
            CheckFileStore();
            using (LockVault())
            {
                string path = ProfilePath(id);
                Credential original = ReadStored(path, id);
                if (original == null || original.AccountId == null)
                    throw new InvalidOperationException("此存档无法读取订阅额度。");
                RequireInactive(id);
                string isolated = Path.Combine(vault, "login-" + Guid.NewGuid().ToString("N"));
                using (OpenLoginLease(isolated))
                {
                    CreatePrivateDirectory(isolated);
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
                        var snapshot = RateLimitParser.Parse(response);
                        snapshot.ProfileId = id;
                        return snapshot;
                    }
                    finally { DeleteLoginDirectory(isolated); }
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

        private readonly Dictionary<string, Alert> alerts = new Dictionary<string, Alert>();
        private readonly Dictionary<string, HashSet<string>> depleted = new Dictionary<string, HashSet<string>>();

        public bool Recovered { get; private set; }

        private void ObserveRecovery(UsageSnapshot snapshot, RateWindowKind kind)
        {
            HashSet<string> blocked;
            if (!depleted.TryGetValue(snapshot.ProfileId, out blocked))
                blocked = new HashSet<string>();
            bool wasBlocked = blocked.Count > 0;
            foreach (var group in snapshot.Windows.Where(w => w.Kind == kind)
                         .GroupBy(w => w.Identity))
            {
                if (group.Any(w => w.RemainingPercent == 0)) blocked.Add(group.Key);
                else blocked.Remove(group.Key);
            }
            if (blocked.Count > 0) depleted[snapshot.ProfileId] = blocked;
            else depleted.Remove(snapshot.ProfileId);
            Recovered = wasBlocked && blocked.Count == 0;
        }

        public int Observe(UsageSnapshot snapshot)
        {
            Recovered = false;
            if (snapshot == null || string.IsNullOrEmpty(snapshot.ProfileId)) return 0;
            RateWindow window = snapshot.MostConstrainedWindow;
            if (window == null) return 0;
            ObserveRecovery(snapshot, window.Kind);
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
            if (level >= alert.Level) return 0;
            alert.Level = level;
            return level;
        }
    }
}
