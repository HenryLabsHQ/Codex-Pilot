using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace CodexRalphController
{
    internal sealed partial class Controller
    {
        bool renderingForce, pauseWired, scanning;
        long nextPauseScan, lastPauseScan;
        int scanGeneration;
        string scanHint, scanProblem;
        Task<Dictionary<string,string>> sidebarRead;
        internal Func<string[], Dictionary<string, string>> ReadSidebar;

        internal static bool ValidInterval(int seconds)
        {
            return seconds == 3 || seconds == 30;
        }

        void ResetPauseChecks()
        {
            ++scanGeneration;
            nextPauseScan = lastPauseScan = 0;
            scanHint = scanProblem = null;
        }

        void WirePauseChecks()
        {
            if (LocalDesktop) ReadSidebar = names => NativeContinue.ScanSidebar(names);
            var box = N<CheckBox>("ForceContinue");
            RoutedEventHandler changed = (s,e) => {
                if (renderingForce || !box.IsEnabled || !pauseWired) return;
                bool on = box.IsChecked == true;
                if (on != cfg.forceContinue) ApplyForce(on, cfg.forceIntervalSeconds, on && cfg.forceInterrupted);
                RenderPauseChecks();
            };
            box.Checked += changed;
            box.Unchecked += changed;
            Click("EditForce", EditForce);
            Click("CancelForce", CloseTools);
            Click("SaveForce", SaveForce);
            N<RadioButton>("ForceImmediate").Checked += (s,e) => TimingHint();
            N<RadioButton>("ForcePeriodic").Checked += (s,e) => TimingHint();
            pauseWired = true;
            if (poll) pulse.Tick += async (s,e) => {
                if (!cfg.forceContinue || !CanScan || scanning || ReadSidebar == null) return;
                long now = Clock;
                if (now >= lastPauseScan && now < nextPauseScan) return;
                nextPauseScan = now + cfg.forceIntervalSeconds * 1000L;
                lastPauseScan = now;
                await CheckPaused(true, null);
            };
            RenderPauseChecks();
        }

        bool CanScan
        {
            get { return cfg.enabled && ready && !readError && !starting && !closing && !installing &&
                !sending && !stopFailed && !preflighting && !Modal && !string.IsNullOrEmpty(cfg.runId); }
        }

        void RenderPauseChecks()
        {
            if (!pauseWired) return;
            var force = N<CheckBox>("ForceContinue");
            renderingForce = true;
            try { force.IsChecked = cfg.forceContinue; }
            finally { renderingForce = false; }
            force.IsEnabled = B("EditForce").IsEnabled = !starting && !preflighting && !installing && !closing;
            L("ForceLabel").Text = T("暂停后强制继续", "Force resume");
            string interval = string.Format(T("每 {0} 秒", "{0}s"), cfg.forceIntervalSeconds);
            L("ForceSummary").Text = interval + (cfg.forceInterrupted ? T("  ·  含手动中断", " · incl. stops") :
                T("  ·  仅异常暂停", " · faults only"));
            bool warn = cfg.forceContinue && cfg.enabled && !string.IsNullOrEmpty(scanProblem);
            Show("ForceAlert", warn);
            if (warn) L("ForceAlert").Text = scanProblem == "title" ?
                T("请展开 Codex 侧栏并检查同名对话。", "Expand the sidebar and check for duplicate titles.") :
                T("请保持一个 Codex 窗口可见。", "Keep one Codex window visible.");
            force.ToolTip = T("仅在守护期间检查已勾选对话。只点 Codex 的「继续」，不补发指令。",
                "While monitoring, only check selected threads. Use native Continue without sending a prompt.");
            B("EditForce").ToolTip = T("设置检查间隔和恢复范围", "Choose timing and scope") +
                (cfg.enabled && cfg.forceContinue && lastPauseScan > 0 ?
                    "\n" + T("上次检查 ", "Last check ") + LocalTime(lastPauseScan) + "  " + scanHint : "");
            AutomationProperties.SetName(force, L("ForceLabel").Text);
            AutomationProperties.SetName(B("EditForce"), T("强制继续设置", "Force resume settings") + " · " + L("ForceSummary").Text);
        }

        void EditForce()
        {
            if (Modal || starting || preflighting || installing || closing) return;
            Show("GroupsPage", false);
            Show("HealthPage", false);
            Show("ForcePage", true);
            Show("ToolOverlay", true);
            AutomationProperties.SetName(B("CloseTools"), T("关闭", "Close"));
            L("ToolTitle").Text = T("暂停后强制继续", "Force resume on pause");
            L("ForceHelp").Text = T("只在守护期间检查已勾选的对话。发现异常暂停时，临时切到对应对话，点一次 Codex 的「继续」，再切回原对话。",
                "Check selected threads while monitoring. If one appears paused, briefly open it, use Codex’s Continue once and return to the previous chat.");
            var immediate = N<RadioButton>("ForceImmediate");
            var periodic = N<RadioButton>("ForcePeriodic");
            immediate.Content = T("每 3 秒 · 快速", "3 seconds · Fast");
            periodic.Content = T("每 30 秒 · 省资源", "30 seconds · Efficient");
            immediate.IsChecked = cfg.forceIntervalSeconds == 3;
            periodic.IsChecked = !immediate.IsChecked;
            TimingHint();
            N<CheckBox>("ForceInterrupted").IsChecked = cfg.forceInterrupted;
            L("ForceInterruptedTitle").Text = T("也恢复手动中断", "Include manual stops");
            AutomationProperties.SetName(N<CheckBox>("ForceInterrupted"), L("ForceInterruptedTitle").Text);
            L("ForceWarning").Text = T("默认关闭。开启后，你在 Codex 里手动停止的任务也会尝试继续，包括暂停的单条队列。想让任务停下，请先取消勾选或停止守护。",
                "Off by default. This can restart a thread you stopped, including a single paused queue item. Deselect it or stop monitoring first to keep it stopped.");
            L("ForceFeedback").Text = T("跳过运行中、休眠、待审批和有草稿的对话。恢复任务可能消耗额度。",
                "Skip active or sleeping threads, approvals and drafts. Resuming may use quota.");
            B("SaveForce").Content = cfg.forceContinue ? T("保存设置", "Save settings") : T("保存并开启", "Save and enable");
            B("CancelForce").Content = T("取消", "Cancel");
            B("CloseTools").Focus();
        }

        void TimingHint()
        {
            bool immediate = N<RadioButton>("ForceImmediate").IsChecked == true;
            L("ForceTimingHint").Text = immediate ?
                T("更快发现暂停。正常运行时只检查侧栏，不切换对话。", "Detect pauses sooner. Active chats stay in place.") :
                T("适合长时间守护。比快速模式少做 90% 的定时检查。", "For longer sessions. Runs 90% fewer scheduled checks than Fast.");
        }

        void SaveForce()
        {
            int seconds = N<RadioButton>("ForceImmediate").IsChecked == true ? 3 : 30;
            if (ApplyForce(true, seconds, N<CheckBox>("ForceInterrupted").IsChecked == true)) CloseTools();
        }

        bool ApplyForce(bool enabled, int seconds, bool interrupted)
        {
            if (starting || installing || preflighting || closing || !ValidInterval(seconds)) return false;
            if (!Change(c => {
                c.forceContinue = enabled;
                c.forceIntervalSeconds = seconds;
                c.forceInterrupted = enabled && interrupted;
                foreach (var t in c.threads.Values)
                    if (t.pauseRequest != null && t.pauseRequest.automatic) t.pauseRequest = null;
            })) return false;
            ResetPauseChecks();
            Status();
            Note(!enabled ? T("已关闭强制继续", "Force resume off") :
                cfg.enabled ? T("强制继续已开启 · ", "Force resume on · ") + L("ForceSummary").Text :
                T("设置已保存，启动守护后生效", "Saved. Checks start when you start monitoring."));
            return true;
        }

        static bool RequestMatches(PauseRequest p, ThreadRow row, string run)
        {
            return p != null && p.run == run && p.turn == row.lastTurnId && p.status == row.status &&
                p.stamp == row.lastEventTime && p.activity == row.lastActivityAt && p.queueKey == (row.queueKey ?? "");
        }

        bool AwaitingCheck(ThreadRow r)
        {
            ThreadConfig t;
            if (!cfg.threads.TryGetValue(r.id, out t)) return false;
            var p = t.pauseRequest;
            return RequestMatches(p, r, cfg.runId) && p.until > Clock && p.key != r.pauseCheckKey;
        }

        internal bool CanCheckPause(ThreadRow r, bool automatic)
        {
            if (r == null || !Picked(r.id) || string.IsNullOrEmpty(r.lastTurnId) ||
                r.approvalRequired || r.queueUnknown || r.queueUnconfirmed || r.stopPhraseHit ||
                WaitingForQuota(r) || r.sleepUntil > Clock || AwaitingCheck(r) || NeedsSave(new[] { r.id })) return false;
            var t = cfg.threads[r.id];
            if (t.maxLoops > 0 && r.loopCount >= t.maxLoops) return false;
            if (r.queueWakeState == "checking" || r.queueWakeState == "waiting" || r.queueWakeState == "uncertain") return false;
            if (automatic && (!cfg.forceContinue || (r.pauseCheckAt > 0 &&
                Clock - r.pauseCheckAt < (r.queueWakeState == "busy" ? 8000 : 30000)))) return false;
            if (r.queued && (r.queueCount != 1 || string.IsNullOrEmpty(r.queueKey) ||
                (automatic && !cfg.forceInterrupted && !r.queueOwned))) return false;
            if (r.status == "aborted")
                return (!automatic || cfg.forceInterrupted) && r.lastEventType == "turn_aborted" &&
                    r.pauseReason == "interrupted" && (t.resumeInterruptedTurn != r.lastTurnId ||
                    t.resumeUntil <= Clock || t.resumeKey == r.resumeKey);
            return r.status == "running" && r.lastEventType == "task_started" && string.IsNullOrEmpty(r.pauseReason) &&
                r.lastActivityAt > 0 && Clock >= r.lastActivityAt && (!automatic || Clock - r.lastActivityAt >= 3000);
        }

        static bool CheckableNetwork(ThreadRow r)
        {
            return (r.networkError || r.nativeQuota) && CanResume(r) && r.pauseReason != "network_unconfirmed";
        }

        bool SameObservation(ThreadRow old, ThreadRow fresh)
        {
            return fresh != null && old.id == fresh.id && old.name == fresh.name && old.status == fresh.status &&
                old.lastTurnId == fresh.lastTurnId && old.lastEventTime == fresh.lastEventTime &&
                old.lastActivityAt == fresh.lastActivityAt && old.queued == fresh.queued && old.queueKey == fresh.queueKey &&
                old.pauseReason == fresh.pauseReason && old.resumeKey == fresh.resumeKey && Picked(fresh.id);
        }

        // One read-only pass over the sidebar. A lack of activity only schedules
        // verification. The daemon checks the exact event again before any UI action.
        internal async Task CheckPaused(bool automatic, string one)
        {
            if (!CanScan || scanning || ReadSidebar == null || (automatic && !cfg.forceContinue)) return;
            string run = cfg.runId;
            int generation = scanGeneration;
            var scope = (automatic ? rows.Where(r=>Picked(r.id)) :
                one != null ? rows.Where(r=>r.id == one && Picked(r.id)) : Filtered(true)).ToList();
            var candidates = scope.Where(r=>CanCheckPause(r, automatic) || (!automatic && CheckableNetwork(r) &&
                !NeedsSave(new[] {r.id}) && (string.IsNullOrEmpty(cfg.threads[r.id].resumeKey) ||
                    cfg.threads[r.id].resumeKey == r.resumeKey))).ToList();
            if (candidates.Count == 0)
            {
                scanHint = T("暂无可恢复项", "Nothing to resume");
                if (automatic && scanProblem != null) { scanProblem = null; RenderPauseChecks(); }
                if (!automatic) Note(T("没有可继续的任务。已跳过休眠、待确认、已完成或状态不明的对话。",
                    "Nothing to resume. Sleeping, blocked, finished or uncertain threads were skipped."));
                return;
            }
            scanning = true;
            try
            {
                if (!automatic) { Status(); Note(T("正在检查 Codex 中的暂停任务…", "Checking for paused tasks in Codex…")); }
                var titles = candidates.Select(r=>r.name).Distinct(StringComparer.Ordinal).ToArray();
                if (sidebarRead == null || sidebarRead.IsCompleted) sidebarRead = Task.Run(() => ReadSidebar(titles));
                else
                {
                    if (!automatic) Note(T("正在等 Codex 窗口响应", "Waiting for the Codex window."));
                    return;
                }
                if (await Task.WhenAny(sidebarRead, Task.Delay(4000)) != sidebarRead)
                {
                    scanHint = T("Codex 暂未响应，未执行恢复", "Codex did not respond. Skipped.");
                    if (automatic) scanProblem = "window";
                    if (!automatic && !closing) Note(scanHint);
                    return;
                }
                var scan = await sidebarRead;
                if (!CanScan || generation != scanGeneration || cfg.runId != run) return;
                var pending = candidates.Where(r=>scan.ContainsKey(r.name) && scan[r.name] == "check").ToList();
                int unavailable = candidates.Count(r=>!scan.ContainsKey(r.name) || scan[r.name] == "title");
                if (automatic) scanProblem = unavailable == 0 ? null : scan.Count == 0 ? "window" : "title";
                scanHint = unavailable > 0 ? T("请展开 Codex 侧栏并保持窗口可见", "Keep Codex and the sidebar visible") :
                    string.Format(T("已查 {0} 个，待核对 {1} 个", "Checked {0} · verifying {1}"), candidates.Count, pending.Count);
                if (pending.Count == 0)
                {
                    if (!automatic) Note(unavailable > 0 ? scanHint :
                        T("对话正在运行，已跳过，没有发送消息。", "Threads are active. Nothing sent."));
                    return;
                }
                if (!automatic && pending.Any(r=>r.status == "aborted" || r.queued))
                {
                    string names = string.Join("\n", pending.Take(10).Select(r=>"• " + r.name.Substring(0,Math.Min(55,r.name.Length))));
                    if (pending.Count > 10) names += "\n… " + pending.Count + T(" 个对话", " threads");
                    if (MessageBox.Show(Window, names + "\n\n" +
                        T("其中有已中断或已排队的任务，可能包含手动停止的对话。检查并继续以上对话一次吗？只点原生「继续」，可能消耗额度。",
                          "Includes interrupted or queued work, possibly a manual stop. Check and resume these threads once using native Continue? This may use quota."),
                        T("继续已暂停的任务", "Resume paused tasks"), MessageBoxButton.YesNo, MessageBoxImage.Question,
                        MessageBoxResult.No) != MessageBoxResult.Yes) return;
                }
                if (!CanScan || generation != scanGeneration || cfg.runId != run) return;
                var targets = pending.Select(old=>rows.FirstOrDefault(r=>SameObservation(old,r))).Where(r=>r != null &&
                    (CanCheckPause(r,automatic) || (!automatic && CheckableNetwork(r) && !NeedsSave(new[] {r.id})))).ToArray();
                if (targets.Length == 0)
                {
                    if (!automatic) Note(T("对话已变化，未重复操作", "Thread activity changed. No action taken."));
                    return;
                }
                if (!Change(c => {
                    foreach (var row in targets)
                    {
                        var t = c.threads[row.id];
                        if (CheckableNetwork(row))
                        {
                            t.resumeKey = Guid.NewGuid().ToString("N");
                            t.resumeErrorTurn = row.lastTurnId;
                            t.confirmQuotaTurn = t.resumeInterruptedTurn = null;
                            continue;
                        }
                        t.pauseRequest = new PauseRequest {
                            key = Guid.NewGuid().ToString("N"), run = run, turn = row.lastTurnId, status = row.status,
                            activity = row.lastActivityAt, stamp = row.lastEventTime, queueKey = row.queueKey ?? "",
                            until = Clock + 120000, automatic = automatic
                        };
                    }
                })) return;
                lastInventory = 0;
                if (!automatic) Note(string.Format(T("已请求核对 {0} 个对话，跳过 {1} 个。启动结果见运行日志。",
                    "Checking {0} threads, skipped {1}. See Activity for confirmation."), targets.Length, scope.Count - targets.Length));
            }
            catch
            {
                scanHint = T("暂时读不到 Codex 窗口", "Codex window unavailable");
                if (automatic) scanProblem = "window";
                if (!automatic) Note(scanHint);
            }
            finally
            {
                scanning = false;
                if (!closing)
                {
                    if (!automatic) Status();
                    else { RenderPauseChecks(); Header(); UpdateBatchWake(); }
                }
            }
        }
    }
}
