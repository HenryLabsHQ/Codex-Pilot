using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace CodexRalphController
{
    internal sealed partial class Controller
    {
        internal const string RestoreEvent = @"Local\CodexPilot_RestoreWindow";
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        readonly DispatcherTimer pulse = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        EventWaitHandle showWindow;
        RegisteredWaitHandle showListener;
        Forms.NotifyIcon tray;
        System.Drawing.Icon icon;
        Forms.ToolStripMenuItem openItem, stopItem, exitItem;
        bool exitRequested, desktopWired, startup, startupConflict, renderingSwitch;
        readonly Dictionary<string, CheckBox> switches = new Dictionary<string, CheckBox>();
        readonly Dictionary<string, string> prior = new Dictionary<string, string>();
        readonly List<string> notices = new List<string>();
        long lastBalloon;
        bool LocalDesktop
        {
            get { return poll && string.Equals(Path.GetFullPath(home), Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"),
                StringComparison.OrdinalIgnoreCase); }
        }
        string StartupCommand
        {
            get { return "\"" + System.Reflection.Assembly.GetEntryAssembly().Location + "\" --startup"; }
        }
        internal static bool OwnStartup(string entry, string expected)
        {
            return string.Equals(entry, expected, StringComparison.OrdinalIgnoreCase);
        }

        void ReadStartup()
        {
            if (!LocalDesktop) return;
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                {
                    var existing = key == null ? null : key.GetValue("CodexPilot", null,
                        RegistryValueOptions.DoNotExpandEnvironmentNames);
                    startup = OwnStartup(existing as string, StartupCommand);
                    startupConflict = existing != null && !startup;
                }
            }
            catch { startupConflict = true; }
        }

        void SetStartup(bool on)
        {
            if (!LocalDesktop) return;
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    var existing = key.GetValue("CodexPilot", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (existing != null && !OwnStartup(existing as string, StartupCommand))
                        throw new InvalidOperationException();
                    if (on) key.SetValue("CodexPilot", StartupCommand, RegistryValueKind.String);
                    else key.DeleteValue("CodexPilot", false);
                }
            }
            catch { L("SettingsFeedback").Text = T("未能更改登录启动项，请检查 Windows 启动设置。",
                "Could not change startup. Check your Windows startup settings."); }
            ReadStartup();
            RenderDesktopOptions();
        }

        void AddSwitch(string id, Action<bool> change)
        {
            var box = new CheckBox { Style = (Style)Window.FindResource("Switch"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12,0,0,0) };
            AutomationProperties.SetAutomationId(box, id);
            switches[id] = box;
            Window.RegisterName(id, box);
            var heading = new TextBlock { FontWeight = FontWeights.DemiBold, TextWrapping = TextWrapping.Wrap };
            var hint = new TextBlock { Style = (Style)Window.FindResource("Quiet"), TextWrapping = TextWrapping.Wrap,
                LineHeight = 19, Margin = new Thickness(0,4,0,0) };
            Window.RegisterName(id + "Heading", heading);
            Window.RegisterName(id + "Hint", hint);
            var labels = new StackPanel();
            labels.Children.Add(heading);
            labels.Children.Add(hint);
            var panel = new DockPanel { Margin = new Thickness(0,13,0,13) };
            DockPanel.SetDock(box, Dock.Right);
            panel.Children.Add(box);
            panel.Children.Add(labels);
            var stack = N<StackPanel>("DesktopOptions");
            if (stack.Children.Count > 0)
            {
                var line = new Border { Height = 1 };
                line.SetResourceReference(Border.BackgroundProperty, "Line");
                stack.Children.Add(line);
            }
            stack.Children.Add(panel);
            // Accessibility Toggle can change the value without raising Click.
            RoutedEventHandler changed = (s,e) => {
                if (!renderingSwitch && box.IsEnabled) change(box.IsChecked == true);
            };
            box.Checked += changed;
            box.Unchecked += changed;
        }

        void SaveOption(Action<bool> set, bool value)
        {
            set(value);
            if (!SavePreferences()) set(!value);
            if (!prefs.notifications) notices.Clear();
            RenderSettings();
            RenderGuardTools();
        }

        void Option(string id, bool value, string name, string description, bool available)
        {
            var box = switches[id];
            renderingSwitch = true;
            try { box.IsChecked = value; }
            finally { renderingSwitch = false; }
            box.IsEnabled = available && !installing && (id == "LoginStart" || !settingsReadError);
            AutomationProperties.SetName(box, name);
            L(id + "Heading").Text = name;
            L(id + "Hint").Text = description;
        }

        void WireDesktop()
        {
            AddSwitch("CloseToTray", v => SaveOption(x => prefs.trayOnClose = x, v));
            AddSwitch("RepairMonitor", v => SaveOption(x => prefs.recoverMonitor = x, v));
            AddSwitch("NetworkRecovery", v => SaveOption(x => prefs.networkRecovery = x, v));
            AddSwitch("DesktopNotify", v => SaveOption(x => prefs.notifications = x, v));
            AddSwitch("LoginStart", SetStartup);
            Click("ReportIssue", Report);
            Click("SettingsReport", Report);
            Click("RawLog", () => { rawLog = !rawLog; RefreshLogs(); });
            ReadStartup();
            ReadSession();
            desktopWired = true;
            if (LocalDesktop)
            {
                try
                {
                    showWindow = new EventWaitHandle(false, EventResetMode.AutoReset, RestoreEvent);
                    showListener = ThreadPool.RegisterWaitForSingleObject(showWindow, (state, timedOut) =>
                    {
                        if (!Window.Dispatcher.HasShutdownStarted) Window.Dispatcher.BeginInvoke(new Action(Restore));
                    }, null, Timeout.Infinite, false);
                    icon = System.Drawing.Icon.ExtractAssociatedIcon(System.Reflection.Assembly.GetEntryAssembly().Location);
                    if (icon == null) throw new InvalidOperationException();
                    var menu = new Forms.ContextMenuStrip();
                    openItem = new Forms.ToolStripMenuItem();
                    stopItem = new Forms.ToolStripMenuItem();
                    exitItem = new Forms.ToolStripMenuItem();
                    menu.Items.Add(openItem);
                    menu.Items.Add(stopItem);
                    menu.Items.Add(new Forms.ToolStripSeparator());
                    menu.Items.Add(exitItem);
                    openItem.Click += (s,e) => Restore();
                    stopItem.Click += (s,e) => { if (!installing && !starting && cfg.enabled) StopGuard(); };
                    exitItem.Click += (s,e) => {
                        if (installing) return;
                        if (ExpandedDirty || Modal) Restore();
                        exitRequested = true;
                        try { Window.Close(); } finally { exitRequested = false; }
                    };
                    tray = new Forms.NotifyIcon { Icon = icon, Text = "Codex Pilot", ContextMenuStrip = menu };
                    tray.MouseClick += (s,e) => { if (e.Button == Forms.MouseButtons.Left) Restore(); };
                    tray.BalloonTipClicked += (s,e) => { Restore(); N<RadioButton>("LogsTab").IsChecked = true; };
                    tray.Visible = true;
                    Application.Current.SessionEnding += (s,e) => { sessionEnding = exitRequested = true; };
                }
                catch { DisposeTray(); }
            }
            RenderDesktopOptions();
            if (poll)
            {
                pulse.Tick += (s,e) => {
                    if (closing || installing) return;
                    if (Window.IsVisible && Window.WindowState != WindowState.Minimized)
                    {
                        var r = rows.FirstOrDefault(x => x.id == current);
                        if (r != null && (WaitingForQuota(r) || r.networkError)) Header();
                        if (N<RadioButton>("LogsTab").IsChecked == true) DrawTime();
                    }
                    FlushNotifications();
                };
                Window.Loaded += (s,e) => pulse.Start();
            }
        }

        void RenderDesktopOptions()
        {
            if (!desktopWired) return;
            bool available = tray != null || !LocalDesktop;
            L("DesktopHeading").Text = T("守护与 Windows", "Monitoring and Windows");
            Option("CloseToTray", prefs.trayOnClose, T("关闭窗口时收至托盘", "Minimize to tray on close"),
                available ? T("点 × 后继续守护。点击托盘图标重新打开，右键可停止或退出。",
                "Keep monitoring after closing the window. Click the tray icon to reopen, or right-click to stop or quit.") :
                T("系统托盘不可用，关闭将退出。", "Tray unavailable. Closing will quit."), available);
            Option("RepairMonitor", prefs.recoverMonitor, T("后台守护进程退出后自动恢复", "Restart a failed monitor"),
                T("仅限 Pilot 仍打开时，10 分钟最多 3 次。主程序退出后，下次只提醒，不自动启动。",
                "Only while Pilot is open. Up to three attempts in ten minutes. Reopening Pilot never starts monitoring."), true);
            Option("NetworkRecovery", prefs.networkRecovery, T("断线和排队恢复", "Connection and queue recovery"),
                T("自动处理断线、已恢复的额度和 Pilot 排队未启动的任务。左下角的「暂停后强制继续」可单独设置。",
                "Handle lost connections, cleared limits and stuck Pilot queues. Configure Force resume separately in the sidebar."), true);
            Option("DesktopNotify", prefs.notifications, T("Windows 通知", "Windows notifications"),
                T("完成、暂停、恢复或长时间无活动时提醒。通知不含对话名称或指令。",
                "Notify on completion, pause, recovery or inactivity. Names and prompts stay private."), available);
            Option("LoginStart", startup, T("登录 Windows 时打开 Pilot", "Open Pilot at Windows sign-in"),
                startupConflict ? T("发现同名启动项或权限不足，未覆盖。", "Startup entry unavailable or owned by another app.") :
                T("默认关闭。只打开窗口，守护仍需手动启动。", "Off by default. Opens the window without starting the monitor."),
                LocalDesktop && !startupConflict);
            L("PrivacyHint").Text = T("问题反馈只附版本号和匿名计数。提交前可在 GitHub 修改。",
                "Feedback includes only versions and counts. Review it on GitHub before submitting.");
            B("SettingsReport").Content = B("ReportIssue").Content = T("反馈问题", "Report issue");
            B("SettingsReport").MinWidth = B("ReportIssue").MinWidth = Language.English ? 122 : 100;
            B("Close").ToolTip = prefs.trayOnClose && tray != null ? T("收至系统托盘", "Hide in tray") :
                T("关闭并停止守护", "Close and stop monitoring");
            if (tray != null)
            {
                openItem.Text = T("打开 Codex Pilot", "Open Codex Pilot");
                stopItem.Text = T("停止守护", "Stop monitoring");
                exitItem.Text = T("退出并停止守护", "Quit and stop monitoring");
                UpdateTray();
            }
        }

        void Restore()
        {
            if (closing) return;
            Window.Show();
            if (Window.WindowState == WindowState.Minimized) Window.WindowState = WindowState.Normal;
            Window.Activate();
        }

        void UpdateTray()
        {
            if (tray == null) return;
            stopItem.Enabled = cfg.enabled && !starting && !installing;
            tray.Text = "Codex Pilot  ·  " + L("Status").Text;
        }

        void DisposeTray()
        {
            if (tray != null)
            {
                tray.Visible = false;
                var menu = tray.ContextMenuStrip;
                tray.Dispose();
                if (menu != null) menu.Dispose();
                tray = null;
            }
            if (icon != null) { icon.Dispose(); icon = null; }
        }

        void DisposeDesktop()
        {
            pulse.Stop();
            updateTimer.Stop();
            if (showListener != null) { showListener.Unregister(null); showListener = null; }
            if (showWindow != null) { showWindow.Dispose(); showWindow = null; }
            DisposeTray();
        }

        void Notify(string message)
        {
            if (!closing && prefs.notifications && tray != null && !notices.Contains(message) && notices.Count < 12)
                notices.Add(message);
        }
        void FlushNotifications()
        {
            if (notices.Count == 0 || tray == null || !prefs.notifications || Clock - lastBalloon < 8000) return;
            string body = string.Join("\n", notices.Take(3));
            if (notices.Count > 3) body += T("\n更多详情见运行看板。", "\nSee Activity for more.");
            notices.Clear();
            lastBalloon = Clock;
            try { tray.ShowBalloonTip(5000, "Codex Pilot", body, Forms.ToolTipIcon.Info); }
            catch { /* Windows may suppress notifications. */ }
        }

        internal static bool Sleeping(ThreadRow row)
        {
            return row.status == "running" && row.sleepUntil > Clock && row.sleepUntil - Clock <= 43200000;
        }
        internal static bool Stale(ThreadRow row)
        {
            long activity = Math.Max(row.lastActivityAt, row.sleepUntil);
            return row.status == "running" && !row.queued && !row.queueUnknown && !row.approvalRequired &&
                activity > 0 && Clock - activity >= 15 * 60000;
        }
        static bool QueueDelayed(ThreadRow row)
        {
            return row.queued && (row.queueCount > 1 || !row.queueOwned ||
                (row.queueSince > 0 && Clock - row.queueSince >= 45000));
        }
        static string Condition(ThreadRow row)
        {
            if (row.approvalRequired) return "needs_input";
            if (row.status == "running") return Stale(row) ? "stale" : Sleeping(row) ? "sleep" : "running";
            if (row.status == "aborted") return "interrupted";
            if (WaitingForQuota(row) && !row.nativeQuota) return "quota";
            if (row.status == "idle" && row.queued) return QueueDelayed(row) ? "queue_waiting" : "queued";
            if (row.queueUnconfirmed) return "queue_unconfirmed";
            return string.IsNullOrEmpty(row.pauseReason) ? row.status : row.pauseReason;
        }
        void ObserveChanges(List<ThreadRow> fresh)
        {
            if (!cfg.enabled) { prior.Clear(); return; }
            foreach (var row in fresh)
            {
                if (!Picked(row.id)) { prior.Remove(row.id); continue; }
                string next = Condition(row), before;
                bool existed = prior.TryGetValue(row.id, out before);
                prior[row.id] = next;
                if (existed && before == next) continue;
                if (next == "stale") Notify(cfg.forceContinue ?
                    T("有对话已 15 分钟无活动，正在自动核对暂停状态。", "No activity for 15 minutes. Checking pause status.") :
                    T("有对话已 15 分钟无活动，可点「检查并继续」。", "No activity for 15 minutes. Use Check & resume."));
                else if (next == "queue_waiting" || next == "queue_unconfirmed")
                    Notify(T("有对话尚未启动，请查看 Codex 原队列。", "A thread has not started. Review the queue in Codex."));
                else if (!existed) continue;
                else if (next == "completed") Notify(T("有对话已标记完成，已暂停续跑。", "A thread was marked complete. Follow-ups paused."));
                else if (next == "quota") Notify(T("有对话因限额暂停，详见运行看板。", "A thread hit its limit. See Activity."));
                else if (next == "network_check") Notify(T("连接反复中断，将每 5 分钟复查。", "Repeated disconnections. Checking every five minutes."));
                else if (next == "network_limit" || next == "network_unconfirmed" || next == "network_button" ||
                         next == "network_window" || next == "network_title" ||
                         next == "error" || next == "stalled" || next == "queue_failed" || next == "needs_input" ||
                         next == "max_loops" || next == "stop_phrase" || next == "interrupted")
                    Notify(T("有对话需要查看。", "A thread needs attention. ") + StateText(row));
                else if ((next == "running" || next == "sleep") &&
                    before != "running" && before != "sleep" && before != "idle" && before != "queued")
                    Notify(T("有对话已恢复运行。", "A thread resumed."));
            }
        }
    }
}
