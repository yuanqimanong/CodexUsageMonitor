using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace CodexUsageMonitor
{
    public partial class AccountsPanel : UserControl, IDisposable
    {
        private const string SwitchHint = "手动切换需先退出 Codex。「切换并重启」会自动关闭并重新打开桌面端。";
        private AccountProfileService profiles;
        private CancellationTokenSource cancellation;
        private TaskCompletionSource<bool> finished;
        private readonly Dictionary<string, Reading> readings = new Dictionary<string, Reading>();
        private AccountProfileInfo active;
        private UsageSnapshot liveQuota;
        private MonitorStatus connection;
        private AccountRow editing;
        private AccountRow restartTarget;
        private Button restartOpener;
        private bool busy;
        private bool refreshPending;
        private bool hasCurrent;
        private bool readFailed;
        private bool disposed;

        public Func<string, bool, string> SwitchAccount { get; set; }
        public Action<string> RefreshLiveQuota { get; set; }
        internal Action<string, string, bool> ShowHistory { get; set; }
        internal Action<string, UsageSnapshot> SavedHistoryChanged { get; set; }
        public bool IsInteracting { get; private set; }
        public event EventHandler ContentHeightChanged;
        public double PreferredHeight
        {
            get
            {
                double height = AccountCards.ActualHeight + Toolbar.ActualHeight + StatusText.ActualHeight +
                    ContentLayout.Margin.Top + ContentLayout.Margin.Bottom + StatusText.Margin.Top;
                return Math.Max(restartTarget == null ? 280 : 320, Math.Min(620, Math.Ceiling(height) + 2));
            }
        }
        private AccountProfileService Profiles { get { return profiles ?? (profiles = new AccountProfileService()); } }

        public AccountsPanel()
        {
            InitializeComponent();
            StatusText.Text = SwitchHint;
            AccountCards.SizeChanged += ContentSizeChanged;
            StatusText.SizeChanged += ContentSizeChanged;
            IsVisibleChanged += delegate
            {
                if (!IsVisible && restartTarget != null) CloseRestartPrompt();
                if (!IsVisible || disposed) return;
                RenderCurrentQuota();
                RefreshAccounts();
            };
        }

        private void ContentSizeChanged(object sender, SizeChangedEventArgs args)
        {
            if (!args.HeightChanged || ContentHeightChanged == null) return;
            // Let the scroll viewer and both auto-sized rows finish layout before
            // resizing a docked window. The new viewport can change line wrapping.
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (!disposed && ContentHeightChanged != null) ContentHeightChanged(this, EventArgs.Empty);
            }));
        }

        public void RefreshAccounts()
        {
            if (disposed || !IsVisible) return;
            if (busy || editing != null || restartTarget != null) { refreshPending = true; return; }
            Run(null, null, null);
        }

        internal void SetCurrentQuota(UsageSnapshot snapshot)
        {
            liveQuota = snapshot;
            if (snapshot == null) connection = null;
            if (Visibility == Visibility.Visible) RenderCurrentQuota();
        }

        internal void SetConnection(MonitorStatus status)
        {
            if (connection != null && status != null && connection.ProfileId == status.ProfileId &&
                connection.IsStale == status.IsStale && connection.IsConnected == status.IsConnected &&
                connection.Message == status.Message && connection.LoginRequired == status.LoginRequired) return;
            connection = status;
            if (Visibility == Visibility.Visible) RenderCurrentQuota();
        }

        internal void ReportHistoryFailure(string id)
        {
            if (!disposed && active != null && active.Id == id)
                SetStatus("当前账号额度已读取，七天趋势保存失败。", true);
        }

        private void RenderCurrentQuota()
        {
            if (active == null)
            {
                CurrentQuota.Content = null;
                CurrentPlan.Visibility = Visibility.Collapsed;
                return;
            }
            var status = connection != null && connection.ProfileId == active.Id ? connection : null;
            bool api = active.Kind == "API key";
            var snapshot = !api && liveQuota != null && liveQuota.ProfileId == active.Id ? liveQuota : null;
            string message = api ? "无订阅额度" : status != null && !status.IsConnected
                ? status.Message : "正在读取额度…";
            var quota = new AccountQuota(active.Plan, snapshot, message, status != null && status.IsStale);
            CurrentPlan.Text = quota.Plan;
            CurrentPlan.Visibility = Visibility.Visible;
            CurrentQuota.Content = quota;
        }

        private void Quota_Click(object sender, RoutedEventArgs args)
        {
            if (RefreshLiveQuota != null) RefreshLiveQuota(active != null && active.Kind == "ChatGPT" ? active.Id : null);
            var ids = AccountList.Items.Cast<AccountRow>().Where(row => row.CanQuery).Select(row => row.Id).ToList();
            if (ids.Count == 0) { SetStatus("已请求刷新当前账号额度。", false); return; }
            RunCancellable(delegate(CancellationToken token)
            {
                foreach (string id in ids)
                {
                    token.ThrowIfCancellationRequested();
                    var result = new Reading();
                    try { result.Snapshot = Profiles.ReadSavedQuota(id, token, true, out result.HistoryFailed); }
                    catch (Exception ex)
                    {
                        token.ThrowIfCancellationRequested();
                        bool invalid;
                        UsageMonitorService.BuildFriendlyError(ex, out invalid);
                        result.Error = invalid ? "需要重新登录" : "查询失败，请重试";
                    }
                    string profile = id;
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (disposed) return;
                        readings[profile] = result;
                        if (result.Snapshot != null && !result.HistoryFailed && SavedHistoryChanged != null)
                            SavedHistoryChanged(profile, result.Snapshot);
                    }));
                }
            }, "正在逐个读取其他账号的额度…", "已检查其他账号的额度，详情见各账号。", "取消刷新");
        }

        private void History_Click(object sender, RoutedEventArgs args)
        {
            if (disposed || busy || editing != null || ShowHistory == null) return;
            if (sender == CurrentHistoryButton)
            {
                if (active != null && active.Kind == "ChatGPT")
                    ShowHistory(active.Id, (active.Label ?? "当前账号") + " · " + active.ShortId, true);
                return;
            }
            var row = (AccountRow)((Button)sender).DataContext;
            if (row.CanViewHistory) ShowHistory(row.Id, row.Name + " · " + row.ShortId, false);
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
            if (MessageBox.Show(Window.GetWindow(this), "移除 " + editing.Name + "（" + editing.ShortId +
                "）的本机登录存档、备份、备注、额度趋势和宠物偏好？\n再次添加需要重新登录。Codex 会话和宠物文件会保留。",
                BuildInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            CloseEditor();
            readings.Remove(id);
            Run(() => Profiles.RemoveSaved(id), "正在移除存档…", null, delegate
            {
                if (SavedHistoryChanged != null) SavedHistoryChanged(id, null);
                return "已移除本机账号存档。";
            });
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
            SwitchTo(row.Id, "正在核对目标额度并切换至 " + row.Name + "…");
        }

        private void Restart_Click(object sender, RoutedEventArgs args)
        {
            var row = (AccountRow)((Button)sender).DataContext;
            if (busy || disposed || editing != null || restartTarget != null ||
                SwitchAccount == null || row == null || !row.CanRestart) return;
            restartTarget = row;
            restartOpener = (Button)sender;
            IsInteracting = true;
            RestartTarget.Text = row.Name;
            RestartDetail.Text = row.Quota.Plan + "   ·   标识 " + row.ShortId;
            RestartPrompt.Visibility = Visibility.Visible;
            UpdateButtons();
            if (ContentHeightChanged != null) ContentHeightChanged(this, EventArgs.Empty);
            CancelRestartButton.Focus();
        }

        private void CloseRestartPrompt()
        {
            var opener = restartOpener;
            restartTarget = null;
            restartOpener = null;
            IsInteracting = false;
            RestartPrompt.Visibility = Visibility.Collapsed;
            RestartTarget.Text = RestartDetail.Text = "";
            UpdateButtons();
            if (opener != null && opener.IsVisible) opener.Focus();
            if (ContentHeightChanged != null) ContentHeightChanged(this, EventArgs.Empty);
        }

        private void CancelRestart_Click(object sender, RoutedEventArgs args)
        {
            if (restartTarget == null) return;
            CloseRestartPrompt();
            if (refreshPending) { refreshPending = false; RefreshAccounts(); }
        }

        private void ConfirmRestart_Click(object sender, RoutedEventArgs args)
        {
            if (restartTarget == null || busy || disposed) return;
            string id = restartTarget.Id;
            CloseRestartPrompt();
            SwitchTo(id, "正在核对会话和目标账号，确认安全后将自动退出并重启 Codex…", true);
        }

        private void Panel_PreviewKeyDown(object sender, KeyEventArgs args)
        {
            if (args.Key != Key.Escape) return;
            if (restartTarget != null) CancelRestart_Click(sender, args);
            else if (editing != null) Dismiss_Click(sender, args);
            else return;
            args.Handled = true;
        }

        private void Health_Click(object sender, RoutedEventArgs args)
        {
            string confirmedId = connection != null && connection.IsConnected && liveQuota != null &&
                connection.ProfileId == liveQuota.ProfileId &&
                liveQuota.FetchedAt >= DateTimeOffset.Now.AddMinutes(-2) ? liveQuota.ProfileId : null;
            string rejectedId = connection != null && connection.LoginRequired ? connection.ProfileId : null;
            if (RefreshLiveQuota != null && (confirmedId == null || active == null || confirmedId != active.Id))
                RefreshLiveQuota(null);
            string report = null;
            Run(() => report = Profiles.CheckHealth(confirmedId, rejectedId), "正在检查登录、存档并测试只读沙箱…",
                null, () => report);
        }

        private void Reapply_Click(object sender, RoutedEventArgs args)
        {
            SwitchTo(ReapplyButton.Tag as string, "正在核对登录新旧并应用当前账号存档…");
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
            bool ready = !busy && editing == null && restartTarget == null;
            Toolbar.IsEnabled = AccountScroller.IsEnabled = restartTarget == null;
            SaveButton.IsEnabled = ready && hasCurrent;
            CurrentHistoryButton.IsEnabled = ready && hasCurrent && active.Kind == "ChatGPT";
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
            CurrentDetail.Text = hasCurrent ? (current.Label == null ? "" : current.Label + " · ") + "标识 " + current.ShortId +
                (current.ProfileUnavailable ? " · 存档不可用" : "") : "";
            CurrentDetail.Visibility = hasCurrent ? Visibility.Visible : Visibility.Collapsed;
            CurrentHistoryButton.Visibility = hasCurrent ? Visibility.Visible : Visibility.Collapsed;
            SaveButton.Content = hasCurrent && current.ProfileUnavailable ? "修复存档" :
                hasCurrent && current.IsSaved ? "保存到存档" : "保存登录";
            ReapplyButton.Tag = hasCurrent && current.IsSaved ? current.Id : null;
            ReapplyButton.Visibility = ReapplyButton.Tag == null ? Visibility.Collapsed : Visibility.Visible;
            LabelButton.Visibility = ReapplyButton.Visibility;

            var rows = accounts.Where(account => (account.IsSaved || account.ProfileUnavailable) && !account.IsActive)
                .Select(account =>
                {
                    Reading reading;
                    readings.TryGetValue(account.Id, out reading);
                    return new AccountRow(account, reading);
                }).ToList();
            var previous = AccountList.ItemsSource as List<AccountRow>;
            // Preserve keyboard focus and scroll position when an automatic refresh finds no changes.
            if (previous == null || previous.Count != rows.Count || !previous.Zip(rows, (a, b) =>
                a.Id == b.Id && a.Name == b.Name && a.Detail == b.Detail && a.ActionText == b.ActionText &&
                a.Source == b.Source && a.Quota.Plan == b.Quota.Plan && a.CanQuery == b.CanQuery &&
                a.Label == b.Label).All(equal => equal))
                AccountList.ItemsSource = rows;
            SavedCount.Text = "已保存 " + accounts.Count(account => account.IsSaved) + " 个账号";
            EmptyState.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private static string AccountName(AccountProfileInfo account)
        {
            if (account.IsActive && !string.IsNullOrEmpty(account.ActiveEmail)) return account.ActiveEmail;
            return account.MaskedEmail ?? (string.IsNullOrEmpty(account.ShortId) ? account.DisplayName : account.Kind);
        }

        private sealed class Reading
        {
            public UsageSnapshot Snapshot;
            public string Error;
            public bool HistoryFailed;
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
            public bool CanRestart { get; private set; }
            public string ActionName { get { return ActionText + " " + Name; } }

            public string ShortId { get; private set; }
            public string Label { get; private set; }
            public Reading Source { get; private set; }
            public AccountQuota Quota { get; private set; }
            public bool CanQuery { get; private set; }
            public bool CanViewHistory { get; private set; }

            public AccountRow(AccountProfileInfo account, Reading reading)
            {
                Id = account.Id;
                ShortId = account.ShortId;
                Label = account.Label;
                Name = (Label == null ? "" : Label + " · ") + AccountName(account);
                Detail = "标识 " + account.ShortId;
                CanSwitch = account.IsSaved;
                CanRestart = CanSwitch && !account.ProfileUnavailable;
                CanViewHistory = account.Kind == "ChatGPT";
                CanQuery = CanSwitch && !account.ProfileUnavailable && CanViewHistory;
                Source = CanQuery && reading != null &&
                    (reading.Snapshot == null || reading.Snapshot.ProfileId == Id) ? reading : null;
                string message = !CanQuery ? (account.Kind == "API key" ? "无订阅额度" : "请先修复存档") :
                    Source == null ? "点击「刷新额度」查询" : Source.Error;
                Quota = new AccountQuota(account.Plan, Source == null ? null : Source.Snapshot, message);
                if (Source != null && Source.HistoryFailed) Detail = "趋势保存失败 · " + Detail;
                ActionText = "手动切换（先退出 Codex）";
                if (account.ProfileUnavailable)
                {
                    ActionText = CanSwitch ? "使用备份" : "需登录";
                    Detail += CanSwitch ? " · 主存档不可用" : " · 存档不可用，请重新登录此账号";
                }
            }
        }
    }
}
