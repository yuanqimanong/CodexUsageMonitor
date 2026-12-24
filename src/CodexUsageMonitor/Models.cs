using System;
using System.Collections.Generic;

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
                    // Preserve the stored v3.1.0 series key across the label correction.
                    Kind == RateWindowKind.SpendingLimit ? "个人额度" : WindowName ?? string.Empty,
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
        private string planType;
        private bool workspace;
        public string PlanType
        {
            get { return planType; }
            set
            {
                planType = value;
                PlanLabel = AccountPlan.Describe(value, out workspace);
            }
        }
        internal string PlanLabel { get; private set; }
        public bool IsWorkspacePlan
        {
            get { return workspace || (RateLimitReachedType != null &&
                RateLimitReachedType.StartsWith("workspace_", StringComparison.Ordinal)); }
        }
        public bool? OrdinaryUsageAllowed { get; set; }
        public bool? SpendControlReached { get; set; }
        public bool UnlimitedPersonalLimit { get; set; }
        public string CreditsBalance { get; set; }
        public bool? HasCredits { get; set; }
        public bool? UnlimitedCredits { get; set; }
        public string RateLimitReachedType { get; set; }
        public bool IncludedQuotaBlocked
        {
            get { return OrdinaryUsageAllowed == false ||
                (!OrdinaryUsageAllowed.HasValue && RateLimitReachedType == "rate_limit_reached"); }
        }
        public DateTimeOffset FetchedAt { get; set; }
        public List<RateWindow> Windows { get; private set; }

        public RateWindow ForDuration(long minutes)
        {
            return FindLowest(RateWindowKind.RateLimit, minutes);
        }

        public RateWindow PersonalLimit
        {
            get { return FindLowest(RateWindowKind.SpendingLimit, null); }
        }

        public RateWindow MostConstrainedWindow
        {
            // A workspace member cap cannot stand in for an included allowance.
            get { return IsWorkspacePlan ? FindLowest(RateWindowKind.RateLimit, null) : FindLowest(null, null); }
        }

        private RateWindow FindLowest(RateWindowKind? kind, long? minutes)
        {
            // Keep the first matching personal limit on ties. Time windows
            // take precedence in the overview, then the earliest reset.
            RateWindow lowest = null;
            foreach (var window in Windows)
            {
                if (kind.HasValue && window.Kind != kind.Value) continue;
                if (minutes.HasValue && window.WindowDurationMinutes != minutes) continue;
                if (lowest == null || window.Kind < lowest.Kind) { lowest = window; continue; }
                if (window.Kind != lowest.Kind) continue;
                if (window.RemainingPercent < lowest.RemainingPercent ||
                    (window.RemainingPercent == lowest.RemainingPercent && kind != RateWindowKind.SpendingLimit &&
                     (window.ResetsAt ?? DateTimeOffset.MaxValue) < (lowest.ResetsAt ?? DateTimeOffset.MaxValue)))
                    lowest = window;
            }
            return lowest;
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
