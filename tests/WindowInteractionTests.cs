using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using CodexUsageMonitor;

internal static class WindowInteractionTests
{
    private static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static int checks;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "app-server") return ConfigReadStub.Run();
        MainWindow window = null;
        string fixture = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "window-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(fixture);
            Environment.SetEnvironmentVariable("CODEX_HOME", fixture);
            Environment.SetEnvironmentVariable("CODEX_USAGE_MONITOR_CODEX_EXE", Assembly.GetExecutingAssembly().Location);
            // Load production DPI switches and styles without running OnStartup,
            // which would signal an installed monitor or launch a second window.
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(App).TypeHandle);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            foreach (string resource in new[] { "Themes/Cyberpunk", "ApplicationResources" })
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("/CodexUsageMonitor;component/" + resource + ".xaml", UriKind.Relative)
                });
            window = new MainWindow();
            ((ChatPanel)window.FindName("ChatView")).Configure(fixture);
            // Keep persistence inside the test output, including cleanup on failure.
            object store = Field(window, "settingsStore").GetValue(window);
            store.GetType().GetField("settingsPath", PrivateInstance).SetValue(store,
                Path.Combine(fixture, "settings.json"));

            ((Button)window.FindName("QuotaTab")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            CheckStartupPresentation(fixture, "Bottom", true, true, false, "Bottom");
            CheckStartupPresentation(fixture, null, true, true, false, "Right");
            CheckStartupPresentation(fixture, "Left", false, true, false, null);
            CheckStartupPresentation(fixture, "Right", true, true, true, null);
            CheckStartupPresentation(fixture, "Right", true, false, false, null);
            CheckCompactGeometry(window);
            CheckThemesAndChrome(window);
            CheckAccountManagement(window, fixture);
            CheckQuotaReset(window);
            CheckCaptureCleanup(window);
            CheckCardOrder((ChatPanel)window.FindName("ChatView"));
            CheckCardScrolling(window);
            CheckDockActions(window);
            CheckMonitorDpi(window);
            // Opening About again explicitly activates its HWND. Keep that
            // interaction separate from the non-activating startup scenarios.
            CheckAboutFromTray(window, fixture);
            Console.WriteLine("PASS " + checks + " window regression checks");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            if (window != null) window.PrepareForExit();
            if (Directory.Exists(fixture)) Directory.Delete(fixture, true);
        }
    }

    private sealed class OfflineUpdates : System.Net.IWebRequestCreate
    {
        public int Requests;

        public System.Net.WebRequest Create(Uri uri)
        {
            Interlocked.Increment(ref Requests);
            throw new System.Net.WebException("Offline fixture");
        }
    }

    private static void CheckAboutFromTray(MainWindow window, string fixture)
    {
        var offline = new OfflineUpdates();
        Require(System.Net.WebRequest.RegisterPrefix("https://api.github.com/", offline), "Cannot isolate update requests");
        var tray = (Forms.NotifyIcon)Field(window, "trayIcon").GetValue(window);
        var items = tray.ContextMenuStrip.Items;
        var about = items[items.Count - 2];
        Require(about.Text == "关于" && items[items.Count - 1].Text == "退出", "About directly above Exit");
        foreach (Forms.ToolStripItem item in items)
            Require(!item.Text.Contains("更新") && !item.Text.Contains("升级"), "Unexpected tray update action");

        var assembly = typeof(MainWindow).Assembly;
        var aboutType = assembly.GetType("CodexUsageMonitor.AboutWindow", true);
        var style = new Style(aboutType);
        style.Setters.Add(new Setter(Window.ShowActivatedProperty, false));
        style.Setters.Add(new Setter(Window.ShowInTaskbarProperty, false));
        style.Setters.Add(new Setter(UIElement.OpacityProperty, 0.0));
        Application.Current.Resources.Add(aboutType, style);
        try
        {
            about.PerformClick();
            Pump();
            var dialog = (Window)Field(window, "aboutWindow").GetValue(window);
            Require(dialog != null && dialog.IsVisible && !window.IsVisible, "About must work with the monitor hidden");
            string version = "v" + assembly.GetName().Version.ToString(3);
            Require(((TextBlock)dialog.FindName("VersionText")).Text == version &&
                ((TextBlock)window.FindName("VersionText")).Text == version, "About and quota versions differ from the EXE");
            about.PerformClick();
            Pump();
            Require(Field(window, "aboutWindow").GetValue(window) == dialog && offline.Requests == 0,
                "Reopening About duplicated the dialog or started an update check");
            Button update = (Button)dialog.FindName("UpdateButton");
            Require(Equals(update.Content, "更新升级"), "Manual update button is missing");
            RaiseClick(update);
            PumpUntil(() => update.IsEnabled);
            Require(offline.Requests == 1 && ((TextBlock)dialog.FindName("UpdateStatus")).Visibility == Visibility.Visible,
                "An offline manual query should report failure and allow retry");
            dialog.Close();
            Pump();
            Require(Field(window, "aboutWindow").GetValue(window) == null && !window.IsVisible,
                "Closing About changed visibility or left a closed window cached");
            Pass("tray About, version consistency, manual-only update, offline retry and close");
        }
        finally { Application.Current.Resources.Remove(aboutType); }

        // An enabled setting from 2.2.0 must not reset unrelated preferences.
        string path = Path.Combine(fixture, "settings.json");
        File.WriteAllText(path, "{\"CheckUpdates\":true,\"LastUpdateCheckUtcTicks\":123,\"ActiveTab\":\"Accounts\",\"TopMost\":true}");
        object store = Field(window, "settingsStore").GetValue(window);
        object settings = store.GetType().GetMethod("Load").Invoke(store, null);
        Require((string)settings.GetType().GetProperty("ActiveTab").GetValue(settings, null) == "Accounts",
            "Loading legacy update settings reset other preferences");
        store.GetType().GetMethod("Save").Invoke(store, new[] { settings });
        string saved = File.ReadAllText(path);
        Require(!saved.Contains("CheckUpdates") && !saved.Contains("LastUpdateCheckUtcTicks"),
            "Obsolete automatic check settings persisted");
        Pass("legacy settings retain the selected tab and discard automatic checks");
    }

    private static void CheckStartupPresentation(string fixture, string savedEdge, bool snapEnabled,
        bool registered, bool trayOnly, string expectedEdge)
    {
        MainWindow startup = new MainWindow();
        try
        {
            // Exercise a real HWND and the Loaded dispatcher callback without moving
            // the pointer, showing the test window to the user or writing the Run key.
            startup.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 0, TimeSpan.FromMinutes(1)));
            object store = Field(startup, "settingsStore").GetValue(startup);
            Field(store, "settingsPath").SetValue(store, Path.Combine(fixture, "startup.settings.json"));
            ((ChatPanel)startup.FindName("ChatView")).Configure(fixture);
            ((Button)startup.FindName("QuotaTab")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            object settings = Field(startup, "settings").GetValue(startup);
            settings.GetType().GetProperty("HasWindowPosition").SetValue(settings, false, null);
            settings.GetType().GetProperty("DockEdge").SetValue(settings, savedEdge, null);
            settings.GetType().GetProperty("DockAnchorRatio").SetValue(settings, (double?)0.64, null);
            settings.GetType().GetProperty("EdgeSnapEnabled").SetValue(settings, (bool?)snapEnabled, null);
            object snapper = Field(startup, "edgeSnapper").GetValue(startup);
            snapper.GetType().GetProperty("Enabled").SetValue(snapper, snapEnabled, null);
            ((Forms.ToolStripMenuItem)Field(startup, "startupMenuItem").GetValue(startup)).Checked = registered;
            startup.GetType().GetMethod("StartInBackground", PrivateInstance).Invoke(startup, new object[] { trayOnly });
            Pump();
            Require(!startup.IsActive, "Background startup stole keyboard focus");
            Require(startup.IsVisible == (expectedEdge != null), "Incorrect startup window visibility");
            Require((bool)snapper.GetType().GetProperty("Enabled").GetValue(snapper, null) == snapEnabled,
                "Startup changed the snapping preference");
            if (expectedEdge != null)
            {
                IntPtr handle = new WindowInteropHelper(startup).Handle;
                Require(handle != IntPtr.Zero && IsWindowVisible(handle) &&
                    (double)startup.GetAnimationBaseValue(UIElement.OpacityProperty) == 1.0,
                    "Startup handle was hidden or transparent after layout");
                Require((bool)Field(startup, "compactMode").GetValue(startup) &&
                    startup.GetType().GetMethod("GetStoredDockEdge", PrivateInstance).Invoke(startup, null).ToString() == expectedEdge,
                    "Incorrect startup dock edge");
                NativeRect rect;
                Require(GetWindowRect(handle, out rect), "Missing native sign-in window bounds");
                var area = Forms.Screen.FromHandle(handle).WorkingArea;
                double margin = 6 * GetDpiForWindow(handle) / 96.0;
                double gap = expectedEdge == "Bottom"
                    ? rect.Bottom - margin - area.Bottom : rect.Right - margin - area.Right;
                Require(Math.Abs(gap) <= 1, "Compact window did not touch the expected work-area edge");
                if (savedEdge != null)
                {
                    double ratio = (double)snapper.GetType().GetMethod("GetDockAnchorRatio").Invoke(snapper, null);
                    Require(Math.Abs(ratio - 0.64) < 0.01, "Startup lost saved along-edge position");
                }
                Grid surface = (Grid)startup.FindName("DragSurface");
                surface.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent });
                surface.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
                Require(((DispatcherTimer)Field(startup, "expandTimer").GetValue(startup)).IsEnabled,
                    "First hover did not arm expansion");
            }
            Pass("startup " + (expectedEdge ?? "tray") + ", registered=" + registered +
                ", snap=" + snapEnabled + ", trayOnly=" + trayOnly);
        }
        finally { startup.PrepareForExit(); }
    }

    private static void CheckCompactGeometry(MainWindow window)
    {
        Type edgeType = window.GetType().Assembly.GetType("CodexUsageMonitor.WindowDockEdge");
        Grid surface = (Grid)window.FindName("WindowSurface");
        Border border = (Border)window.FindName("SurfaceBorder");
        string[] edges = { "Left", "Right", "Top", "Bottom" };
        CornerRadius[] corners =
        {
            new CornerRadius(0, 26, 26, 0), new CornerRadius(26, 0, 0, 26),
            new CornerRadius(0, 0, 26, 26), new CornerRadius(26, 26, 0, 0)
        };
        for (int i = 0; i < edges.Length; i++)
        {
            string edge = edges[i];
            bool horizontal = edge == "Left" || edge == "Right";
            object value = Enum.Parse(edgeType, edge);
            Field(window, "dockedHorizontalEdge").SetValue(window, horizontal ? value : null);
            Field(window, "dockedVerticalEdge").SetValue(window, horizontal ? null : value);
            for (int repeat = 0; repeat < 20; repeat++)
            {
                Call(window, "EnterCompactMode");
                double width = window.Width - surface.Margin.Left - surface.Margin.Right;
                double height = window.Height - surface.Margin.Top - surface.Margin.Bottom;
                Require(width == (horizontal ? 30 : 52) && height == (horizontal ? 52 : 30),
                    "Original semicircle geometry on " + edge);
                Require(border.CornerRadius == corners[i], "Straight edge faces screen edge on " + edge);
                Call(window, "ShowExpandedPanel");
                Require(window.Width == 520 && window.Height == 326, "Expanded quota geometry on " + edge);
            }
            Pass("stable compact/expanded geometry on " + edge);
        }
    }

    private static void CheckThemesAndChrome(MainWindow window)
    {
        Button theme = (Button)window.FindName("ThemeButton");
        Border border = (Border)window.FindName("SurfaceBorder");
        foreach (string tab in new[] { "QuotaTab", "ChatTab", "AccountsTab" })
        {
            ((Button)window.FindName(tab)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            string page = tab.Replace("Tab", "");
            foreach (string candidate in new[] { "Quota", "Chat", "Accounts" })
            {
                FrameworkElement view = (FrameworkElement)window.FindName(candidate == "Quota" ? "QuotaPanel" : candidate + "View");
                Require((view.Visibility == Visibility.Visible) == (candidate == page), "Only selected tab panel is visible");
            }
            Call(window, "SaveSettings");
            object store = Field(window, "settingsStore").GetValue(window);
            object loaded = store.GetType().GetMethod("Load").Invoke(store, null);
            Require((string)loaded.GetType().GetProperty("ActiveTab").GetValue(loaded, null) == page, "Selected tab persisted");
            Color initial = ((SolidColorBrush)border.Background).Color;
            Color previous = initial;
            for (int i = 0; i < 3; i++)
            {
                theme.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Color current = ((SolidColorBrush)border.Background).Color;
                Require(current != previous && current.A == 255, "Theme changes to an opaque surface");
                Require(theme.ToolTip.ToString().Contains("点击切换"), "Theme tooltip refreshes");
                previous = current;
            }
            Require(previous == initial, "Three themes cycle back to the starting theme");
            Require(theme.Parent == ((Button)window.FindName("KeepOpenButton")).Parent,
                "Shared header controls");
            Pass("all three themes through " + tab);
        }
        Grid surface = (Grid)window.FindName("WindowSurface");
        Color before = ((SolidColorBrush)border.Background).Color;
        ((MenuItem)surface.ContextMenu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Require(((SolidColorBrush)border.Background).Color != before, "Compact context menu switches theme");
        Pass("context menu theme switching");
    }

    private static void CheckCaptureCleanup(MainWindow window)
    {
        Grid dragSurface = (Grid)window.FindName("DragSurface");
        Field(window, "dragStart").SetValue(window, new Point(10, 10));
        dragSurface.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0)
        {
            RoutedEvent = Mouse.LostMouseCaptureEvent
        });
        Require(Field(window, "dragStart").GetValue(window) == null, "Capture loss clears pending drag");
        Pass("capture loss cancels pending drag");

        Field(window, "dragStart").SetValue(window, new Point(10, 10));
        dragSurface.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
            RoutedEvent = UIElement.MouseLeftButtonUpEvent
        });
        Require(Field(window, "dragStart").GetValue(window) == null, "Mouse release clears pending drag");
        Pass("mouse release cancels pending drag");
    }

    private static void CheckAccountManagement(MainWindow window, string fixture)
    {
        AccountsPanel panel = (AccountsPanel)window.FindName("AccountsView");
        ItemsControl list = (ItemsControl)panel.FindName("AccountList");
        Type info = typeof(AccountsPanel).Assembly.GetType("CodexUsageMonitor.AccountProfileInfo", true);
        MethodInfo render = panel.GetType().GetMethod("Render", PrivateInstance | BindingFlags.DeclaredOnly);
        render.Invoke(panel, new object[] { Array.CreateInstance(info, 0) });
        Require(((TextBlock)panel.FindName("EmptyState")).Visibility == Visibility.Visible, "Empty account guidance visible");

        Array accounts = Array.CreateInstance(info, 12);
        for (int i = 0; i < accounts.Length; i++)
        {
            object account = Activator.CreateInstance(info, true);
            info.GetProperty("Id").SetValue(account, "test-" + i, null);
            info.GetProperty("ShortId").SetValue(account, i.ToString("x8"), null);
            info.GetProperty("DisplayName").SetValue(account, "Synthetic " + i, null);
            info.GetProperty("MaskedEmail").SetValue(account, "s***@example.test", null);
            if (i == 0) info.GetProperty("ActiveEmail").SetValue(account, "sam@example.test", null);
            info.GetProperty("Kind").SetValue(account, "ChatGPT", null);
            if (i == 1) info.GetProperty("Label").SetValue(account, "Work", null);
            info.GetProperty("Plan").SetValue(account, "plus", null);
            info.GetProperty("IsActive").SetValue(account, i == 0, null);
            info.GetProperty("IsSaved").SetValue(account, i != 11, null);
            info.GetProperty("ProfileUnavailable").SetValue(account, i >= 10, null);
            accounts.SetValue(account, i);
        }
        render.Invoke(panel, new object[] { accounts });
        panel.Measure(new Size(460, panel.PreferredHeight));
        panel.Arrange(new Rect(0, 0, 460, panel.PreferredHeight));
        panel.UpdateLayout();
        Require(((TextBlock)panel.FindName("CurrentName")).Text == "sam@example.test", "The active account shows its full email");
        Type quotaType = typeof(MainWindow).Assembly.GetType("CodexUsageMonitor.UsageSnapshot", true);
        object quota = Activator.CreateInstance(quotaType, true);
        quotaType.GetProperty("ProfileId").SetValue(quota, "test-0", null);
        quotaType.GetProperty("UnlimitedCredits").SetValue(quota, true, null);
        var publish = panel.GetType().GetMethod("SetCurrentQuota", PrivateInstance);
        publish.Invoke(panel, new object[] { quota });
        var currentQuota = (TextBlock)panel.FindName("CurrentQuota");
        Require(currentQuota.Text.Contains("无限"), "The active account shows live quota");
        quotaType.GetProperty("ProfileId").SetValue(quota, "test-1", null);
        publish.Invoke(panel, new object[] { quota });
        Require(!currentQuota.Text.Contains("无限"), "A different account's reading cannot appear in the active card");
        publish.Invoke(panel, new object[] { null });
        Pass("account page quota verified against active identity");
        Require(list.Items.Count == 11 && ((ScrollViewer)panel.FindName("AccountScroller")).ScrollableHeight > 0,
            "All other saved accounts remain reachable by scrolling");
        for (int i = 9; i <= 10; i++)
        {
            var entry = (FrameworkElement)list.ItemTemplate.LoadContent();
            entry.DataContext = list.Items[i];
            entry.Measure(new Size(440, panel.PreferredHeight));
            entry.Arrange(new Rect(entry.DesiredSize));
            Pump();
            Button action = FindButton(entry);
            Require(action.IsEnabled == (i == 9) && Equals(action.Content, i == 9 ? "使用备份" : "需登录"),
                "Damaged row action=" + action.Content + ", enabled=" + action.IsEnabled + ", index=" + i);
        }

        object item = list.Items[0];
        Require(((string)item.GetType().GetProperty("Name").GetValue(item, null)).Contains("Work"), "Inactive label shown");
        RaiseClick((Button)panel.FindName("LabelButton"));
        Require(((Border)panel.FindName("Editor")).Visibility == Visibility.Visible &&
            ((Button)panel.FindName("RemoveButton")).Visibility == Visibility.Collapsed,
            "The active label editor cannot delete a live account");
        panel.GetType().GetMethod("Dismiss_Click", PrivateInstance).Invoke(panel, new object[] { null, null });
        Require(((Button)panel.FindName("QuotaButton")).IsEnabled && !panel.IsInteracting, "Quota lookup available after editing");
        Pass("account label editor, active removal guard and quota action");

        // Drive a real row button with a synthetic switch delegate. No active credential file is changed.
        var previous = panel.SwitchAccount;
        string selected = null;
        panel.SwitchAccount = (id, restart) => selected = id;
        try
        {
            Button reapply = (Button)panel.FindName("ReapplyButton");
            Require(reapply.Visibility == Visibility.Visible, "Saved active account can be reapplied from its card");
            RaiseClick(reapply);
            PumpUntil(() => !panel.IsInteracting);
            Require(selected == "test-0", "Reapplying uses the active profile ID");

            var row = (FrameworkElement)list.ItemTemplate.LoadContent();
            row.DataContext = list.Items[0];
            Button button = FindButton(row);
            RaiseClick(button);
            PumpUntil(() => !panel.IsInteracting);
            Require(selected == "test-1", "Switching targets the selected saved identity");
        }
        finally { panel.SwitchAccount = previous; }
        Pass("empty accounts, active account, scrolling and selected-account switch");

        // Fake a pending browser round trip. The isolated account service runs the normal
        // cancellation and cleanup code without contacting Codex or opening a browser.
        using (var waiting = new ManualResetEvent(false))
        {
            string vault = Path.Combine(fixture, "vault");
            Action<string, CancellationToken> login = delegate(string directory, CancellationToken token)
            {
                waiting.Set();
                if (!token.WaitHandle.WaitOne(TimeSpan.FromSeconds(8))) throw new TimeoutException();
                token.ThrowIfCancellationRequested();
            };
            Type service = typeof(AccountsPanel).Assembly.GetType("CodexUsageMonitor.AccountProfileService", true);
            Field(panel, "profiles").SetValue(panel, Activator.CreateInstance(service,
                BindingFlags.Instance | BindingFlags.NonPublic, null,
                new object[] { fixture, vault, (Action)delegate { }, login }, null));
            RaiseClick((Button)panel.FindName("LoginButton"));
            PumpUntil(() => waiting.WaitOne(0));
            Require(panel.IsInteracting && ((Button)panel.FindName("CancelButton")).Visibility == Visibility.Visible,
                "Pending browser login can be cancelled");
            RaiseClick((Button)window.FindName("QuotaTab"));
            RaiseClick((Button)window.FindName("AccountsTab"));
            Require(panel.IsInteracting, "Tab changes preserve pending login");
            RaiseClick((Button)panel.FindName("CancelButton"));
            PumpUntil(() => !panel.IsInteracting);
            Require(((TextBlock)panel.FindName("StatusText")).Text.Contains("已取消"), "Cancellation reported in the account tab");
            Require(Directory.GetDirectories(vault, "login-*", SearchOption.AllDirectories).Length == 0,
                "Cancelled login clears isolated credentials");

            waiting.Reset();
            var closingPanel = new AccountsPanel();
            Field(closingPanel, "profiles").SetValue(closingPanel, Field(panel, "profiles").GetValue(panel));
            RaiseClick((Button)closingPanel.FindName("LoginButton"));
            PumpUntil(() => waiting.WaitOne(0));
            closingPanel.Dispose();
            Require(Directory.GetDirectories(vault, "login-*", SearchOption.AllDirectories).Length == 0,
                "Exiting with a pending login waits for isolated credentials to be cleaned up");
            Pump();
        }
        Pass("pending login survives tab changes and cancels without changing the active account");
    }

    private static Button FindButton(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            Button result = child as Button ?? FindButton(child);
            if (result != null) return result;
        }
        return null;
    }

    private static void RaiseClick(Button button)
    {
        Require(button != null && button.IsEnabled, "Expected an enabled action button");
        Dispatcher.CurrentDispatcher.BeginInvoke(new Action(delegate { button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); }));
        Pump();
    }

    private static void PumpUntil(Func<bool> done)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(8);
        while (!done() && DateTime.UtcNow < deadline) { Pump(); Thread.Sleep(10); }
        Require(done(), "UI worker did not reach the expected state");
    }

    private static void CheckQuotaReset(MainWindow window)
    {
        object service = Field(window, "service").GetValue(window);
        int generation = (int)service.GetType().GetProperty("Generation").GetValue(service, null);
        Type snapshotType = typeof(MainWindow).Assembly.GetType("CodexUsageMonitor.UsageSnapshot", true);
        object snapshot = Activator.CreateInstance(snapshotType, true);
        snapshotType.GetProperty("PlanType").SetValue(snapshot, "old-plan", null);
        snapshotType.GetProperty("ProfileId").SetValue(snapshot, "chatgpt-" + new string('a', 64), null);
        snapshotType.GetProperty("UnlimitedCredits").SetValue(snapshot, true, null);
        snapshotType.GetProperty("FetchedAt").SetValue(snapshot, DateTimeOffset.UtcNow, null);
        Type argsType = typeof(MainWindow).Assembly.GetType("CodexUsageMonitor.UsageSnapshotEventArgs", true);
        object oldArgs = Activator.CreateInstance(argsType, snapshot, generation);
        MethodInfo changed = window.GetType().GetMethod("Service_SnapshotChanged", PrivateInstance);
        changed.Invoke(window, new object[] { service, oldArgs });
        Pump();
        var tray = (Forms.NotifyIcon)Field(window, "trayIcon").GetValue(window);
        Require(((TextBlock)window.FindName("MiniRemainingText")).Text == "∞" && tray.Text.Contains("100%"),
            "Starting account has a visible quota on the mini panel and tray");

        var historyButton = (Button)window.FindName("HistoryButton");
        Require(historyButton.IsEnabled, "History requires a verified account");
        RaiseClick(historyButton);
        var history = (Window)Field(window, "historyWindow").GetValue(window);
        var days = (ItemsControl)history.FindName("Days");
        PumpUntil(() => days.Items.Count == 7);
        Require(((Button)history.FindName("ToggleButton")).Content.ToString() == "开启记录",
            "The account has no history until explicitly enabled");

        changed.Invoke(window, new object[] { service, oldArgs }); // Queued before the identity change.
        ((IDisposable)service.GetType().GetMethod("PauseForAccountSwitch").Invoke(service, null)).Dispose();
        changed.Invoke(window, new object[] { service, oldArgs }); // Arrived late from the old client.
        Pump();
        Require(((TextBlock)window.FindName("RemainingText")).Text == "--%" &&
                ((TextBlock)window.FindName("MiniRemainingText")).Text == "--" &&
                ((ProgressBar)window.FindName("UsageProgress")).Value == 0 &&
                ((TextBlock)window.FindName("PlanText")).Text == string.Empty && !tray.Text.Contains("100%"),
            "New identity clears the expanded, mini and tray quotas and rejects previous-generation updates");
        Pass("identity change clears every quota surface and rejects late results");
        Require(!history.IsVisible && !historyButton.IsEnabled, "Account change closes the old chart");
        Pass("seven-day history is opt-in and closes on account change");

        generation = (int)service.GetType().GetProperty("Generation").GetValue(service, null);
        var bucket = new Dictionary<string, object> { { "planType", "plus" }, { "individualLimit",
            new Dictionary<string, object> { { "remainingPercent", 42 } } } };
        var result = new Dictionary<string, object> { { "rateLimits", bucket } };
        var parser = typeof(MainWindow).Assembly.GetType("CodexUsageMonitor.RateLimitParser").GetMethod("Parse");
        snapshot = parser.Invoke(null, new object[] { result });
        changed.Invoke(window, new object[] { service, Activator.CreateInstance(argsType, snapshot, generation) });
        Pump();
        Require(((TextBlock)window.FindName("RemainingText")).Text == "42%" &&
                ((TextBlock)window.FindName("MiniRemainingText")).Text == "42" && tray.Text.Contains("42%") &&
                ((TextBlock)window.FindName("PrimaryWindowText")).Text.Contains("个人额度"),
            "Personal-only quota appears in the expanded, compact and tray displays");
        bucket.Remove("individualLimit");
        snapshot = parser.Invoke(null, new object[] { result });
        changed.Invoke(window, new object[] { service, Activator.CreateInstance(argsType, snapshot, generation) });
        Pump();
        Require(((TextBlock)window.FindName("RemainingText")).Text == "--%" &&
                ((TextBlock)window.FindName("MiniRemainingText")).Text == "--" && !tray.Text.Contains("42%") &&
                ((TextBlock)window.FindName("PrimaryWindowText")).Text.Contains("暂未提供") &&
                ((TextBlock)window.FindName("PlanText")).Text.Contains("PLUS"),
            "A successful snapshot without windows clears the old percentage and keeps the available plan");
        Pass("personal-only and unavailable windows on all quota surfaces");
    }

    private static void CheckDockActions(MainWindow window)
    {
        new WindowInteropHelper(window).EnsureHandle();
        Grid surface = (Grid)window.FindName("WindowSurface");
        for (int i = 2; i < 6; i++)
        {
            Call(window, "ShowExpandedPanel");
            ((MenuItem)surface.ContextMenu.Items[i]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Require((bool)Field(window, "compactMode").GetValue(window), "Docking immediately collapses the panel");
            Require(window.Width <= 64 && window.Height <= 64, "Docked window uses compact bounds");
        }
        Pass("all four dock actions immediately collapse");

        Field(window, "waitForHoverExit").SetValue(window, true);
        ((Grid)window.FindName("DragSurface")).RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0)
        {
            RoutedEvent = Mouse.MouseLeaveEvent
        });
        Require(!(bool)Field(window, "waitForHoverExit").GetValue(window), "Leaving enables the next hover");
        Pass("fresh hover enabled after pointer exit");
    }

    private static void CheckCardOrder(ChatPanel panel)
    {
        Assembly app = typeof(ChatPanel).Assembly;
        Type itemType = app.GetType("CodexUsageMonitor.RunningSession", true);
        Type sessionType = app.GetType("CodexUsageMonitor.LocalSession", true);
        Type metricsType = app.GetType("CodexUsageMonitor.SessionMetrics", true);
        object metrics = Activator.CreateInstance(metricsType);
        PropertyInfo samples = metricsType.GetProperty("Samples");
        samples.SetValue(metrics, Activator.CreateInstance(samples.PropertyType), null);
        MethodInfo update = typeof(ChatPanel).GetMethod("UpdateCards", PrivateInstance);
        IList cards = (IList)Field(panel, "cards").GetValue(panel);
        object older = null;
        foreach (string[] order in new[] { new[] { "old", "recent", "expired" }, new[] { "new", "recent", "old" } })
        {
            Array rows = Array.CreateInstance(itemType, order.Length);
            for (int index = 0; index < order.Length; index++)
            {
                object session = Activator.CreateInstance(sessionType);
                sessionType.GetProperty("Id").SetValue(session, order[index], null);
                object item = Activator.CreateInstance(itemType);
                itemType.GetProperty("Session").SetValue(item, session, null);
                itemType.GetProperty("Metrics").SetValue(item, metrics, null);
                rows.SetValue(item, index);
            }
            update.Invoke(panel, new object[] { rows });
            Require(cards.Count == order.Length, "Expired session cards survived refresh");
            for (int index = 0; index < order.Length; index++)
                Require((string)cards[index].GetType().GetProperty("Id").GetValue(cards[index], null) == order[index],
                    "Displayed session order differs from the refreshed catalog");
            if (older == null) older = cards[0];
            else Require(ReferenceEquals(older, cards[2]), "A reordered session lost its bound card");
        }
        Pass("session order, removal and card identity across refresh");
    }

    private static void CheckCardScrolling(MainWindow window)
    {
        ((Button)window.FindName("ChatTab")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Call(window, "ShowExpandedPanel");
        bool hasHandle = new WindowInteropHelper(window).Handle != IntPtr.Zero;
        ChatPanel panel = (ChatPanel)window.FindName("ChatView");
        IList cards = (IList)Field(panel, "cards").GetValue(panel);
        Type cardType = typeof(ChatPanel).Assembly.GetType("CodexUsageMonitor.SessionCard");
        ScrollViewer scroller = (ScrollViewer)panel.FindName("CardScroller");
        double previousHeight = 0;
        double fiveCardHeight = 0;
        foreach (int count in new[] { 1, 2, 3, 4, 5, 6, 0, 3 })
        {
            cards.Clear();
            for (int i = 0; i < count; i++)
            {
                object card = Activator.CreateInstance(cardType, true);
                cardType.GetProperty("Title").SetValue(card, "Synthetic session " + i, null);
                cardType.GetProperty("Detail").SetValue(card, "test-model · running", null);
                foreach (string property in new[] { "Speed", "Input", "Cached", "Output", "Reasoning" })
                    cardType.GetProperty(property).SetValue(card, "123.4", null);
                cards.Add(card);
            }
            ((FrameworkElement)panel.FindName("EmptyState")).Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Call(panel, "UpdateContentHeight");
            if (hasHandle)
                ArrangeRoot(window, (Grid)window.FindName("DragSurface"));
            else
            {
                panel.Measure(new Size(490, panel.PreferredHeight));
                panel.Arrange(new Rect(0, 0, 490, panel.PreferredHeight));
                panel.UpdateLayout();
            }
            Require(count > 5 ? scroller.ScrollableHeight > 0.5 : scroller.ScrollableHeight <= 0.5,
                "Scroll threshold failed with " + count + " cards; extent=" + scroller.ExtentHeight +
                ", viewport=" + scroller.ViewportHeight + ", panel=" + panel.ActualHeight + ", preferred=" + panel.PreferredHeight);
            if (count <= 5 && count > 0 && fiveCardHeight == 0)
                Require(panel.PreferredHeight > previousHeight, "Card list did not grow with its content");
            if (count == 5) fiveCardHeight = panel.PreferredHeight;
            if (count == 6) Require(panel.PreferredHeight == fiveCardHeight, "Sixth card enlarged the window");
            previousHeight = panel.PreferredHeight;
        }
        // On a short display, all cards remain reachable even when fewer than five fit.
        if (hasHandle)
        {
            window.Height = 250;
            ArrangeRoot(window, (Grid)window.FindName("DragSurface"));
        }
        else
        {
            panel.Measure(new Size(490, 180));
            panel.Arrange(new Rect(0, 0, 490, 180));
            panel.UpdateLayout();
        }
        Require(scroller.ScrollableHeight > 0.5, "Short displays clipped cards instead of allowing scrolling");
        Call(window, "ShowExpandedPanel");
        Pass("adaptive card height and scrolling after five cards");
    }

    private static void CheckMonitorDpi(MainWindow window)
    {
        IntPtr handle = new WindowInteropHelper(window).EnsureHandle();
        object snapper = Field(window, "edgeSnapper").GetValue(window);
        Type edgeType = window.GetType().Assembly.GetType("CodexUsageMonitor.WindowDockEdge");
        Grid root = (Grid)window.FindName("DragSurface");
        Border border = (Border)window.FindName("SurfaceBorder");
        // Only move our hidden HWND; never capture input or alter the user's window.
        for (int trip = 0; trip < 2; trip++)
        foreach (Forms.Screen screen in Forms.Screen.AllScreens)
        {
            Call(window, "ClearDockEdges");
            var area = screen.WorkingArea;
            SetWindowPos(handle, IntPtr.Zero, area.Left + 100, area.Top + 100, 0, 0, 0x15);
            Pump();
            Matrix transform = HwndSource.FromHwnd(handle).CompositionTarget.TransformToDevice;
            double scale = GetDpiForWindow(handle) / 96.0;
            Require(Math.Abs(transform.M11 - scale) < 0.001 && Math.Abs(transform.M22 - scale) < 0.001,
                "WPF must follow monitor DPI on " + screen.DeviceName + "; native=" + scale + ", WPF=" + transform.M11);
            CheckCardScrolling(window);

            CheckDropOverflow(window, screen, scale);

            foreach (string edge in new[] { "Left", "Right", "Top", "Bottom" })
            {
                bool horizontal = edge == "Left" || edge == "Right";
                object value = Enum.Parse(edgeType, edge);
                Field(window, "dockedHorizontalEdge").SetValue(window, horizontal ? value : null);
                Field(window, "dockedVerticalEdge").SetValue(window, horizontal ? null : value);
                snapper.GetType().GetMethod("ResetDockAnchor").Invoke(snapper, null);
                for (int cycle = 0; cycle < 3; cycle++)
                {
                    Call(window, "EnterCompactMode");
                    Pump();
                    CheckNativeSize(window, handle, scale, horizontal ? 42 : 64, horizontal ? 64 : 42);
                    ArrangeRoot(window, root);
                    Require(Math.Abs(border.ActualWidth - (horizontal ? 30 : 52)) < 1 &&
                        Math.Abs(border.ActualHeight - (horizontal ? 52 : 30)) < 1,
                        "Semicircle stretched on " + screen.DeviceName + " " + edge);
                    NativeRect rect;
                    GetWindowRect(handle, out rect);
                    double gap = edge == "Left" ? rect.Left + 6 * scale - area.Left :
                        edge == "Right" ? rect.Right - 6 * scale - area.Right :
                        edge == "Top" ? rect.Top + 6 * scale - area.Top : rect.Bottom - 6 * scale - area.Bottom;
                    Require(Math.Abs(gap) <= 1, "Visible compact edge left the work area");

                    foreach (string tab in new[] { "QuotaTab", "ChatTab", "AccountsTab" })
                    {
                        ((Button)window.FindName(tab)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Call(window, "ShowExpandedPanel");
                        Pump();
                        double available = (double)snapper.GetType().GetMethod("GetAvailableHeight").Invoke(snapper, null);
                        Thickness surfaceMargin = ((Grid)window.FindName("WindowSurface")).Margin;
                        double chromeHeight = ((Grid)window.FindName("FullPanel")).RowDefinitions[0].Height.Value +
                            surfaceMargin.Top + surfaceMargin.Bottom + border.BorderThickness.Top + border.BorderThickness.Bottom;
                        double preferred = tab == "AccountsTab" ? ((AccountsPanel)window.FindName("AccountsView")).PreferredHeight :
                            ((ChatPanel)window.FindName("ChatView")).PreferredHeight;
                        double height = tab == "QuotaTab" ? 326 : Math.Min(preferred + chromeHeight, available);
                        CheckNativeSize(window, handle, scale, 520, height);
                        ArrangeRoot(window, root);
                        Require(Math.Abs(border.ActualWidth - 492) <= 1, "Tabs must have equal visible width");
                        Require(root.ActualWidth >= border.ActualWidth, "Content exceeded native window");
                    }
                }
            }
            Pass("mixed-DPI round trip " + (trip + 1) + " on " + screen.DeviceName + " at " + (scale * 100) + "%");
        }
        if (Forms.Screen.AllScreens.Length < 2)
            Console.WriteLine("NOTE Only one display is connected; cross-monitor coverage requires a mixed-DPI desktop.");
    }

    private static void CheckDropOverflow(MainWindow window, Forms.Screen screen, double scale)
    {
        object snapper = Field(window, "edgeSnapper").GetValue(window);
        MethodInfo apply = snapper.GetType().GetMethod("ApplySnap", PrivateInstance);
        Type rectType = apply.GetParameters()[0].ParameterType.GetElementType();
        var area = screen.WorkingArea;
        int margin = (int)Math.Round(14 * scale);
        int width = (int)Math.Round(520 * scale);
        int height = (int)Math.Round(326 * scale);
        foreach (string edge in new[] { "Left", "Right", "Top", "Bottom" })
        foreach (int gapDips in new[] { -96, -32, -8, 0, 16, 40 })
        foreach (bool release in new[] { false, true })
        {
            int gap = (int)Math.Round(gapDips * scale);
            int left = area.Left + (area.Width - width) / 2;
            int top = area.Top + (area.Height - height) / 2;
            if (edge == "Left") left = area.Left + gap - margin;
            if (edge == "Right") left = area.Right - gap + margin - width;
            if (edge == "Top") top = area.Top + gap - margin;
            if (edge == "Bottom") top = area.Bottom - gap + margin - height;
            object rect = Activator.CreateInstance(rectType);
            rectType.GetField("Left").SetValue(rect, left);
            rectType.GetField("Right").SetValue(rect, left + width);
            rectType.GetField("Top").SetValue(rect, top);
            rectType.GetField("Bottom").SetValue(rect, top + height);
            // Supply geometry without moving the user's pointer. Live movement
            // must remain non-sticky; release accepts an overshot visible edge.
            object[] arguments = { rect, false, false, release };
            bool snapped = (bool)apply.Invoke(snapper, arguments);
            bool expected = release ? gapDips <= 24 : Math.Abs(gapDips) <= 24;
            Require(snapped == expected, "Drop tolerance failed on " + edge + ", gap=" + gapDips + ", release=" + release);
            object primary = snapper.GetType().GetProperty("PrimaryDockEdge").GetValue(snapper, null);
            if (!expected)
            {
                Require(primary == null, "Dragging inward retained a stale dock edge");
                continue;
            }
            Require(primary != null && primary.ToString() == edge, "Drop picked the wrong edge");
            object target = arguments[0];
            int coordinate = (int)rectType.GetField(edge).GetValue(target);
            int expectedCoordinate = edge == "Left" ? area.Left - margin : edge == "Right" ? area.Right + margin :
                edge == "Top" ? area.Top - margin : area.Bottom + margin;
            Require(coordinate == expectedCoordinate, "Drop did not align the visible surface");
        }
        Pass("release accepts edge overflow while inward movement detaches on " + screen.DeviceName);
    }

    private static void CheckNativeSize(MainWindow window, IntPtr handle, double scale, double width, double height)
    {
        NativeRect rect;
        Require(GetWindowRect(handle, out rect), "Native window bounds unavailable");
        Require(Math.Abs(rect.Right - rect.Left - width * scale) <= 1 &&
            Math.Abs(rect.Bottom - rect.Top - height * scale) <= 1,
            "Native size does not match content: " + (rect.Right - rect.Left) + "x" + (rect.Bottom - rect.Top) +
            ", expected=" + width * scale + "x" + height * scale);
        Require(Math.Abs(window.Width - width) <= 1 / scale && Math.Abs(window.Height - height) <= 1 / scale,
            "DPI transition changed logical window dimensions");
    }

    private static void ArrangeRoot(MainWindow window, Grid root)
    {
        root.Measure(new Size(window.Width, window.Height));
        root.Arrange(new Rect(0, 0, window.Width, window.Height));
        root.UpdateLayout();
    }

    private static void Pump()
    {
        DispatcherFrame frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
            new Action(delegate { frame.Continue = false; }));
        Dispatcher.PushFrame(frame);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr handle, out NativeRect rect);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr handle);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr handle, IntPtr after, int x, int y, int width, int height, uint flags);

    private static FieldInfo Field(object target, string name)
    {
        return target.GetType().GetField(name, PrivateInstance);
    }

    private static void Call(object target, string name)
    {
        target.GetType().GetMethod(name, PrivateInstance).Invoke(target, null);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Pass(string message)
    {
        checks++;
        Console.WriteLine("PASS " + message);
    }
}
