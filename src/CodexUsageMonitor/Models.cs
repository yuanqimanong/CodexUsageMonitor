using System;
using System.Collections.Generic;
using System.Linq;

namespace CodexUsageMonitor
{
    internal enum RateWindowKind
    {
        RateLimit,
        SpendingLimit
    }

    internal sealed class RateWindow
    {
        public string BucketId { get; set; }
        public string BucketName { get; set; }
        public string WindowName { get; set; }
        public int UsedPercent { get; set; }
        public int RemainingPercent { get; set; }
        public long? WindowDurationMinutes { get; set; }
        public DateTimeOffset? ResetsAt { get; set; }
        public RateWindowKind Kind { get; set; }

        public string Identity
        {
            get
            {
                return string.Format(
                    "{0}:{1}:{2}",
                    BucketId ?? string.Empty,
                    WindowName ?? string.Empty,
                    WindowDurationMinutes.HasValue
                        ? WindowDurationMinutes.Value.ToString()
                        : string.Empty);
            }
        }
    }

    internal sealed class UsageSnapshot
    {
        public UsageSnapshot()
        {
            Windows = new List<RateWindow>();
        }

        public string ProfileId { get; set; }
        public string PlanType { get; set; }
        public string CreditsBalance { get; set; }
        public bool? HasCredits { get; set; }
        public bool? UnlimitedCredits { get; set; }
        public string RateLimitReachedType { get; set; }
        public DateTimeOffset FetchedAt { get; set; }
        public List<RateWindow> Windows { get; private set; }

        public RateWindow ForDuration(long minutes)
        {
            return Windows.Where(w => w.Kind == RateWindowKind.RateLimit &&
                w.WindowDurationMinutes == minutes).OrderBy(w => w.RemainingPercent)
                .ThenBy(w => w.ResetsAt ?? DateTimeOffset.MaxValue).FirstOrDefault();
        }

        public RateWindow PersonalLimit
        {
            get
            {
                return Windows.Where(w => w.Kind == RateWindowKind.SpendingLimit)
                    .OrderBy(w => w.RemainingPercent).FirstOrDefault();
            }
        }

        public string ComparisonText()
        {
            var shortLimit = ForDuration(300);
            var weekly = ForDuration(10080);
            var personal = PersonalLimit;
            var lowest = MostConstrainedWindow;
            string read = FetchedAt.ToLocalTime().ToString("MM-dd HH:mm") + " 读取";
            if (lowest == null) return (UnlimitedCredits == true ? "无限" : "暂无窗口") + " · " + read;
            var amounts = new List<string>();
            var times = new List<string>();
            Action<string, RateWindow> add = (label, window) =>
            {
                if (window == null) return;
                amounts.Add(label + " " + window.RemainingPercent + "%");
                if (window.ResetsAt.HasValue)
                    times.Add(label + " " + window.ResetsAt.Value.ToLocalTime().ToString("MM-dd HH:mm"));
            };
            add("5h", shortLimit);
            add("周", weekly);
            add("个人", personal);
            if (lowest != shortLimit && lowest != weekly && lowest != personal)
                add("最低", lowest);
            return string.Join("   ", amounts) + " · " + read +
                (times.Count == 0 ? "" : "\n重置   " + string.Join("   ", times));
        }

        public RateWindow MostConstrainedWindow
        {
            get
            {
                return Windows
                    // Prefer time-window quotas, falling back to the personal spending limit.
                    .OrderBy(window => window.Kind)
                    .ThenBy(window => window.RemainingPercent)
                    .ThenBy(window => window.ResetsAt ?? DateTimeOffset.MaxValue)
                    .FirstOrDefault();
            }
        }
    }

    internal sealed class MonitorStatus
    {
        public MonitorStatus(string message, bool isConnected, bool isStale)
        {
            Message = message;
            IsConnected = isConnected;
            IsStale = isStale;
        }

        public string Message { get; private set; }
        public string ProfileId { get; internal set; }
        public bool LoginRequired { get; internal set; }
        public bool IsConnected { get; private set; }
        public bool IsStale { get; private set; }
    }
}
