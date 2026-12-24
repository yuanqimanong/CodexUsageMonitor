using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace CodexUsageMonitor
{
    internal static class RateLimitParser
    {
        private const int MaxBucketIdLength = 96;
        private const int MaxBucketNameLength = 96;
        private const int MaxPlanTypeLength = 64;
        private const int MaxCreditsBalanceLength = 64;
        private const int MaxRateLimitReachedTypeLength = 64;

        public static UsageSnapshot Parse(IDictionary<string, object> response)
        {
            return ParseForAccount(response, null);
        }

        internal static UsageSnapshot ParseForAccount(IDictionary<string, object> response, string savedPlan)
        {
            if (response == null)
            {
                throw new InvalidOperationException("Codex returned an empty rate-limit response.");
            }

            UsageSnapshot snapshot = new UsageSnapshot();
            snapshot.FetchedAt = DateTimeOffset.Now;
            snapshot.OrdinaryUsageAllowed = JsonValue.GetBoolean(response, "ordinaryUsageAllowed");

            IDictionary<string, object> buckets =
                JsonValue.AsObject(JsonValue.Get(response, "rateLimitsByLimitId"));
            var legacy = JsonValue.AsObject(JsonValue.Get(response, "rateLimits"));
            // Prefer the Codex account view. Other models can have independent
            // credits and restrictions, so don't pick one by alphabetical order.
            var primary = JsonValue.AsObject(JsonValue.Get(buckets, "codex"));
            if (primary == null && legacy == null && buckets != null && buckets.Count == 1)
                primary = JsonValue.AsObject(buckets.First().Value);
            ReadAccountLimits(snapshot, primary, legacy, savedPlan);

            if (buckets != null && buckets.Count > 0)
            {
                foreach (KeyValuePair<string, object> bucket in buckets.OrderBy(entry => entry.Key))
                {
                    ParseBucket(snapshot, bucket.Key, JsonValue.AsObject(bucket.Value));
                }
            }
            else
            {
                ParseBucket(snapshot, "codex", legacy);
            }

            snapshot.Windows.Sort(delegate(RateWindow left, RateWindow right)
            {
                int bucketOrder = string.Compare(
                    left.BucketName,
                    right.BucketName,
                    StringComparison.CurrentCultureIgnoreCase);
                if (bucketOrder != 0)
                {
                    return bucketOrder;
                }

                long leftDuration = left.WindowDurationMinutes ?? long.MaxValue;
                long rightDuration = right.WindowDurationMinutes ?? long.MaxValue;
                return leftDuration.CompareTo(rightDuration);
            });

            return snapshot;
        }

        private static void ReadAccountLimits(UsageSnapshot snapshot,
            IDictionary<string, object> bucket, IDictionary<string, object> fallback, string savedPlan)
        {
            // Resolve the matching account's plan before interpreting a spend
            // cap, so cards, tray and alerts all use the same quota semantics.
            string plan = GetDisplayText(bucket, "planType", MaxPlanTypeLength);
            if (AccountPlan.IsUnknown(plan)) plan = GetDisplayText(fallback, "planType", MaxPlanTypeLength);
            if (AccountPlan.IsUnknown(plan)) plan = NormalizeDisplayText(savedPlan, MaxPlanTypeLength);
            snapshot.PlanType = plan;
            snapshot.RateLimitReachedType = GetDisplayText(bucket, "rateLimitReachedType", MaxRateLimitReachedTypeLength)
                ?? GetDisplayText(fallback, "rateLimitReachedType", MaxRateLimitReachedTypeLength);
            snapshot.SpendControlReached = JsonValue.GetBoolean(bucket, "spendControlReached")
                ?? JsonValue.GetBoolean(fallback, "spendControlReached");
            var credits = OptionalObject(bucket, "credits") ?? OptionalObject(fallback, "credits");
            snapshot.CreditsBalance = GetDisplayText(credits, "balance", MaxCreditsBalanceLength);
            snapshot.HasCredits = JsonValue.GetBoolean(credits, "hasCredits");
            snapshot.UnlimitedCredits = JsonValue.GetBoolean(credits, "unlimited");
            // The member cap belongs to the account, not to unrelated model buckets.
            var limit = OptionalObject(bucket, "individualLimit") ?? OptionalObject(fallback, "individualLimit");
            if (limit != null) ReadSpendingLimit(snapshot, limit);
        }

        private static void ParseBucket(
            UsageSnapshot snapshot,
            string bucketId,
            IDictionary<string, object> bucket)
        {
            if (bucket == null)
            {
                throw new InvalidOperationException("Codex returned an invalid rate-limit snapshot.");
            }

            bucketId = NormalizeDisplayText(bucketId, MaxBucketIdLength);
            if (string.IsNullOrWhiteSpace(bucketId))
            {
                bucketId = "codex";
            }

            string bucketName = GetDisplayText(
                bucket,
                "limitName",
                MaxBucketNameLength);
            if (string.IsNullOrWhiteSpace(bucketName))
            {
                bucketName = bucketId;
            }

            AddWindow(snapshot, bucketId, bucketName, "primary", bucket);
            AddWindow(snapshot, bucketId, bucketName, "secondary", bucket);
        }

        private static void ReadSpendingLimit(UsageSnapshot snapshot, IDictionary<string, object> individualLimit)
        {
            // An unlimited spend cap carries a compatibility percentage of 100.
            if (string.Equals(JsonValue.GetString(individualLimit, "limit"), "unlimited", StringComparison.OrdinalIgnoreCase))
            {
                snapshot.UnlimitedPersonalLimit = true;
                return;
            }
            int? remaining = JsonValue.GetInt32(individualLimit, "remainingPercent");
            if (!remaining.HasValue) throw new InvalidOperationException("Codex returned an invalid spending limit.");
            int clampedRemaining = ClampPercent(remaining.Value);
            snapshot.Windows.Add(new RateWindow
            {
                BucketId = "codex",
                BucketName = "Codex",
                WindowName = snapshot.IsWorkspacePlan ? "成员消费上限" : "消费上限",
                UsedPercent = 100 - clampedRemaining,
                RemainingPercent = clampedRemaining,
                WindowDurationMinutes = null,
                Kind = RateWindowKind.SpendingLimit,
                ResetsAt = JsonValue.FromUnixSeconds(JsonValue.GetInt64(individualLimit, "resetsAt"))
            });
        }

        private static IDictionary<string, object> OptionalObject(IDictionary<string, object> source, string key)
        {
            object raw = JsonValue.Get(source, key);
            IDictionary<string, object> value = JsonValue.AsObject(raw);
            if (raw != null && value == null)
                throw new InvalidOperationException("Codex returned an invalid " + key + " field.");
            return value;
        }

        private static void AddWindow(
            UsageSnapshot snapshot,
            string bucketId,
            string bucketName,
            string key,
            IDictionary<string, object> bucket)
        {
            IDictionary<string, object> window = OptionalObject(bucket, key);
            if (window == null)
            {
                return;
            }

            int? used = JsonValue.GetInt32(window, "usedPercent");
            if (!used.HasValue)
            {
                throw new InvalidOperationException("Codex returned a rate-limit window without a valid percentage.");
            }

            int clampedUsed = ClampPercent(used.Value);
            long? duration = JsonValue.GetInt64(window, "windowDurationMins");

            snapshot.Windows.Add(new RateWindow
            {
                BucketId = bucketId,
                BucketName = bucketName,
                WindowName = BuildWindowName(duration, key),
                UsedPercent = clampedUsed,
                RemainingPercent = 100 - clampedUsed,
                WindowDurationMinutes = duration,
                Kind = RateWindowKind.RateLimit,
                ResetsAt = JsonValue.FromUnixSeconds(
                    JsonValue.GetInt64(window, "resetsAt"))
            });
        }

        private static int ClampPercent(int value)
        {
            return Math.Max(0, Math.Min(100, value));
        }

        private static string GetDisplayText(
            IDictionary<string, object> value,
            string key,
            int maxLength)
        {
            return NormalizeDisplayText(
                JsonValue.GetString(value, key),
                maxLength);
        }

        internal static string NormalizeDisplayText(string value, int maxLength)
        {
            if (string.IsNullOrEmpty(value) || maxLength <= 0)
            {
                return null;
            }

            StringBuilder normalized = new StringBuilder(
                Math.Min(value.Length, maxLength));
            bool pendingSpace = false;
            bool truncated = false;

            for (int index = 0; index < value.Length; index++)
            {
                char current = value[index];
                if (char.IsWhiteSpace(current) || char.IsControl(current))
                {
                    pendingSpace = normalized.Length > 0;
                    continue;
                }

                UnicodeCategory category = char.GetUnicodeCategory(current);
                if (category == UnicodeCategory.Format)
                {
                    continue;
                }

                int characterLength = 1;
                if (char.IsHighSurrogate(current))
                {
                    if (index + 1 >= value.Length ||
                        !char.IsLowSurrogate(value[index + 1]))
                    {
                        continue;
                    }

                    characterLength = 2;
                }
                else if (char.IsLowSurrogate(current))
                {
                    continue;
                }

                int requiredLength = characterLength + (pendingSpace ? 1 : 0);
                if (normalized.Length + requiredLength > maxLength)
                {
                    truncated = true;
                    break;
                }

                if (pendingSpace)
                {
                    normalized.Append(' ');
                    pendingSpace = false;
                }

                normalized.Append(current);
                if (characterLength == 2)
                {
                    normalized.Append(value[++index]);
                }
            }

            if (normalized.Length == 0)
            {
                return null;
            }

            if (truncated)
            {
                int contentLength = Math.Max(0, maxLength - 1);
                if (normalized.Length > contentLength)
                {
                    normalized.Length = contentLength;
                    if (normalized.Length > 0 &&
                        char.IsHighSurrogate(normalized[normalized.Length - 1]))
                    {
                        normalized.Length--;
                    }
                }

                while (normalized.Length > 0 &&
                    char.IsWhiteSpace(normalized[normalized.Length - 1]))
                {
                    normalized.Length--;
                }

                normalized.Append('…');
            }

            return normalized.ToString();
        }

        private static string BuildWindowName(long? minutes, string fallbackKey)
        {
            if (!minutes.HasValue || minutes.Value <= 0)
            {
                return fallbackKey == "primary" ? "主要窗口" : "次要窗口";
            }

            long value = minutes.Value;
            if (value % 10080 == 0)
            {
                return string.Format(
                    CultureInfo.CurrentCulture,
                    "{0} 周窗口",
                    value / 10080);
            }

            if (value % 1440 == 0)
            {
                return string.Format(
                    CultureInfo.CurrentCulture,
                    "{0} 天窗口",
                    value / 1440);
            }

            if (value % 60 == 0)
            {
                return string.Format(
                    CultureInfo.CurrentCulture,
                    "{0} 小时窗口",
                    value / 60);
            }

            return string.Format(
                CultureInfo.CurrentCulture,
                "{0} 分钟窗口",
                value);
        }
    }
}
