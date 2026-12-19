using System;
using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace CodexUsageMonitor
{
    public partial class MainWindow
    {
        private readonly DispatcherTimer updateTimer = new DispatcherTimer();
        private readonly Forms.ToolStripMenuItem checkUpdate = new Forms.ToolStripMenuItem("检查更新…");

        private void AddUpdateMenu(Forms.ContextMenuStrip menu)
        {
            var automatic = new Forms.ToolStripMenuItem("每天自动检查更新")
                { CheckOnClick = true, Checked = settings.CheckUpdates };
            automatic.Click += delegate
            {
                settings.CheckUpdates = automatic.Checked;
                SaveSettings();
                if (automatic.Checked) CheckUpdateIfDue();
            };
            checkUpdate.Click += delegate { QueryUpdate(true); };
            menu.Items.Add(checkUpdate);
            menu.Items.Add(automatic);
            updateTimer.Interval = TimeSpan.FromHours(1);
            updateTimer.Tick += delegate { CheckUpdateIfDue(); };
            if (Application.Current is App)
            {
                updateTimer.Start();
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(CheckUpdateIfDue));
            }
        }

        private void CheckUpdateIfDue()
        {
            long elapsed = DateTime.UtcNow.Ticks - settings.LastUpdateCheckUtcTicks;
            if (settings.CheckUpdates && (elapsed < 0 || elapsed >= TimeSpan.FromDays(1).Ticks))
                QueryUpdate(false);
        }

        private void QueryUpdate(bool manual)
        {
            if (exiting || !checkUpdate.Enabled) return;
            settings.LastUpdateCheckUtcTicks = DateTime.UtcNow.Ticks;
            SaveSettings();
            RunUpdateJob("正在检查更新…", manual, () => ReleaseUpdater.Check(), value =>
            {
                if (!manual && !settings.CheckUpdates) return;
                var release = (ReleaseUpdater)value;
                if (release == null)
                {
                    if (manual) MessageBox.Show("当前版本 v" + BuildInfo.Version + " 已是最新版本。", BuildInfo.ProductName);
                    return;
                }
                if (!manual)
                {
                    checkUpdate.Text = "发现 v" + release.Version + " · 查看更新…";
                    trayIcon.ShowBalloonTip(6000, BuildInfo.ProductName,
                        "发现 v" + release.Version + "，请从托盘菜单查看更新。", Forms.ToolTipIcon.Info);
                    return;
                }
                if (!ReleaseUpdater.Portable(Assembly.GetExecutingAssembly().Location))
                {
                    MessageBox.Show("发现 v" + release.Version + "。当前路径不适用原位更新，请通过原安装方式升级。", BuildInfo.ProductName);
                    return;
                }
                if (MessageBox.Show("从项目 GitHub Releases 下载 v" + release.Version + "？\n" +
                    "校验 SHA-256 和程序集版本后，将在同目录保留旧版 .bak，替换并重启监视器。此项目的发布文件可能未签名。",
                    BuildInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
                    RunUpdateJob("正在下载并校验…", true, () => release.Download(), bytes =>
                    {
                        if (AccountsView.IsInteracting)
                        {
                            MessageBox.Show("账号操作尚未完成，请稍后重新检查更新。", BuildInfo.ProductName);
                            return;
                        }
                        release.Install((byte[])bytes);
                        ((App)Application.Current).ExitApplication();
                    });
            });
        }

        private void RunUpdateJob(string progress, bool manual, Func<object> work, Action<object> complete)
        {
            checkUpdate.Enabled = false;
            checkUpdate.Text = progress;
            var worker = new BackgroundWorker();
            worker.DoWork += delegate(object sender, DoWorkEventArgs e) { e.Result = work(); };
            worker.RunWorkerCompleted += delegate(object sender, RunWorkerCompletedEventArgs e)
            {
                worker.Dispose();
                if (exiting) return;
                checkUpdate.Text = "检查更新…";
                checkUpdate.Enabled = true;
                try
                {
                    if (e.Error != null) throw new InvalidOperationException();
                    complete(e.Result);
                }
                catch (Exception)
                {
                    if (manual) MessageBox.Show("更新未完成。请检查 GitHub 连接、文件校验和目录写入权限。如有需要，请从同目录的 .bak 恢复。",
                        BuildInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
            worker.RunWorkerAsync();
        }
    }
}
