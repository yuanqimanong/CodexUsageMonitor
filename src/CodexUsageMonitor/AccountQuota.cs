using System;
using System.Collections.Generic;

namespace CodexUsageMonitor
{
    // The same presentation is used for the live login and isolated saved-account reads.
    internal sealed class AccountQuota
    {
        public string Plan { get; private set; }
        public string Included { get; private set; }
        public bool IncludedWarning { get; private set; }
        public string Credits { get; private set; }
        public bool CreditsWarning { get; private set; }
        public string SpendingNote { get; private set; }
        public string ReadTime { get; private set; }
        public List<QuotaMetric> Windows { get; private set; }

        public AccountQuota(string savedPlan, UsageSnapshot snapshot, string message, bool stale = false)
        {
            Windows = new List<QuotaMetric>();
            string plan = snapshot == null ? null : snapshot.PlanType;
            bool team = false;
            Plan = AccountPlan.IsUnknown(plan)
                ? AccountPlan.Describe(savedPlan, out team) : snapshot.PlanLabel;
            if (snapshot == null)
            {
                Included = message;
                return;
            }

            team = team || snapshot.IsWorkspacePlan;
            ReadTime = (stale ? "上次读取 " : "读取 ") + snapshot.FetchedAt.ToLocalTime().ToString("MM-dd HH:mm");
            string label = team ? "团队额度" : "套餐额度";
            // Remaining percentages and spending credits are independent of the
            // server's permission to use the included quota.
            if (snapshot.OrdinaryUsageAllowed == true) Included = label + "可用";
            else if (snapshot.IncludedQuotaBlocked)
            {
                Included = label + "受限";
                IncludedWarning = true;
            }
            else Included = label + (snapshot.Windows.Count == 0 ? "未返回" : "状态未知");

            DescribeCredits(snapshot, team);
            var shortLimit = snapshot.ForDuration(300);
            var weekly = snapshot.ForDuration(10080);
            var personal = snapshot.PersonalLimit;
            var lowest = snapshot.MostConstrainedWindow;
            AddWindow("5 小时", shortLimit);
            AddWindow("每周", weekly);
            AddWindow(team ? "成员上限" : "消费上限", personal,
                team ? "当前成员可消耗的工作空间点数上限。余额不足时，即使上限有剩余也无法使用点数。" : "本期消费上限的剩余比例。");
            if (team && personal != null)
                SpendingNote = "成员上限仅限制工作空间点数的使用，不代表个人套餐额度。";
            else if (snapshot.UnlimitedPersonalLimit && personal == null)
                SpendingNote = team ? "未设成员消费上限，实际用量仍受工作空间余额限制。" : "未设置消费上限。";
            if (lowest != shortLimit && lowest != weekly && lowest != personal)
                AddWindow("最低", lowest);
        }

        private void DescribeCredits(UsageSnapshot snapshot, bool team)
        {
            switch (snapshot.RateLimitReachedType)
            {
                case "workspace_member_credits_depleted":
                case "workspace_owner_credits_depleted":
                    Credits = "工作空间额度不可用（余额已用尽）";
                    CreditsWarning = true;
                    return;
                case "workspace_member_usage_limit_reached":
                case "workspace_owner_usage_limit_reached":
                    Credits = "工作空间额度不可用（已达用量上限）";
                    CreditsWarning = true;
                    return;
            }

            string label = team ? "工作空间额度" : "额外额度";
            if (snapshot.SpendControlReached == true)
            {
                Credits = label + "不可用（已达消费上限）";
                CreditsWarning = true;
            }
            else if (snapshot.UnlimitedCredits == true) Credits = label + "无限";
            else if (snapshot.HasCredits == false)
            {
                if (team)
                {
                    Credits = label + "不可用";
                    CreditsWarning = true;
                }
            }
            else if (!string.IsNullOrWhiteSpace(snapshot.CreditsBalance))
                Credits = (team ? "工作空间余额 " : "额外额度余额 ") + snapshot.CreditsBalance;
            else if (snapshot.HasCredits == true) Credits = label + "可用";
            else if (team) Credits = label + "未返回";
        }

        private void AddWindow(string name, RateWindow window, string hint = null)
        {
            if (window == null) return;
            Windows.Add(new QuotaMetric
            {
                Name = name,
                Hint = hint,
                Amount = window.RemainingPercent + "%",
                Percent = window.RemainingPercent,
                Reset = window.ResetsAt.HasValue
                    ? window.ResetsAt.Value.ToLocalTime().ToString("MM-dd HH:mm") + " 重置" : null
            });
        }

    }

    internal static class AccountPlan
    {
        internal static bool IsUnknown(string value)
        {
            return string.IsNullOrWhiteSpace(value) || string.Equals(value, "unknown", StringComparison.OrdinalIgnoreCase);
        }

        internal static string Describe(string plan, out bool team)
        {
            team = false;
            string value = RateLimitParser.NormalizeDisplayText(plan, 64);
            switch ((value ?? "").ToLowerInvariant())
            {
                case "": case "unknown": return "套餐未知";
                case "free": return "个人版 · Free";
                case "go": return "个人版 · Go";
                case "plus": return "个人版 · Plus";
                case "pro": return "个人版 · Pro";
                case "prolite": return "个人版 · Pro Lite";
                case "promax": return "个人版 · Pro Max";
                case "team": team = true; return "团队版 · Team";
                case "business": team = true; return "团队版 · Business";
                case "self_serve_business_prolite": team = true; return "团队版 · Business Pro Lite";
                case "self_serve_business_usage_based": team = true; return "团队版 · Business 按量";
                case "enterprise": case "ent26": case "enterprise_cbp_automation": case "enterprise_cbp_usage_based":
                    team = true; return "企业版 · Enterprise";
                case "edu": case "edu_plus": case "edu_pro":
                    team = true; return "教育版 · " + value.Replace('_', ' ').ToUpperInvariant();
                default: return value;
            }
        }
    }

    internal sealed class QuotaMetric
    {
        public string Name { get; set; }
        public string Hint { get; set; }
        public string Amount { get; set; }
        public int? Percent { get; set; }
        public string Reset { get; set; }
    }
}
