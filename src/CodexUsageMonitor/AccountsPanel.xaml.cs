using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace CodexUsageMonitor
{
    public partial class AccountsPanel : UserControl, IDisposable
    {
        private const string SwitchHint = "请先结束任务和 CLI。普通切换需退出客户端，也可选「切换并重启」。";
        private AccountProfileService profiles;
        private CancellationTokenSource cancellation;
        private TaskCompletionSource<bool> finished;
        private readonly Dictionary<string, string> readings = new Dictionary<string, string>();
        private AccountProfileInfo active;
        private UsageSnapshot liveQuota;
        private MonitorStatus connection;
        private AccountRow editing;
        private bool busy;
        private bool refreshPending;
        private bool hasCurrent;
        private bool readFailed;
        private bool disposed;

        public Func<string, bool, string> SwitchAccount { get; set; }
        public Action RefreshLiveQuota { get; set; }
        public bool IsInteracting { get; private set; }
        public double PreferredHeight { get { return 370; } }
        private AccountProfileService Profiles { get { return profiles ?? (profiles = new AccountProfileService()); } }

        public AccountsPanel()
        {
            InitializeComponent();
            StatusText.Text = SwitchHint;
            IsVisibleChanged += delegate { if (IsVisible) RefreshAccounts(); };
        }

        public void RefreshAccounts()
        {
            if (disposed || !IsVisible) return;
            if (busy || editing != null) { refreshPending = true; return; }
            Run(null, null, null);
        }

        internal void SetCurrentQuota(UsageSnapshot snapshot)
        {
            liveQuota = snapshot;
            if (snapshot == null) connection = null;
            RenderCurrentQuota();
        }

        internal void SetConnection(MonitorStatus status)
        {
            connection = status;
            RenderCurrentQuota();
        }

        private void RenderCurrentQuota()
        {
            CurrentQuota.Text = active == null ? "" : active.Kind == "API key" ? "无订阅额度" :
                liveQuota != null && liveQuota.ProfileId == active.Id ?
                (connection != null && connection.IsStale ? "上次读数 · " : "") + QuotaText(liveQuota) :
                connection != null && connection.ProfileId == active.Id && !connection.IsConnected ?
                    connection.Message : "正在读取额度…";
        }

        private static string QuotaText(UsageSnapshot quota)
        {
            RateWindow window = quota.MostConstrainedWindow;
            string value = window == null ? (quota.UnlimitedCredits == true ? "无限" : "暂无窗口") :
                "剩余 " + window.RemainingPercent + "%" + (window.ResetsAt.HasValue ?
                    " · " + window.ResetsAt.Value.ToLocalTime().ToString("MM-dd HH:mm") + " 重置" : "");
            return value + " · " + quota.FetchedAt.ToLocalTime().ToString("HH:mm") + " 读取";
        }

        private void Quota_Click(object sender, RoutedEventArgs args)
        {
            if (RefreshLiveQuota != null) RefreshLiveQuota();
            var ids = AccountList.Items.Cast<AccountRow>().Where(row => row.CanQuery).Select(row => row.Id).ToList();
            if (ids.Count == 0) { SetStatus("已请求刷新当前账号额度。", false); return; }
            RunCancellable(delegate(CancellationToken token)
            {
                foreach (string id in ids)
                {
                    token.ThrowIfCancellationRequested();
                    string result;
                    try { result = QuotaText(Profiles.ReadSavedQuota(id, token)); }
                    catch (Exception ex)
                    {
                        token.ThrowIfCancellationRequested();
                        bool invalid;
                        UsageMonitorService.BuildFriendlyError(ex, out invalid);
                        result = invalid ? "需要重新登录" : "查询失败，请重试";
                    }
                    string profile = id;
                    Dispatcher.BeginInvoke(new Action(delegate { if (!disposed) readings[profile] = result; }));
                }
            }, "正在逐个读取其他账号的额度…", "已检查其他账号的额度，详情见各账号。", "取消刷新");
        }

        private void Edit_Click(object sender, RoutedEventArgs args)
        {
            if (busy || disposed) return;
            editing = sender == LabelButton ? new AccountRow(active, null) : (AccountRow)((Button)sender).DataContext;
            IsInteracting = true;
            EditorName.Text = editing.Name + " · " + editing.ShortId;
            LabelText.Text = editing.Label ?? "";
            RemoveButton.Visibility = sender == LabelButton ? Visibility.Collapsed : Visibility.Visible;
            Editor.Visibility = Visibility.Visible;
            UpdateButtons();
            LabelText.Focus();
            LabelText.SelectAll();
        }

        private void CloseEditor()
        {
            editing = null;
            IsInteracting = false;
            Editor.Visibility = Visibility.Collapsed;
            LabelText.Clear();
            UpdateButtons();
        }

        private void Dismiss_Click(object sender, RoutedEventArgs args)
        {
            CloseEditor();
            if (refreshPending) { refreshPending = false; RefreshAccounts(); }
        }

        private void Rename_Click(object sender, RoutedEventArgs args)
        {
            string id = editing.Id, value = LabelText.Text;
            CloseEditor();
            Run(() => Profiles.RenameSaved(id, value), "正在保存备注…", "本机备注已更新。");
        }

        private void Remove_Click(object sender, RoutedEventArgs args)
        {
            string id = editing.Id;
            if (MessageBox.Show("移除 " + editing.Name + "（" + editing.ShortId +
                "）的本机登录存档、备份、备注和宠物偏好？\n再次添加需要重新登录。Codex 会话和宠物文件会保留。",
                BuildInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            CloseEditor();
            readings.Remove(id);
            Run(() => Profiles.RemoveSaved(id), "正在移除存档…", "已移除本机账号存档。");
        }

        private void Save_Click(object sender, RoutedEventArgs args)
        {
            Run(() => Profiles.SaveCurrent(), "正在保存当前账号…", "当前账号已保存。");
        }

        private void Login_Click(object sender, RoutedEventArgs args)
        {
            readings.Clear();
            RunCancellable(token => Profiles.Login(token), "请在浏览器中完成 Codex 登录。", "登录凭据已保存，可从列表切换账号。", "取消登录");
        }

        private void RunCancellable(Action<CancellationToken> action, string progress, string success, string cancel)
        {
            if (disposed || busy || editing != null) return;
            CancelButton.Content = cancel;
            cancellation = new CancellationTokenSource();
            CancellationToken token = cancellation.Token;
            finished = new TaskCompletionSource<bool>();
            Run(delegate
            {
                try { action(token); }
                finally { finished.SetResult(true); }
            }, progress, success);
        }

        private void Cancel_Click(object sender, RoutedEventArgs args)
        {
            if (cancellation == null) return;
            CancelButton.IsEnabled = false;
            SetStatus("正在取消…", false);
            cancellation.Cancel();
        }

        private void Switch_Click(object sender, RoutedEventArgs args)
        {
            AccountRow row = (AccountRow)((Button)sender).DataContext;
            SwitchTo(row.Id, "正在切换至 " + row.Name + "…");
        }

        private void Restart_Click(object sender, RoutedEventArgs args)
        {
            var row = (AccountRow)((Button)sender).DataContext;
            if (busy || disposed || SwitchAccount == null) return;
            IsInteracting = true;
            var answer = MessageBox.Show("将请求关闭 Codex，切换至 " + row.Name + "（" + row.ShortId +
                "）后重新打开。\n请先保存工作并结束任务，未完成的任务可能中断。若客户端仍在运行，将取消切换。\n继续吗？",
                BuildInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            IsInteracting = false;
            if (answer == MessageBoxResult.Yes)
                SwitchTo(row.Id, "正在核对会话、目标额度与沙箱，确认后重启 Codex…", true);
        }

        private void Health_Click(object sender, RoutedEventArgs args)
        {
            string confirmedId = connection != null && connection.IsConnected && liveQuota != null &&
                liveQuota.FetchedAt >= DateTimeOffset.Now.AddMinutes(-2) ? liveQuota.ProfileId : null;
            string rejectedId = connection != null && connection.LoginRequired ? connection.ProfileId : null;
            if (RefreshLiveQuota != null) RefreshLiveQuota();
            string report = null;
            Run(() => report = Profiles.CheckHealth(confirmedId, rejectedId), "正在检查登录、存档并测试只读沙箱…",
                null, () => report);
        }

        private void Reapply_Click(object sender, RoutedEventArgs args)
        {
            SwitchTo(ReapplyButton.Tag as string, "正在重新应用当前登录…");
        }

        private void SwitchTo(string id, string progress, bool restart = false)
        {
            var switchAccount = SwitchAccount;
            if (switchAccount == null || id == null) return;
            string report = null;
            Run(() => report = switchAccount(id, restart), progress, null,
                () => report + (restart ? "。已请求打开 Codex。" : "。请重新打开 Codex。"));
        }

        // Perform DPAPI/file access and interactive login away from the WPF dispatcher.
        private void Run(Action operation, string progress, string success, Func<string> resultMessage = null)
        {
            if (disposed || busy) return;
            busy = true;
            IsInteracting = operation != null;
            if (operation != null)
            {
                readFailed = false;
                SetStatus(progress, false);
            }
            UpdateButtons();
            var worker = new BackgroundWorker();
            worker.DoWork += delegate(object sender, DoWorkEventArgs args)
            {
                if (operation == null) args.Result = Profiles.ListAccounts();
                else operation();
            };
            worker.RunWorkerCompleted += delegate(object sender, RunWorkerCompletedEventArgs args)
            {
                worker.Dispose();
                busy = IsInteracting = false;
                if (cancellation != null) { cancellation.Dispose(); cancellation = null; finished = null; }
                if (disposed) return;
                Exception error = args.Error;
                if (error != null)
                {
                    if (operation == null)
                    {
                        readFailed = true;
                        Render(new AccountProfileInfo[0]);
                        CurrentName.Text = "账号信息暂不可用";
                        EmptyState.Visibility = Visibility.Collapsed;
                    }
                    bool canceled = error is OperationCanceledException;
                    SetStatus(canceled ? "已取消操作。" : error is InvalidOperationException
                        ? error.Message : "无法访问账号凭据，请确认当前 Windows 用户有相应权限后重试。", !canceled);
                }
                else if (operation == null)
                {
                    Render((IList<AccountProfileInfo>)args.Result);
                    if (readFailed) SetStatus(SwitchHint, false);
                    readFailed = false;
                }
                else SetStatus(resultMessage == null ? success : resultMessage(), false);
                UpdateButtons();
                bool reread = refreshPending || operation != null;
                refreshPending = false;
                if (reread) RefreshAccounts();
            };
            worker.RunWorkerAsync();
        }

        private void UpdateButtons()
        {
            bool ready = !busy && editing == null;
            SaveButton.IsEnabled = ready && hasCurrent;
            LabelButton.IsEnabled = ready;
            ReapplyButton.IsEnabled = ready && SwitchAccount != null;
            LoginButton.IsEnabled = ready;
            HealthButton.IsEnabled = ready;
            QuotaButton.IsEnabled = ready && ((active != null && active.Kind == "ChatGPT") ||
                AccountList.Items.Cast<AccountRow>().Any(row => row.CanQuery));
            LoginButton.Visibility = cancellation == null ? Visibility.Visible : Visibility.Collapsed;
            CancelButton.Visibility = cancellation == null ? Visibility.Collapsed : Visibility.Visible;
            CancelButton.IsEnabled = cancellation != null && !cancellation.IsCancellationRequested;
            AccountList.IsEnabled = ready && SwitchAccount != null;
        }

        private void SetStatus(string message, bool error)
        {
            StatusText.Text = message;
            StatusText.SetResourceReference(TextBlock.ForegroundProperty, error ? "WarningBrush" : "SecondaryTextBrush");
        }

        private void Render(IList<AccountProfileInfo> accounts)
        {
            AccountProfileInfo current = accounts.FirstOrDefault(account => account.IsActive);
            active = current;
            if (active != null) readings.Remove(active.Id);
            RenderCurrentQuota();
            hasCurrent = current != null;
            CurrentName.Text = hasCurrent ? AccountName(current) :
                Profiles.LiveLoginDamaged ? "登录文件异常，切换前将加密备份" : "尚未登录";
            CurrentDetail.Text = hasCurrent ? (current.Label == null ? "" : current.Label + " · ") + Describe(current) +
                (current.ProfileUnavailable ? " · 存档不可用" : "") : "";
            CurrentDetail.Visibility = hasCurrent ? Visibility.Visible : Visibility.Collapsed;
            SaveButton.Content = hasCurrent && current.ProfileUnavailable ? "修复存档" :
                hasCurrent && current.IsSaved ? "更新存档" : "保存当前";
            ReapplyButton.Tag = hasCurrent && current.IsSaved ? current.Id : null;
            ReapplyButton.Visibility = ReapplyButton.Tag == null ? Visibility.Collapsed : Visibility.Visible;
            LabelButton.Visibility = ReapplyButton.Visibility;

            var rows = accounts.Where(account => (account.IsSaved || account.ProfileUnavailable) && !account.IsActive)
                .Select(account =>
                {
                    string reading;
                    readings.TryGetValue(account.Id, out reading);
                    return new AccountRow(account, reading);
                }).ToList();
            var previous = AccountList.ItemsSource as List<AccountRow>;
            // Preserve keyboard focus and scroll position when an automatic refresh finds no changes.
            if (previous == null || previous.Count != rows.Count || !previous.Zip(rows, (a, b) =>
                a.Id == b.Id && a.Name == b.Name && a.Detail == b.Detail && a.ActionText == b.ActionText &&
                a.Quota == b.Quota && a.Label == b.Label).All(equal => equal))
                AccountList.ItemsSource = rows;
            SavedCount.Text = "其他账号（" + rows.Count + "）";
            EmptyState.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private static string AccountName(AccountProfileInfo account)
        {
            if (account.IsActive && !string.IsNullOrEmpty(account.ActiveEmail)) return account.ActiveEmail;
            return account.MaskedEmail ?? (string.IsNullOrEmpty(account.ShortId) ? account.DisplayName : account.Kind);
        }

        private static string Describe(AccountProfileInfo account)
        {
            var details = new List<string>();
            if (AccountName(account) != account.Kind) details.Add(account.Kind);
            if (!string.IsNullOrWhiteSpace(account.Plan) && account.Plan != account.Kind) details.Add(account.Plan);
            if (!string.IsNullOrEmpty(account.ShortId)) details.Add("标识 " + account.ShortId);
            return string.Join(" · ", details);
        }

        public void Dispose()
        {
            disposed = true;
            if (cancellation != null)
            {
                cancellation.Cancel();
                // Let the worker terminate its child and remove its temporary credentials
                // before WPF shuts down the process. Worker cleanup never waits on the dispatcher.
                finished.Task.Wait(TimeSpan.FromSeconds(5));
            }
        }

        private sealed class AccountRow
        {
            public string Id { get; private set; }
            public string Name { get; private set; }
            public string Detail { get; private set; }
            public string ActionText { get; private set; }
            public bool CanSwitch { get; private set; }
            public string ActionName { get { return ActionText + " " + Name; } }

            public string ShortId { get; private set; }
            public string Label { get; private set; }
            public string Quota { get; private set; }
            public bool CanQuery { get; private set; }

            public AccountRow(AccountProfileInfo account, string reading)
            {
                Id = account.Id;
                ShortId = account.ShortId;
                Label = account.Label;
                Name = (Label == null ? "" : Label + " · ") + AccountName(account);
                Detail = Describe(account);
                CanSwitch = account.IsSaved;
                CanQuery = CanSwitch && !account.ProfileUnavailable && account.Kind == "ChatGPT";
                Quota = CanQuery ? reading ?? "点击「刷新额度」查询" :
                    account.Kind == "API key" ? "无订阅额度" : "请先修复存档";
                ActionText = "切换";
                if (account.ProfileUnavailable)
                {
                    ActionText = CanSwitch ? "使用备份" : "需登录";
                    Detail += CanSwitch ? " · 主存档不可用" : " · 存档不可用，请重新登录此账号";
                }
            }
        }
    }
}
