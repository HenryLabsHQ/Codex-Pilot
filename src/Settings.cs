using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace CodexRalphController
{
    internal sealed partial class Controller
    {
        PilotPreferences prefs;
        readonly DispatcherTimer updateTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        string settingsPath;
        bool checking, installing, installReady, settingsReadError, settingsWriteError;
        string updateStatus = "";
        int downloadPercent;
        internal Func<ReleaseInfo> FetchRelease = Updates.Check;
        static long Clock { get { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); } }
        bool OnSettings { get { return N<RadioButton>("SettingsTab").IsChecked == true; } }

        void WireSettings()
        {
            settingsPath = Path.Combine(home, "pilot-settings.json");
            try { prefs = PilotPreferences.Load(settingsPath); }
            catch
            {
                settingsReadError = true;
                prefs = new PilotPreferences { autoCheck = false, proxyRecovery = false };
            }
            var tab = N<RadioButton>("SettingsTab");
            tab.Checked += (s,e) => {
                Show("EditorPage", false);
                Show("LogPage", false);
                Show("UsagePage", false);
                Show("SettingsPage", true);
                N<ScrollViewer>("SettingsPage").ScrollToTop();
                RenderSettings();
            };
            tab.Unchecked += (s,e) => { Show("SettingsPage", false); RenderSettings(); };
            Click("ViewUpdate", () => tab.IsChecked = true);
            Click("LaterNotice", DeferUpdate);
            Click("LaterUpdate", DeferUpdate);
            Click("CheckUpdates", async () => await CheckUpdates(true));
            Click("InstallUpdate", async () => await InstallRelease());
            N<CheckBox>("AutoCheck").Click += async (s,e) => {
                bool old = prefs.autoCheck;
                prefs.autoCheck = N<CheckBox>("AutoCheck").IsChecked == true;
                if (!SavePreferences()) prefs.autoCheck = old;
                RenderSettings();
                if (poll && prefs.autoCheck) await CheckUpdates(false);
            };
            N<CheckBox>("ProxyRecovery").Click += (s,e) => {
                bool old = prefs.proxyRecovery;
                prefs.proxyRecovery = N<CheckBox>("ProxyRecovery").IsChecked == true;
                if (!SavePreferences()) prefs.proxyRecovery = old;
                RenderSettings();
                RenderGuardTools();
            };
            RenderSettings();
            if (!poll || !string.Equals(Path.GetFullPath(home), Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"),
                StringComparison.OrdinalIgnoreCase)) return;
            updateTimer.Tick += async (s,e) => {
                if (closing || installing) return;
                RenderSettings();
                await CheckUpdates(false);
            };
            Window.Loaded += async (s,e) => {
                updateTimer.Start();
                await Task.Run((Action)Updates.Cleanup);
                if (!closing) await CheckUpdates(false);
            };
        }

        bool SavePreferences()
        {
            if (settingsReadError) return false;
            try { prefs.Save(settingsPath); settingsWriteError = false; return true; }
            catch { settingsWriteError = true; return false; }
        }

        void DeferUpdate()
        {
            if (installing) return;
            prefs.remindAfter = Clock + PilotPreferences.Day;
            SavePreferences();
            RenderSettings();
        }

        static string LocalTime(long ms)
        {
            if (ms < 1 || ms > 253402214400000L) return "—";
            return DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString("MM-dd HH:mm");
        }

        void RenderUpdateAction()
        {
            if (prefs == null) return;
            B("InstallUpdate").MinWidth = Language.English ?
                (cfg.enabled ? 158 : 122) : (cfg.enabled ? 143 : 101);
            B("LaterUpdate").MinWidth = Language.English ? 165 : 110;
            B("InstallUpdate").Content = installing ? T("正在更新…", "Updating…") :
                cfg.enabled ? T("停止守护并更新", "Stop and update") : T("一键更新", "Update now");
            L("InstallHint").Text = cfg.enabled ?
                T("更新需重启 Pilot。确认后才会停止守护，已发出的任务继续运行。", "Updating restarts Pilot. Monitoring stops only after confirmation. Submitted tasks keep running.") :
                T("更新后自动重新打开 Pilot，保留配置和模板。守护仍由你手动启动。", "Pilot reopens with settings and templates intact. Start monitoring when you’re ready.");
        }

        void RenderSettings()
        {
            RenderDesktopOptions();
            bool offered = Updates.IsNewer(prefs.offeredTag, Updates.Current);
            bool deferred = prefs.remindAfter > Clock && prefs.remindAfter - Clock <= PilotPreferences.Day;
            var tab = N<RadioButton>("SettingsTab");
            tab.ToolTip = T("设置与更新", "Settings and updates");
            AutomationProperties.SetName(tab, tab.ToolTip.ToString());
            L("SettingsHeading").Text = T("设置", "Settings");
            L("UpdateHeading").Text = T("软件更新", "Software updates");
            L("VersionLabel").Text = "Codex Pilot  " + Updates.Display(Updates.Current);
            B("CheckUpdates").Content = checking ? T("检查中…", "Checking…") : T("检查更新", "Check for updates");
            B("CheckUpdates").MinWidth = Language.English ? 150 : 98;
            B("CheckUpdates").IsEnabled = !checking && !installing;
            L("CheckStatus").Text = CheckLabel(offered);
            L("AutoHeading").Text = T("自动检查更新", "Check automatically");
            L("AutoHint").Text = T("运行期间每天向 GitHub 检查一次，包含测试版。只有你点击更新才会下载安装。",
                "Check GitHub once a day while Pilot is open, including betas. Nothing downloads or installs until you choose to update.");
            L("RecoveryHeading").Text = T("额度恢复", "Quota recovery");
            L("ProxyHeading").Text = T("Cockpit Tools 恢复后重试一次", "Retry once when Cockpit Tools recovers");
            L("ProxyHint").Text = T("仅在限额暂停时读取本机代理的请求状态。同一路由和模型连续成功两次后，可提前重试。关闭后等待原重置时间或手动确认。",
                "While paused for quota, check local request status. Two recent successes on the same route and model allow one early retry. Turn off to wait for the reset or retry manually.");
            var auto = N<CheckBox>("AutoCheck");
            var proxy = N<CheckBox>("ProxyRecovery");
            auto.IsChecked = prefs.autoCheck;
            proxy.IsChecked = prefs.proxyRecovery;
            auto.IsEnabled = proxy.IsEnabled = !installing && !settingsReadError;
            AutomationProperties.SetName(auto, L("AutoHeading").Text);
            AutomationProperties.SetName(proxy, L("ProxyHeading").Text);
            L("SettingsFeedback").Text = settingsReadError ?
                T("设置文件损坏或无法读取。已保留原文件，自动检查已关闭。", "Settings could not be read. The file is intact and automatic checks are off.") :
                settingsWriteError ? T("偏好设置未能保存，请检查目录权限。", "Preferences could not be saved. Check folder permissions.") :
                deferred && offered ? T("已推迟提醒至 ", "Reminder postponed until ") + LocalTime(prefs.remindAfter) : "";
            Show("ReleasePanel", offered);
            Show("UpdateNotice", !OnSettings && prefs.Remind(Clock) && !installing);
            if (offered)
            {
                string title = T("发现新版  ", "Update available  ") + Updates.Display(prefs.offeredTag);
                L("OfferTitle").Text = L("ReleaseHeading").Text = title;
                string notes = Updates.Notes(prefs.offeredNotes, Language.English);
                L("ReleaseBody").Text = notes;
                L("OfferSummary").Text = notes.Split('\n').FirstOrDefault().TrimStart('•',' ');
                B("ViewUpdate").Content = T("查看更新", "View update");
                B("LaterNotice").Content = T("稍后提醒", "Later");
                B("LaterUpdate").Content = T("明天提醒我", "Remind me tomorrow");
                Show("LaterUpdate", prefs.autoCheck && !deferred && !installing);
                B("InstallUpdate").IsEnabled = !checking && !installing;
                Show("UpdateProgress", installing);
                RenderUpdateAction();
            }
        }

        string CheckLabel(bool offered)
        {
            if (checking) return T("正在从 GitHub 获取版本信息…", "Checking GitHub for releases…");
            switch (updateStatus)
            {
                case "fetch": return T("正在重新核对发布信息…", "Verifying the release…");
                case "download": return T("正在下载安装包  ", "Downloading  ") + downloadPercent + "%";
                case "prepare": return T("校验通过，正在准备安装…", "Verified. Preparing installation…");
                case "network": return T("连接 GitHub 失败，请稍后重试。", "Could not reach GitHub. Try again later.");
                case "invalid": return T("版本或文件校验失败，未安装。请重新检查更新。", "Release or file verification failed. Nothing installed. Check again.");
                case "install": return T("安装器未就绪。请检查运行环境或关闭其他安装器后重试。", "Setup is not ready. Check dependencies or close any other installer and retry.");
                case "draft": return T("请先保存或取消未完成的编辑，再更新。", "Save or cancel your edits before updating.");
                case "busy": return T("正在提交任务，稍后再更新。", "A prompt is being sent. Try updating in a moment.");
            }
            if (prefs.lastSuccess > 0) return (offered ? "" : T("已是最新版本   ·   ", "Up to date   ·   ")) +
                T("上次检查 ", "Last checked ") + LocalTime(prefs.lastSuccess);
            return T("尚未检查更新", "No checks yet");
        }

        internal async Task CheckUpdates(bool manual)
        {
            if (checking || closing || installing || (!manual && !prefs.Due(Clock))) return;
            checking = true;
            prefs.lastAttempt = Clock;
            SavePreferences();
            RenderSettings();
            try
            {
                var release = await Task.Run(FetchRelease);
                if (closing) return;
                prefs.lastSuccess = Clock;
                prefs.offeredTag = release == null ? null : release.Tag;
                prefs.offeredNotes = release == null ? null : release.Notes;
                if (manual || release == null) prefs.remindAfter = 0;
                updateStatus = "";
                SavePreferences();
            }
            catch (Exception ex) { updateStatus = ex is InvalidDataException ? "invalid" : "network"; }
            finally { checking = false; if (!closing) RenderSettings(); }
        }

        bool PendingSend()
        {
            if (starting || preflighting || sending || stopFailed) return true;
            string path = Path.Combine(hooks, "ralph-state.json");
            if (!cfg.enabled || !File.Exists(path)) return false;
            try
            {
                var state = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
                var sessions = state["sessions"] as Dictionary<string, object>;
                foreach (var item in sessions)
                {
                    var s = item.Value as Dictionary<string, object>;
                    if (!Picked(item.Key) || s == null) continue;
                    foreach (string name in new[] {"pending", "nativePending", "queuePending"})
                    {
                        object value, expires;
                        if (!s.TryGetValue(name, out value) || value == null) continue;
                        var itemState = value as Dictionary<string, object>;
                        if (itemState == null || !itemState.TryGetValue("expires", out expires) ||
                            Convert.ToInt64(expires) > Clock) return true;
                    }
                }
                return false;
            }
            catch { return true; }
        }

        async Task InstallRelease()
        {
            if (closing || installing || checking || !Updates.IsNewer(prefs.offeredTag, Updates.Current)) return;
            if (ExpandedDirty || Modal) { updateStatus = "draft"; RenderSettings(); return; }
            if (PendingSend()) { updateStatus = "busy"; RenderSettings(); return; }
            if (cfg.enabled && MessageBox.Show(Window,
                T("安装前会停止守护，已提交的 Codex 任务会继续。更新后请手动启动守护。现在更新吗？",
                  "Setup will stop monitoring. Submitted Codex tasks continue. Restart monitoring after the update. Update now?"),
                "Codex Pilot", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (closing || installing || checking || Modal || ExpandedDirty) return;
            installing = true;
            installReady = false;
            updateStatus = "fetch";
            downloadPercent = 0;
            N<ProgressBar>("UpdateProgress").Value = 0;
            RenderSettings();
            N<Border>("Frame").IsEnabled = false;
            string download = null;
            try
            {
                // Never trust a cached tag, URL or hash for execution.
                var release = await Task.Run(FetchRelease);
                if (release == null || release.Tag != prefs.offeredTag) throw new InvalidDataException();
                updateStatus = "download";
                IProgress<int> progress = new Progress<int>(p => {
                    if (!installing || closing || updateStatus != "download") return;
                    downloadPercent = p;
                    N<ProgressBar>("UpdateProgress").Value = p;
                    L("CheckStatus").Text = CheckLabel(true);
                });
                download = await Task.Run(() => Updates.Download(release, progress.Report));
                if (PendingSend()) { updateStatus = "busy"; return; }
                updateStatus = "prepare";
                RenderSettings();
                using (var lockedFile = new FileStream(download, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    Updates.Verify(lockedFile, release);
                    Updates.VerifyInstaller(download, release);
                    await StartInstaller(download);
                }
            }
            catch (Exception ex)
            {
                updateStatus = ex is InvalidDataException ? "invalid" :
                    ex is System.Net.WebException ? "network" : "install";
            }
            finally
            {
                if (!closing)
                {
                    if (download != null) try { File.Delete(download); } catch { }
                    installing = installReady = false;
                    N<Border>("Frame").IsEnabled = true;
                    RenderSettings();
                }
            }
        }

        async Task StartInstaller(string fileName)
        {
            string token = Guid.NewGuid().ToString("N");
            string prefix = @"Local\CodexPilot-Update-" + token;
            using (var readyEvent = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + "-ready"))
            using (var commit = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + "-commit"))
            using (var child = Process.Start(new ProcessStartInfo(fileName,
                "--update " + Process.GetCurrentProcess().Id + " " + token) {
                    UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(fileName) }))
            {
                bool prepared = await Task.Run(() => {
                    for (int i = 0; i < 100 && !child.HasExited; i++)
                        if (readyEvent.WaitOne(200)) return true;
                    return false;
                });
                if (!prepared || child.HasExited) throw new InvalidOperationException();
                if (PendingSend()) { updateStatus = "busy"; return; }
                installReady = true;
                Window.Close();
                if (closing) commit.Set();
                else updateStatus = "install";
            }
        }
    }
}
