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
        internal string ProfileId { get; private set; }
        internal bool IsLive { get; private set; }

        internal QuotaHistoryWindow(string id, string caption, bool live, UsageSnapshot snapshot)
        {
            InitializeComponent();
            ProfileId = id;
            IsLive = live;
            Subtitle.Text = caption;
            current = snapshot;
            Loaded += delegate { LoadHistory(HistoryAction.Read); };
        }

        internal void Refresh(UsageSnapshot snapshot)
        {
            if (snapshot == null || snapshot.ProfileId != ProfileId) return;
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
            // Reading a saved chart must work after a restart, with no online
            // request. Its samples only come from verified manual refreshes.
            var snapshot = IsLive && action == HistoryAction.Enable ? current : null;
            var worker = new BackgroundWorker();
            worker.DoWork += (sender, args) => args.Result = new AccountProfileService().History(ProfileId, action, snapshot);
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
            State.Text = !enabled ? "暂无记录。可为此账号开启本地加密记录。" :
                IsLive ? "此账号的实时额度读数会在本机加密保存。" :
                "点击账号页的「刷新额度」即可更新此账号的记录，无需切换登录。";
            days = days ?? new List<QuotaDay>();
            var columns = new List<Func<QuotaDay, WindowUsage>>();
            var names = new List<string>();
            Action<string, Func<QuotaDay, WindowUsage>, bool> add = (name, select, present) =>
            {
                if (!present && !days.Any(day => select(day).Remaining.HasValue || select(day).Observed.HasValue)) return;
                names.Add(name);
                columns.Add(select);
            };
            add("5 小时", d => d.Short, current != null && current.ForDuration(300) != null);
            add("每周", d => d.Week, current != null && current.ForDuration(10080) != null);
            add("个人限额", d => d.Personal, current != null && current.PersonalLimit != null);
            if (columns.Count == 0)
            {
                add("5 小时", d => d.Short, true);
                add("每周", d => d.Week, true);
            }
            ColumnHeaders.ItemsSource = names;
            double scale = Math.Max(100, days.SelectMany(day => columns.Select(get => get(day).Observed ?? 0))
                .DefaultIfEmpty(0).Max());
            DateTime today = DateTime.Today;
            Days.ItemsSource = Enumerable.Range(0, 7).Select(offset =>
            {
                var date = QuotaDay.DayKey(today.AddDays(-offset));
                var day = days.FirstOrDefault(d => d.Date == date);
                return new
                {
                    Date = offset == 0 ? "今天" : date.Substring(5),
                    Time = day == null ? "" : new DateTime(day.At, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm"),
                    Metrics = columns.Select(get =>
                    {
                        var window = day == null ? new WindowUsage() : get(day);
                        return new
                        {
                            Used = window.Observed.HasValue ? "消耗 " + window.Observed.Value : "消耗 —",
                            Left = window.Remaining.HasValue ? "余 " + window.Remaining.Value + "%" : "余 —",
                            Ratio = (window.Observed ?? 0) / scale
                        };
                    }).ToList()
                };
            }).ToList();
        }
    }
}
