using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace CodexRalphController
{
    internal sealed partial class Controller
    {
        internal sealed class MonitorHeartbeat
        {
            public int pid { get; set; }
            public long at { get; set; }
            public string code { get; set; }
            public int failures { get; set; }
        }
        bool interruptedOnOpen, sessionEnding, previousExitShown;
        string FailureFile { get { return Path.Combine(hooks, "pilot-interrupted.txt"); } }

        // ReadConfig notices an abandoned run after a forced termination.
        // Managed exceptions can still clear enabled in the finally block.
        internal void RecordInterruptedExit(Exception error)
        {
            if (!cfg.enabled || closing) return;
            string kind = error is OutOfMemoryException ? "MEMORY" : "APPLICATION";
            try
            {
                Directory.CreateDirectory(hooks);
                File.WriteAllText(FailureFile, kind, new UTF8Encoding(false));
                RecoveryLog("PILOT_FAULT_" + kind);
            }
            catch { }
        }
        internal void ShowPreviousExit()
        {
            if (closing || previousExitShown || cfg.enabled || starting) return;
            bool marker = File.Exists(FailureFile);
            if (!interruptedOnOpen && !marker) return;
            string reason = T("上次守护未正常结束。", "The previous monitoring session ended unexpectedly. ");
            try
            {
                if (marker && new FileInfo(FailureFile).Length <= 32 && File.ReadAllText(FailureFile) == "MEMORY")
                    reason = T("上次守护遇到内存不足。", "Pilot ran out of memory while monitoring. ");
                var registration = json.Deserialize<DaemonPidInfo>(File.ReadAllText(PidFile));
                var beat = json.Deserialize<MonitorHeartbeat>(File.ReadAllText(Path.Combine(hooks, "ralph-health.json")));
                if (registration != null && beat != null && registration.pid == beat.pid && beat.pid > 0 &&
                    registration.runId == cfg.runId && !string.IsNullOrEmpty(cfg.runId) && beat.at > 0 && beat.at <= Clock)
                    reason += T("最后心跳 ", "Last heartbeat ") + LocalTime(beat.at) + T("。", ". ");
            }
            catch { /* Do not guess the cause if the last heartbeat is missing. */ }
            GuardNotice(reason + T("当前已暂停。点击「启动守护」才会继续。",
                "Monitoring is off. Choose Start monitoring to resume."));
            previousExitShown = true;
            RecoveryLog("PILOT_INTERRUPTED");
            if (marker) try { File.Delete(FailureFile); } catch { }
        }
        readonly Queue<long> restarts = new Queue<long>();
        long nextRetry, lastCheck, checkpoint, runSince, priorDuration;
        bool restarting;
        string healthIssue = "";
        string SessionFile { get { return Path.Combine(hooks, "pilot-session.txt"); } }
        static readonly string[] Stages = { "timeout", "python", "inventory", "state", "queue", "format", "owner", "startup" };

        internal static string Duration(long ms)
        {
            long n = Math.Max(0, ms) / 1000;
            return string.Format("{0:00}:{1:00}:{2:00}", n/3600, (n/60)%60, n%60);
        }
        void ReadSession()
        {
            long time;
            try { if (long.TryParse(File.ReadAllText(SessionFile), out time) && time > 0) priorDuration = time; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        void SaveSession()
        {
            if (runSince <= 0) return;
            priorDuration = Math.Max(0, Clock-runSince);
            checkpoint = Clock;
            try
            {
                Directory.CreateDirectory(hooks);
                File.WriteAllText(SessionFile, priorDuration.ToString(), new UTF8Encoding(false));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        void BeginRun()
        {
            ResetPauseChecks();
            restarts.Clear();
            runSince = lastCheck = checkpoint = Clock;
            nextRetry = 0;
            healthIssue = "";
            prior.Clear();
            ObserveChanges(rows);
        }
        void EndRun()
        {
            ResetPauseChecks();
            SaveSession();
            runSince = nextRetry = lastCheck = 0;
            healthIssue = "";
            prior.Clear();
            restarts.Clear();
        }
        void DrawTime()
        {
            L("TimeLabel").Text = runSince > 0 ? T("本次守护", "Current session") : T("上次守护", "Last session");
            L("TimeMetric").Text = runSince > 0 ? Duration(Clock-runSince) :
                priorDuration > 0 ? Duration(priorDuration) : "—";
        }
        Process LaunchMonitor()
        {
            var info = new ProcessStartInfo {
                FileName = Commands.Tool("node.exe"),
                Arguments = "\"" + Path.Combine(hooks, "ralph-daemon.mjs") + "\" --parent-pid " + Process.GetCurrentProcess().Id,
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = hooks
            };
            Commands.CleanEnvironment(info);
            if (LocalDesktop) info.EnvironmentVariables["CODEX_PILOT_DESKTOP"] =
                System.Reflection.Assembly.GetExecutingAssembly().Location;
            return Process.Start(info);
        }
        bool SameRunOnDisk(string expected)
        {
            if (!cfg.enabled || closing || stopFailed || runSince == 0 || string.IsNullOrEmpty(expected) ||
                cfg.runId != expected || cfg.ownerPid != Process.GetCurrentProcess().Id) return false;
            try
            {
                var disk = json.Deserialize<RalphConfig>(File.ReadAllText(file, Encoding.UTF8));
                return disk.enabled && disk.ownerPid == cfg.ownerPid && disk.runId == expected;
            }
            catch { return false; }
        }
        void RecoveryLog(string code)
        {
            try
            {
                Directory.CreateDirectory(hooks);
                File.AppendAllText(Path.Combine(hooks, "ralph-loop.log"),
                    "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
                    + "] " + code + "\n", new UTF8Encoding(false));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        void PauseFailedMonitor(string message)
        {
            RecoveryLog("MONITOR_PAUSED");
            StopGuard();
            GuardNotice(message);
            Notify(message);
        }
        async Task RecoverMonitor()
        {
            if (restarting || closing || installing || !cfg.enabled || Clock < nextRetry) return;
            string run = cfg.runId;
            if (!SameRunOnDisk(run))
            {
                // A different owner, external stop or damaged file must not be overwritten.
                if (Alive()) return;
                StopProcess();
                cfg.enabled = false;
                cfg.ownerPid = 0;
                EndRun();
                Status();
                GuardNotice(T("配置或守护状态已变化。请重新打开 Pilot 检查，未自动重启。",
                    "Settings changed. Reopen Pilot to review them. No automatic restart."));
                return;
            }
            while (restarts.Count > 0 && Clock-restarts.Peek() >= 600000) restarts.Dequeue();
            if (!prefs.recoverMonitor || restarts.Count >= 3)
            {
                PauseFailedMonitor(prefs.recoverMonitor ?
                    T("守护进程反复退出，已暂停。请检查 Node.js 和脚本后重新启动。", "Repeated monitor exits. Check Node.js and scripts before restarting.") :
                    T("守护进程已退出，自动恢复已关闭。", "The monitor exited. Automatic recovery is off."));
                return;
            }
            restarting = true;
            restarts.Enqueue(Clock);
            RecoveryLog("MONITOR_RESTARTING");
            Process child = null;
            try
            {
                if (!StopProcess() || !SameRunOnDisk(run)) throw new InvalidOperationException();
                child = daemon = LaunchMonitor();
                for (int n = 0; n < 80; n++)
                {
                    await Task.Delay(50);
                    // Stop, exit, or a new manual run always wins a race with startup.
                    if (closing || !cfg.enabled || cfg.runId != run || child != daemon) return;
                    if (child.HasExited) break;
                    if (ReadPid() != child.Id) continue;
                    DaemonPidInfo registration;
                    try { registration = json.Deserialize<DaemonPidInfo>(File.ReadAllText(PidFile)); }
                    catch { continue; }
                    if (registration == null || registration.runId != run || registration.pid != child.Id ||
                        registration.parentPid != cfg.ownerPid) continue;
                    if (!SameRunOnDisk(run)) break;
                    lastCheck = Clock;
                    healthIssue = "";
                    nextRetry = 0;
                    RecoveryLog("MONITOR_RESTORED");
                    Notify(T("守护进程已自动恢复。", "Monitor restarted successfully."));
                    Note(T("守护已恢复，保留原有队列和暂停记录。", "Monitor restored. Queue and pauses preserved."));
                    return;
                }
            }
            catch (Exception) { /* Never expose environment paths or arguments in the log. */ }
            finally { restarting = false; }
            if (closing || !cfg.enabled || cfg.runId != run) return;
            // A live but unconfirmed process may be busy. Never start a competing worker.
            if (Alive())
            {
                PauseFailedMonitor(T("未能确认守护进程身份，已暂停。", "Monitor registration could not be verified. Monitoring paused."));
                return;
            }
            RecoveryLog("MONITOR_RETRY_FAILED");
            if (restarts.Count >= 3)
            {
                PauseFailedMonitor(T("守护恢复失败 3 次，已暂停。请检查 Node.js 和脚本。", "Three restart attempts failed. Check Node.js and scripts."));
                return;
            }
            nextRetry = Clock + (restarts.Count == 1 ? 5000 : 15000);
            healthIssue = "restart";
        }

        void MonitorHealth()
        {
            if (runSince <= 0 || !cfg.enabled || closing) return;
            if (Clock - checkpoint >= 60000) SaveSession();
            if (!Alive()) { healthIssue = "restart"; return; }
            string issue = healthIssue;
            try
            {
                var info = json.Deserialize<MonitorHeartbeat>(File.ReadAllText(Path.Combine(hooks,"ralph-health.json")));
                if (info.pid == daemon.Id && info.at >= runSince - 3000 && info.at <= Clock + 3000)
                {
                    lastCheck = info.at;
                    issue = info.code == "ok" ? "" : Stages.Contains(info.code) ? info.code : "inventory";
                }
            }
            catch { /* A brief gap while starting is expected. */ }
            if (Clock-lastCheck > 105000) issue = "silent";
            if (healthIssue != issue)
            {
                healthIssue = issue;
                Notify(issue == "" ? T("守护检查已恢复。","Monitor checks resumed.") : HealthText(issue));
            }
        }

        static string HealthText(string stage)
        {
            switch (stage)
            {
                case "restart": return T("守护进程已退出，正在尝试恢复。","The monitor exited. Retrying.");
                case "silent": return T("守护心跳超过 105 秒未更新。请检查后台进程，未重复发送。","No heartbeat for 105 seconds. Check the monitor. No extra prompt sent.");
                case "python": return T("找不到内置 Python，请用安装包修复。", "Bundled Python is missing. Run Setup to repair.");
                case "timeout": return T("读取对话超时，正在重试。","Thread check timed out. Retrying.");
                case "format": return T("对话快照格式异常，请检查 Codex 版本。","Unexpected thread data. Check the Codex version.");
                case "state": return T("守护记录读取失败，已保留原文件。","Cannot read monitoring state. Original file preserved.");
                case "queue": return T("队列检查失败，请检查本地记录或文件占用。","Queue check failed. Check for locked files.");
                case "owner": case "startup": return T("守护注册异常，请检查是否重复启动。","Check for another monitor instance.");
                default: return T("无法读取对话清单，稍后重试。","Thread inventory unavailable. Retrying.");
            }
        }
        void UpdateHealthLabel()
        {
            if (cfg.enabled && (restarting || healthIssue.Length != 0))
            {
                L("Status").Text = restarting || healthIssue == "restart" ? T("恢复中","Retrying") : T("检查异常","Check failed");
                L("Status").ToolTip = HealthText(restarting ? "restart" : healthIssue);
            }
            else L("Status").ToolTip = null;
            UpdateTray();
        }
    }
}
