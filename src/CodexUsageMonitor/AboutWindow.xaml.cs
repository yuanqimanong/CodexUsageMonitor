using System;
using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Input;

namespace CodexUsageMonitor
{
    public partial class AboutWindow : Window
    {
        private readonly Func<bool> accountBusy;

        internal AboutWindow(Func<bool> accountBusy)
        {
            InitializeComponent();
            this.accountBusy = accountBusy;
            ProductName.Text = BuildInfo.ProductName;
            VersionText.Text = "v" + BuildInfo.Version;
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs args)
        {
            if (args.Key == Key.Escape) Close();
        }

        private void Update_Click(object sender, RoutedEventArgs args)
        {
            if (!UpdateButton.IsEnabled) return;
            RunUpdateJob("正在查询新版本…", ReleaseUpdater.Check, OfferUpdate,
                "暂时无法核验版本或文件，请检查 GitHub 连接后重试。");
        }

        private void OfferUpdate(ReleaseUpdater release)
        {
            if (release == null)
            {
                ShowStatus("当前没有可用更新。");
                return;
            }
            if (release.MatchesPublishedFile.HasValue)
            {
                ShowStatus(release.MatchesPublishedFile.Value
                    ? "已是最新版本，SHA-256 与 GitHub 发布版一致。"
                    : "版本已是最新，文件与 GitHub 发布版不同。自编译版本可能有差异，已保留当前文件。");
                return;
            }
            if (!ReleaseUpdater.Portable(Assembly.GetExecutingAssembly().Location))
            {
                ShowStatus("发现 v" + release.Version + "，请通过原安装方式升级。");
                return;
            }
            if (accountBusy())
            {
                ShowStatus("请在账号操作完成后再更新。");
                return;
            }
            var answer = MessageBox.Show(this, "从 GitHub Releases 下载 v" + release.Version + "？\n" +
                "校验 SHA-256 和程序集版本后，将在同目录保留旧版 .bak，替换并重启监视器。发布文件可能未签名。",
                BuildInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes || !IsVisible) return;

            RunUpdateJob("正在下载并校验…", release.Download, bytes =>
            {
                if (accountBusy())
                {
                    ShowStatus("账号操作尚未完成，请稍后重试。");
                    return;
                }
                release.Install(bytes);
                ((App)Application.Current).ExitApplication();
            }, "更新未完成，请检查网络、文件校验和目录写入权限。如有需要，可从同目录的 .bak 恢复。");
        }

        private void RunUpdateJob<T>(string progress, Func<T> work, Action<T> complete, string error)
        {
            UpdateButton.IsEnabled = false;
            UpdateButton.Content = progress;
            UpdateStatus.Visibility = Visibility.Collapsed;
            var worker = new BackgroundWorker();
            worker.DoWork += delegate(object sender, DoWorkEventArgs args) { args.Result = work(); };
            worker.RunWorkerCompleted += delegate(object sender, RunWorkerCompletedEventArgs args)
            {
                worker.Dispose();
                // Closing About discards pending checks and downloads before installation.
                if (!IsVisible) return;
                UpdateButton.Content = "更新升级";
                UpdateButton.IsEnabled = true;
                if (args.Error != null) { ShowStatus(error); return; }
                try { complete((T)args.Result); }
                catch (Exception) { ShowStatus(error); }
            };
            worker.RunWorkerAsync();
        }

        private void ShowStatus(string message)
        {
            UpdateStatus.Text = message;
            UpdateStatus.Visibility = Visibility.Visible;
        }
    }
}
