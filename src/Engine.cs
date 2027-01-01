using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace CodexRalphController
{
    internal sealed partial class Controller
    {
        Process daemon;
        bool refreshing;
        int listLimit = 40;
        string suggestedThread;

        void HideGuardNotice()
        {
            suggestedThread = null;
            Show("GuardNotice", false);
        }

        void GuardNotice(string reason, ThreadRow candidate = null)
        {
            suggestedThread = candidate == null ? null : candidate.id;
            L("GuardReason").Text = reason;
            Show("StartCurrent", candidate != null);
            B("StartCurrent").ToolTip = candidate == null ? null : Language.Pick("只勾选并守护此对话：", "Select and monitor just this thread  ") + candidate.name;
            Show("GuardNotice", true);
            Note(reason);
        }

        async Task StartCurrentThread()
        {
            if (starting || closing || cfg.enabled || Modal) return;
            var target = rows.FirstOrDefault(r => r.id == suggestedThread && r.id == current);
            if (target == null || !ready || readError || !Filtered(false).Any(r => r.id == target.id)
                || rows.Any(r => Picked(r.id)))
            {
                GuardNotice(Language.Pick("对话列表已变化，请重新勾选要守护的对话。", "Threads changed. Select the threads to monitor again."));
                return;
            }
            if (!SetPicked(target, true)) return;
            await ToggleGuard();
        }

        // On a dispatcher failure Window.Closing may never run. Do not rely on
        // visual controls, dialogs or a working dispatcher for the last cleanup.
        internal void CleanupOnExit()
        {
            closing = true;
            EndRun();
            DisposeDesktop();
            try { timer.Stop(); } catch { }
            if (cfg.enabled)
            {
                try { cfg.enabled = false; cfg.ownerPid = 0; Write(cfg); }
                catch { cfg.enabled = true; }
            }
            StopProcess();
        }
        string Helper
        {
            get
            {
                return Path.Combine(hooks, "ralph-helper.py");
            }
        }

        string PidFile
        {
            get
            {
                return Path.Combine(hooks, "ralph-daemon.pid");
            }
        }

        bool HookInstalled()
        {
            try
            {
                string path = Path.Combine(home, "hooks.json");
                if (!File.Exists(path) || !File.Exists(Path.Combine(hooks, "ralph-stop-hook.mjs")))
                    return false;
                var cfgFile = json.DeserializeObject(File.ReadAllText(path)) as System.Collections.Generic.Dictionary<string, object>;
                return cfgFile != null && cfgFile.ContainsKey("hooks") && HasStop(cfgFile["hooks"]);
            }
            catch
            {
                return false;
            }
        }

        bool HasStop(object data)
        {
            var map = data as System.Collections.Generic.Dictionary<string, object>;
            return map != null && map.ContainsKey("Stop") && json.Serialize(map["Stop"]).IndexOf("ralph-stop-hook.mjs", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        int ReadPid()
        {
            try
            {
                return json.Deserialize<DaemonPidInfo>(File.ReadAllText(PidFile)).pid;
            }
            catch
            {
                return 0;
            }
        }

        bool Alive()
        {
            return daemon != null && !daemon.HasExited;
        }

        // A PID file belongs to the protocol, not proof that a process is ours.
        // Only the process handle created by this instance may be stopped here.
        bool StopProcess()
        {
            if (daemon == null)
                return true;
            try
            {
                int id = daemon.Id;
                if (!daemon.HasExited)
                {
                    daemon.Kill();
                    if (!daemon.WaitForExit(1800))
                        return false;
                }

                daemon.Dispose();
                daemon = null;
                try
                {
                    if (ReadPid() == id)
                        File.Delete(PidFile);
                }
                catch
                {
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        bool StopGuard()
        {
            bool wasRunning = cfg.enabled;
            EndRun();
            bool saved = !cfg.enabled || Change(c => { c.enabled = false; c.ownerPid = 0; });
            bool stopped = StopProcess();
            stopFailed = !saved || !stopped;
            if (wasRunning && !stopFailed) RecoveryLog("MONITOR_STOPPED");
            Status();
            if (stopFailed)
            {
                Note(Language.Pick("停止未完成，请重试", "Could not stop. Try again."));
                if (poll)
                    MessageBox.Show(Window, saved ? Language.Pick("守护进程尚未退出，请重试停止。", "The monitor is still running. Try stopping again.") : Language.Pick("暂停状态没有保存，Stop Hook 可能仍会续跑，请重试。", "Pause was not saved. The stop hook may continue. Try again."), Language.Pick("停止未完成", "Stop failed"));
            }
            else
                Note(Language.Pick("已停止守护", "Monitoring stopped"));
            return !stopFailed;
        }

        async Task ToggleGuard()
        {
            if (starting || closing || installing || ((sending || preflighting || Modal) && !cfg.enabled))
                return;
            HideGuardNotice();
            if (cfg.enabled || daemon != null || stopFailed)
            {
                StopGuard();
                return;
            }

            if (!ready || readError)
            {
                GuardNotice(Language.Pick("对话还没加载好，请点左上角的刷新按钮后重试。", "Threads have not loaded yet. Refresh the list and retry."));
                return;
            }

            if (!rows.Any(r => Picked(r.id)))
            {
                var row = Filtered(false).FirstOrDefault(r => r.id == current);
                bool canOffer = row != null && N<RadioButton>("ConfigTab").IsChecked == true && !large;
                GuardNotice(canOffer ? Language.Pick("还没勾选对话。请点左侧方框，也可以直接守护当前对话。", "Select a thread on the left, or start with this thread.") :
                    Language.Pick("还没勾选对话。请在左侧列表勾选要守护的对话。", "Select the threads to monitor in the sidebar."), canOffer ? row : null);
                return;
            }

            if (NeedsSave(rows.Where(r => Picked(r.id)).Select(r => r.id).ToArray()))
            {
                GuardNotice(Language.Pick("已勾选的对话还有草稿，请先保存配置，再启动守护。", "Save drafts in selected threads before starting."));
                return;
            }

            string path = Path.Combine(hooks, "ralph-daemon.mjs");
            if (!File.Exists(path) || !File.Exists(Helper) || !File.Exists(Path.Combine(hooks, "ralph-queue-relay.mjs")))
            {
                GuardNotice(Language.Pick("缺少守护脚本，请重新运行安装包修复。", "Monitor scripts are missing. Run setup again to repair."));
                return;
            }

            string exe = Commands.ResolveCodex(cfg.codexExe);
            if (exe.Length == 0)
            {
                GuardNotice(Language.Pick("未找到 Codex 程序，请检查本机安装。", "Codex was not found. Check your installation."));
                return;
            }

            starting = true;
            Status();
            try
            {
                if (!await RunChecks(true) || closing || installing || Modal) return;
                daemon = LaunchMonitor();
                // Stop hooks read the same switch. Stay paused until the child has registered.
                for (int i = 0; i < 80; i++)
                {
                    await Task.Delay(50);
                    if (closing)
                        return;
                    if (!Alive())
                        break;
                    if (ReadPid() != daemon.Id)
                        continue;
                    if (installing || Modal || !ready || readError || checkKey != CheckKey() ||
                        NeedsSave(rows.Where(r=>Picked(r.id)).Select(r=>r.id).ToArray()))
                    {
                        stopFailed = !StopProcess();
                        GuardNotice(T("启动期间配置已变动，请保存后重试。", "Settings changed during startup. Save and retry."));
                        return;
                    }
                    if (!Change(c =>
                    {
                        c.enabled = true;
                        c.ownerPid = Process.GetCurrentProcess().Id;
                        c.runId = Guid.NewGuid().ToString("N");
                        foreach (var thread in c.threads.Values) thread.pauseRequest = null;
                        c.codexExe = exe;
                    }))
                    {
                        stopFailed = !StopProcess();
                        return;
                    }

                    // A PID alone only confirms that Node has started. Do not
                    // report success until it has accepted this specific run.
                    bool confirmed = false;
                    for (int wait = 0; wait < 80; wait++)
                    {
                        await Task.Delay(50);
                        if (closing || !cfg.enabled) return;
                        if (!Alive()) break;
                        try
                        {
                            var registration = json.Deserialize<DaemonPidInfo>(File.ReadAllText(PidFile));
                            if (registration != null && registration.pid == daemon.Id &&
                                registration.parentPid == cfg.ownerPid && registration.runId == cfg.runId)
                            { confirmed = true; break; }
                        }
                        catch (IOException) { }
                        catch (ArgumentException) { }
                    }
                    if (!confirmed)
                    {
                        StopGuard();
                        GuardNotice(T("后台进程未确认本次守护，已暂停。请重新启动守护。",
                            "Monitor registration was not confirmed. Monitoring is paused. Please retry."));
                        return;
                    }
                    BeginRun();
                    Note(Language.Pick("守护已启动，最小化可继续运行", "Monitoring started. You can minimize the window."));
                    return;
                }

                stopFailed = !StopProcess();
                GuardNotice(Language.Pick("守护进程未就绪，请检查 Node.js 或已有的守护进程。", "Monitor not ready. Check Node.js or another running monitor."));
            }
            catch
            {
                stopFailed = !StopProcess();
                GuardNotice(Language.Pick("启动失败，请检查 Node.js 和辅助脚本。", "Could not start. Check Node.js and the helper scripts."));
            }
            finally
            {
                starting = false;
                if (!closing)
                    Status();
            }
        }

        async Task Refresh(bool manual, bool scheduled = false)
        {
            if (refreshing || closing)
                return;
            refreshing = true;
            try
            {
                if (cfg.enabled && !starting && !stopFailed && !Alive()) await RecoverMonitor();
                if (closing) return;
                MonitorHealth();
                if (scheduled && !InventoryDue())
                {
                    if (Window.IsVisible && Window.WindowState != WindowState.Minimized)
                    {
                        if (N<RadioButton>("LogsTab").IsChecked == true) RefreshLogs();
                        else { Header(); RenderRows(); }
                    }
                    return;
                }

                string before = InventoryStamp();
                var result = await Commands.RunAsync(Commands.Tool("python.exe"), 15000, "-I", "-B", Helper, "list", listLimit.ToString());
                if (closing)
                    return;
                if (!result.Ok)
                    throw new InvalidDataException();
                var snapshot = json.Deserialize<ThreadListResult>(result.Output);
                if (snapshot == null || snapshot.threads == null)
                    throw new InvalidDataException();
                bool previousError = readError;
                bool stable = before.Length > 0 && before == InventoryStamp();
                SetRows(snapshot.threads);
                inventoryStamp = stable ? InventoryStamp() : "";
                lastInventory = Clock;
                if (N<RadioButton>("LogsTab").IsChecked == true) RefreshLogs();
                if (previousError && cfg.enabled) Notify(T("已恢复读取对话", "Thread list is available again"));
                if (manual || previousError)
                    Note(Language.Pick("已刷新   ·   ", "Updated   ·   ") + rows.Count + Language.Pick(" 个对话", " threads"));
            }
            catch
            {
                if (!closing)
                {
                    if (!readError && cfg.enabled) Notify(T("读取对话失败，请检查内置组件与本机记录。", "Cannot read threads. Check Python and local data."));
                    readError = true;
                    ready = false;
                    Header();
                    RenderRows();
                    Status();
                    Note(Language.Pick("读取对话失败，请检查内置组件和本地会话目录后刷新", "Could not load threads. Check Python and your sessions folder, then refresh."));
                }
            }
            finally
            {
                refreshing = false;
            }
        }

        void RefreshLogs()
        {
            Status();
            try
            {
                string path = Path.Combine(hooks, "ralph-loop.log");
                string text = Language.Pick("还没有运行记录", "No activity yet");
                string history = "";
                if (File.Exists(path))
                {
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var sr = new StreamReader(fs, Encoding.UTF8))
                    {
                        if (fs.Length > 262144)
                        {
                            fs.Seek(-262144, SeekOrigin.End);
                            sr.ReadLine();
                        }

                        history = sr.ReadToEnd();
                    }
                }

                string previous = path + ".1";
                if (File.Exists(previous))
                {
                    try
                    {
                        using (var fs = new FileStream(previous, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        using (var sr = new StreamReader(fs, Encoding.UTF8))
                            if (fs.Length <= 524288) history = sr.ReadToEnd() + "\n" + history;
                    }
                    catch (IOException) { }
                }
                text = Dashboard(history, text);
                var box = E("LogText");
                if (box.Text != text && box.SelectionLength == 0)
                {
                    bool bottom = box.Text.Length == 0 || box.VerticalOffset + box.ViewportHeight >= box.ExtentHeight - 5;
                    double offset = box.VerticalOffset;
                    box.Text = text;
                    if (bottom)
                        box.ScrollToEnd();
                    else
                        box.ScrollToVerticalOffset(offset);
                }
            }
            catch
            {
                E("LogText").Text = Language.Pick("本次日志读取失败，稍后将自动重试。", "Could not read the log. Retrying shortly.");
            }
        }

        bool NeedsSave(string[] ids)
        {
            return ids.Any(id => drafts.ContainsKey(id) || (Initial(id).Global && globalDraft != null));
        }

        async Task Wake(bool batch)
        {
            if (!ready || sending || starting || closing || !poll || (cfg.enabled && (batch || (current != null && Picked(current)))))
                return;
            var ids = batch ? Filtered(true).Select(r => r.id).ToArray() : new[]
            {
                current
            };
            if (ids.Length == 0 || ids[0] == null)
            {
                Note(Language.Pick("先选择要唤醒的对话", "Select a thread to wake first"));
                return;
            }

            if (NeedsSave(ids))
            {
                Note(Language.Pick("目标对话还有未保存的指令，请先保存配置", "Save changes to the selected prompts first"));
                return;
            }

            string exe = Commands.ResolveCodex(cfg.codexExe);
            if (exe.Length == 0)
            {
                Note(Language.Pick("没有找到 Codex 程序", "Codex was not found"));
                return;
            }

            sending = true;
            Status();
            RenderRows();
            int ok = 0, failed = 0, skip = 0;
            string error = "";
            try
            {
                foreach (string id in ids)
                {
                    if (closing || !ready)
                        break;
                    Note(Language.Pick("正在检查并提交指令…", "Checking and submitting…"));
                    // A thread can change status while earlier items are being submitted.
                    var check = await Commands.RunAsync(Commands.Tool("python.exe"), 12000, "-I", "-B", Helper, "tail", id);
                    if (closing)
                        return;
                    if (!check.Ok)
                    {
                        failed++;
                        error = Language.Pick("读取对话失败", "Could not read thread");
                        continue;
                    }

                    var row = json.Deserialize<ThreadRow>(check.Output);
                    if (!ready || row == null || row.id != id || row.queued || row.queueUnknown ||
                        row.approvalRequired || WaitingForQuota(row) ||
                        (cfg.enabled && Picked(id)) || (batch && !string.IsNullOrEmpty(row.pauseReason)) ||
                        row.status != "idle" || row.queueUnconfirmed ||
                        !rows.Any(r => r.id == id) || (batch && !Filtered(true).Any(r => r.id == id)) ||
                        (!batch && current != id) || NeedsSave(new[] { id }))
                    {
                        skip++;
                        continue;
                    }

                    var d = Initial(id);
                    string prompt = d.Global ? cfg.defaultPrompt : d.Custom;
                    if (string.IsNullOrWhiteSpace(prompt))
                    {
                        skip++;
                        continue;
                    }

                    var arguments = prompt.StartsWith("-", StringComparison.Ordinal)
                        ? new[] { "queue", "--thread", id, "--message=" + prompt, "--resume" }
                        : new[] { "queue", "--thread", id, "--message", prompt, "--resume" };
                    var result = await Commands.RunAsync(exe, 45000, arguments);
                    if (closing)
                        return;
                    if (result.Ok)
                        ok++;
                    else
                    {
                        failed++;
                        error = result.Error;
                    }
                }

                Note(ids.Length == 1 ? (ok > 0 ? Language.Pick("指令已提交到队列", "Prompt queued") : failed > 0 ? Language.Pick("提交失败。", "Submission failed. ") + error : Language.Pick("未发送，请检查运行状态或待保存的更改", "Nothing sent. Check status and unsaved changes.")) : string.Format(Language.Pick("已提交 {0} 个，跳过 {1} 个，失败 {2} 个", "{0} queued, {1} skipped, {2} failed"), ok, skip, failed));
            }
            catch
            {
                Note(Language.Pick("提交异常，请先查看队列再重试", "Submission error. Check the queue before retrying."));
            }
            finally
            {
                sending = false;
                if (!closing)
                {
                    Status();
                    RenderRows();
                }
            }

            if (!closing)
                await Refresh(false);
        }
    }
}
