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
        private const string SwitchHint = "切换前请退出 Codex/ChatGPT 桌面应用和 Codex CLI，切换后重新打开。";
        private AccountProfileService profiles;
        private CancellationTokenSource login;
        private TaskCompletionSource<bool> loginFinished;
        private bool busy;
        private bool refreshPending;
        private bool hasCurrent;
        private bool readFailed;
        private bool disposed;

        public Action<string> SwitchAccount { get; set; }
        public bool IsInteracting { get; private set; }
        public double PreferredHeight { get { return 325; } }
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
            if (busy) { refreshPending = true; return; }
            Run(null, null, null);
        }

        private void Save_Click(object sender, RoutedEventArgs args)
        {
            Run(() => Profiles.SaveCurrent(), "正在保存当前账号…", "当前账号已保存。");
        }

        private void Login_Click(object sender, RoutedEventArgs args)
        {
            if (disposed || busy) return;
            login = new CancellationTokenSource();
            CancellationToken token = login.Token;
            loginFinished = new TaskCompletionSource<bool>();
            Run(delegate
            {
                try { Profiles.Login(token); }
                finally { loginFinished.SetResult(true); }
            }, "请在浏览器中完成 Codex 登录。", "登录凭据已保存，可从列表切换账号。");
        }

        private void Cancel_Click(object sender, RoutedEventArgs args)
        {
            if (login == null) return;
            CancelButton.IsEnabled = false;
            SetStatus("正在取消登录…", false);
            login.Cancel();
        }

        private void Switch_Click(object sender, RoutedEventArgs args)
        {
            AccountRow row = (AccountRow)((Button)sender).DataContext;
            SwitchTo(row.Id, "正在切换至 " + row.Name + "…");
        }

        private void Reapply_Click(object sender, RoutedEventArgs args)
        {
            SwitchTo(ReapplyButton.Tag as string, "正在重新应用当前登录…");
        }

        private void SwitchTo(string id, string progress)
        {
            Action<string> switchAccount = SwitchAccount;
            if (switchAccount == null || id == null) return;
            Run(() => switchAccount(id), progress, "登录凭据已更新，请重新打开 Codex。");
        }

        // Perform DPAPI/file access and interactive login away from the WPF dispatcher.
        private void Run(Action operation, string progress, string success)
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
                if (login != null) { login.Dispose(); login = null; loginFinished = null; }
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
                    SetStatus(canceled ? "已取消登录。" : error is InvalidOperationException
                        ? error.Message : "无法访问账号凭据，请确认当前 Windows 用户有相应权限后重试。", !canceled);
                }
                else if (operation == null)
                {
                    Render((IList<AccountProfileInfo>)args.Result);
                    if (readFailed) SetStatus(SwitchHint, false);
                    readFailed = false;
                }
                else SetStatus(success, false);
                UpdateButtons();
                bool reread = refreshPending || operation != null;
                refreshPending = false;
                if (reread) RefreshAccounts();
            };
            worker.RunWorkerAsync();
        }

        private void UpdateButtons()
        {
            SaveButton.IsEnabled = !busy && hasCurrent;
            ReapplyButton.IsEnabled = !busy && SwitchAccount != null;
            LoginButton.IsEnabled = !busy;
            LoginButton.Visibility = login == null ? Visibility.Visible : Visibility.Collapsed;
            CancelButton.Visibility = login == null ? Visibility.Collapsed : Visibility.Visible;
            CancelButton.IsEnabled = login != null && !login.IsCancellationRequested;
            AccountList.IsEnabled = !busy && SwitchAccount != null;
        }

        private void SetStatus(string message, bool error)
        {
            StatusText.Text = message;
            StatusText.SetResourceReference(TextBlock.ForegroundProperty, error ? "WarningBrush" : "SecondaryTextBrush");
        }

        private void Render(IList<AccountProfileInfo> accounts)
        {
            AccountProfileInfo current = accounts.FirstOrDefault(account => account.IsActive);
            hasCurrent = current != null;
            CurrentName.Text = hasCurrent ? AccountName(current) :
                Profiles.LiveLoginDamaged ? "登录文件异常，切换前将加密备份" : "尚未登录";
            CurrentDetail.Text = hasCurrent ? Describe(current) +
                (current.ProfileUnavailable ? " · 存档不可用" : "") : "";
            CurrentDetail.Visibility = hasCurrent ? Visibility.Visible : Visibility.Collapsed;
            SaveButton.Content = hasCurrent && current.ProfileUnavailable ? "修复存档" :
                hasCurrent && current.IsSaved ? "更新存档" : "保存当前";
            ReapplyButton.Tag = hasCurrent && current.IsSaved ? current.Id : null;
            ReapplyButton.Visibility = ReapplyButton.Tag == null ? Visibility.Collapsed : Visibility.Visible;

            var rows = accounts.Where(account => (account.IsSaved || account.ProfileUnavailable) && !account.IsActive)
                .Select(account => new AccountRow(account)).ToList();
            var previous = AccountList.ItemsSource as List<AccountRow>;
            // Preserve keyboard focus and scroll position when an automatic refresh finds no changes.
            if (previous == null || previous.Count != rows.Count || !previous.Zip(rows, (a, b) =>
                a.Id == b.Id && a.Name == b.Name && a.Detail == b.Detail && a.ActionText == b.ActionText).All(equal => equal))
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
            if (login != null)
            {
                login.Cancel();
                // Let the login worker terminate its child and remove its temporary credentials
                // before WPF shuts down the process. Worker cleanup never waits on the dispatcher.
                loginFinished.Task.Wait(TimeSpan.FromSeconds(5));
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

            public AccountRow(AccountProfileInfo account)
            {
                Id = account.Id;
                Name = AccountName(account);
                Detail = Describe(account);
                CanSwitch = account.IsSaved;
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
