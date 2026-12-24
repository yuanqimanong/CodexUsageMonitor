using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace CodexUsageMonitor
{
    // A daily observation contains no email, prompt, token or raw server reply.
    internal sealed class WindowUsage
    {
        public int? Remaining { get; set; }
        public int? Observed { get; set; }
        public long? Reset { get; set; }
        public string Series { get; set; }

        public void Add(RateWindow window, long at)
        {
            long? reset = window != null && window.ResetsAt.HasValue ? (long?)window.ResetsAt.Value.UtcTicks : null;
            if (window == null || (reset.HasValue && reset.Value <= at))
            {
                // Preserve the day's measured usage, but break the comparison
                // baseline so a later reading cannot bridge a gap.
                Series = null;
                Reset = null;
                Remaining = null;
                return;
            }
            string series = window.Identity;
            // Do not interpolate across midnight, resets, model buckets or missing reset times.
            if (Remaining.HasValue && Series == series && reset.HasValue && Reset == reset)
                Observed = (Observed ?? 0) + Math.Max(0, Remaining.Value - window.RemainingPercent);
            Series = series;
            Reset = reset;
            Remaining = window.RemainingPercent;
        }
    }

    internal sealed class QuotaDay
    {
        public string Date { get; set; }
        public long At { get; set; }
        public WindowUsage Short { get; set; }
        public WindowUsage Week { get; set; }
        public WindowUsage Personal { get; set; }

        public static void Observe(List<QuotaDay> days, UsageSnapshot snapshot)
        {
            DateTimeOffset fetched = snapshot.FetchedAt;
            string date = DayKey(fetched.LocalDateTime);
            long at = fetched.UtcTicks;
            if (days.Any(day => day.At >= at)) return;
            var dayRead = days.FirstOrDefault(day => day.Date == date);
            if (dayRead == null)
            {
                dayRead = new QuotaDay { Date = date, Short = new WindowUsage(), Week = new WindowUsage(),
                    Personal = new WindowUsage() };
                days.Add(dayRead);
            }
            dayRead.At = at;
            dayRead.Short.Add(snapshot.ForDuration(300), at);
            dayRead.Week.Add(snapshot.ForDuration(10080), at);
            dayRead.Personal.Add(snapshot.PersonalLimit, at);
            Trim(days, fetched.LocalDateTime);
        }

        internal static string DayKey(DateTime date)
        {
            return date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        }

        internal static void Trim(List<QuotaDay> days, DateTime date)
        {
            string first = DayKey(date.Date.AddDays(-6));
            days.RemoveAll(day => string.CompareOrdinal(day.Date, first) < 0);
        }
    }

    internal enum HistoryAction { Read, Enable, Record, Refresh, Clear }

    internal sealed partial class AccountProfileService
    {
        // Live results can arrive while a manual refresh owns the exclusive vault
        // lease. Queue these workers locally rather than losing either sample.
        private static readonly object historyGate = new object();

        internal List<QuotaDay> History(UsageSnapshot snapshot, HistoryAction action)
        {
            return History(snapshot.ProfileId, action, snapshot);
        }

        internal List<QuotaDay> History(string id, HistoryAction action, UsageSnapshot snapshot = null)
        {
            if (snapshot != null && snapshot.ProfileId != id)
                throw new InvalidOperationException("额度归属不符。");
            if ((action == HistoryAction.Record || action == HistoryAction.Refresh) && snapshot == null)
                throw new InvalidOperationException("缺少额度读数。");
            string path = HistoryPath(id);
            if ((action == HistoryAction.Read || action == HistoryAction.Record) && !File.Exists(path)) return null;
            lock (historyGate)
            using (LockVault())
            {
                if (action == HistoryAction.Record || action == HistoryAction.Refresh || action == HistoryAction.Enable)
                {
                    // Only an explicit enable can start an empty history without a
                    // live sample. Never recreate a profile removed while the UI was open.
                    if (action == HistoryAction.Enable && snapshot == null && ReadStored(ProfilePath(id), id) != null)
                        return HistoryLocked(id, action, null);
                    var active = ReadLive(AuthPath);
                    if (active == null || active.Info.Id != id) throw new InvalidOperationException("当前账号已变化。");
                }
                return HistoryLocked(id, action, snapshot);
            }
        }

        // Called under the vault lease after validating the live or isolated identity.
        private List<QuotaDay> HistoryLocked(string id, HistoryAction action, UsageSnapshot snapshot)
        {
            string path = HistoryPath(id);
            string off = HistoryOffPath(id);
            bool exists = File.Exists(path);
            if (action == HistoryAction.Clear)
            {
                // Absence means "not sampled yet". An explicit opt-out must also
                // survive a restart and the next manual refresh.
                if (exists && !File.Exists(off)) WriteAtomic(off, new byte[0], false, null);
                File.Delete(path);
                return null;
            }
            if (!exists && (action == HistoryAction.Read || action == HistoryAction.Record)) return null;
            if (action != HistoryAction.Enable && File.Exists(off)) return null;
            var serializer = new JavaScriptSerializer();
            byte[] context = Encoding.UTF8.GetBytes(id);
            var days = new List<QuotaDay>();
            if (exists)
            {
                byte[] data = ProtectedData.Unprotect(ReadBytes(path, 65536), context, DataProtectionScope.CurrentUser);
                days = serializer.Deserialize<List<QuotaDay>>(Encoding.UTF8.GetString(data));
                if (days == null || days.Count > 7 || days.Any(d => d == null ||
                    d.At < 0 || d.At > DateTime.MaxValue.Ticks || d.Short == null || d.Week == null || d.Personal == null))
                    throw new InvalidDataException("额度趋势数据无效。");
                QuotaDay.Trim(days, DateTime.Today);
            }
            if (action == HistoryAction.Read) return days;
            if (snapshot != null && !days.Any(day => day.At >= snapshot.FetchedAt.UtcTicks))
                QuotaDay.Observe(days, snapshot);
            else if (exists && action != HistoryAction.Enable) return days;
            byte[] json = Encoding.UTF8.GetBytes(serializer.Serialize(days));
            WriteAtomic(path, ProtectedData.Protect(json, context, DataProtectionScope.CurrentUser), exists, null);
            if (action == HistoryAction.Enable) File.Delete(off);
            return days;
        }
    }
}
