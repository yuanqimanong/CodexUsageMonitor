using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Input;

namespace CodexUsageMonitor
{
    public partial class QuotaHistoryWindow : Window
    {
        private UsageSnapshot current;
        private bool enabled;
        private bool busy;
        private bool refreshPending;
        internal string ProfileId { get { return current.ProfileId; } }

        internal QuotaHistoryWindow(UsageSnapshot snapshot)
        {
            InitializeComponent();
            current = snapshot;
            Loaded += delegate { LoadHistory(HistoryAction.Read); };
        }

        internal void Refresh(UsageSnapshot snapshot)
        {
            if (snapshot == null || snapshot.ProfileId != current.ProfileId) { Close(); return; }
            current = snapshot;
            if (busy) refreshPending = true;
            else LoadHistory(HistoryAction.Read);
        }

        private void OnKey(object sender, KeyEventArgs args)
        {
            if (args.Key == Key.Escape) Close();
        }

        private void Toggle_Click(object sender, RoutedEventArgs args)
        {
            if (busy) return;
            if (enabled && MessageBox.Show(this, "停止记录并删除此账号的额度趋势？删除后无法恢复。",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            LoadHistory(enabled ? HistoryAction.Clear : HistoryAction.Enable);
        }

        private void LoadHistory(HistoryAction action)
        {
            busy = true;
            ToggleButton.IsEnabled = false;
            var snapshot = current;
            var worker = new BackgroundWorker();
            worker.DoWork += (sender, args) => args.Result = new AccountProfileService().History(snapshot, action);
            worker.RunWorkerCompleted += delegate(object sender, RunWorkerCompletedEventArgs args)
            {
                worker.Dispose();
                if (!IsVisible) return;
                busy = false;
                ToggleButton.IsEnabled = true;
                if (args.Error != null)
                {
                    State.Text = "无法访问趋势记录。请稍后重试，或清空此账号的本地记录。";
                    ToggleButton.Content = "清空记录";
                    enabled = true;
                }
                else Render((List<QuotaDay>)args.Result);
                if (refreshPending) { refreshPending = false; LoadHistory(HistoryAction.Read); }
            };
            worker.RunWorkerAsync();
        }

        internal void Render(List<QuotaDay> days)
        {
            enabled = days != null;
            ToggleButton.Content = enabled ? "停用并清空" : "开启记录";
            Subtitle.Text = "当前账号 · " + (enabled ? "本地加密记录" : "尚未开启记录");
            State.Text = enabled ? "悬停查看每天末次读数。仅在此账号使用期间采样。" :
                "开启后仅为此账号在本机加密保存最近七天的额度摘要。";
            days = days ?? new List<QuotaDay>();
            bool usePersonal = current.ForDuration(300) == null && current.PersonalLimit != null;
            ShortHeading.Text = usePersonal ? "个人额度消耗" : "5 小时消耗";
            if (current.ForDuration(300) == null && !usePersonal)
                State.Text += " 本次未返回 5 小时窗口。";
            Func<QuotaDay, WindowUsage> primary = d => usePersonal ? d.Personal : d.Short;
            double scale = Math.Max(100, days.Select(d => Math.Max(primary(d).Observed ?? 0, d.Week.Observed ?? 0))
                .DefaultIfEmpty(0).Max());
            DateTime today = DateTime.Today;
            Days.ItemsSource = Enumerable.Range(0, 7).Select(offset =>
            {
                var date = QuotaDay.DayKey(today.AddDays(-offset));
                var day = days.FirstOrDefault(d => d.Date == date);
                var shortLimit = day == null ? new WindowUsage() : primary(day);
                var weekly = day == null ? new WindowUsage() : day.Week;
                return new
                {
                    Date = offset == 0 ? "今天" : date.Substring(5),
                    ShortText = shortLimit.Observed.HasValue ? shortLimit.Observed.Value.ToString() : "—",
                    ShortRatio = (shortLimit.Observed ?? 0) / scale,
                    ShortTip = Remaining(shortLimit),
                    WeekText = weekly.Observed.HasValue ? weekly.Observed.Value.ToString() : "—",
                    WeekRatio = (weekly.Observed ?? 0) / scale,
                    WeekTip = Remaining(weekly)
                };
            }).ToList();
        }

        private static string Remaining(WindowUsage window)
        {
            return window.Remaining.HasValue ? "末次剩余 " + window.Remaining.Value + "%" : "当天暂无读数";
        }
    }
}
