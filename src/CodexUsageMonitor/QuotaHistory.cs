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
            if (window == null) return;
            long? reset = window.ResetsAt.HasValue ? (long?)window.ResetsAt.Value.UtcTicks : null;
            if (reset.HasValue && reset.Value <= at) return;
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

    internal enum HistoryAction { Read, Enable, Record, Clear }

    internal sealed partial class AccountProfileService
    {
        // The presence of a protected history file is the opt-in for this home + account.
        // A late background sample must never recreate a disabled or removed history.
        internal List<QuotaDay> History(UsageSnapshot snapshot, HistoryAction action)
        {
            string id = snapshot.ProfileId;
            string path = HistoryPath(id);
            if (action != HistoryAction.Enable && !File.Exists(path)) return null;
            using (LockVault())
            {
                if (action == HistoryAction.Clear)
                {
                    File.Delete(path);
                    return null;
                }
                bool exists = File.Exists(path);
                if (!exists && action != HistoryAction.Enable) return null;
                var serializer = new JavaScriptSerializer();
                byte[] context = Encoding.UTF8.GetBytes(id);
                var days = new List<QuotaDay>();
                if (exists)
                {
                    byte[] data = ProtectedData.Unprotect(ReadBytes(path, 65536), context, DataProtectionScope.CurrentUser);
                    days = serializer.Deserialize<List<QuotaDay>>(Encoding.UTF8.GetString(data));
                    if (days == null || days.Count > 7 ||
                        days.Any(d => d == null || d.Short == null || d.Week == null || d.Personal == null))
                        throw new InvalidDataException("额度趋势数据无效。");
                    QuotaDay.Trim(days, DateTime.Today);
                }
                if (action == HistoryAction.Read) return days;

                var active = ReadLive(AuthPath);
                if (active == null || active.Info.Id != id) throw new InvalidOperationException("当前账号已变化。");
                if (days.Any(day => day.At >= snapshot.FetchedAt.UtcTicks)) return days;
                QuotaDay.Observe(days, snapshot);
                byte[] json = Encoding.UTF8.GetBytes(serializer.Serialize(days));
                WriteAtomic(path, ProtectedData.Protect(json, context, DataProtectionScope.CurrentUser), exists, null);
                return days;
            }
        }
    }
}
