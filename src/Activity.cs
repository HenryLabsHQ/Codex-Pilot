using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace CodexRalphController
{
    internal sealed partial class Controller
    {
        bool rawLog;
        int sends, recovered, completed, failures;
        static readonly Regex Entry = new Regex(
            @"^\[(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)\] ([A-Z_]+)(?: session=([0-9a-f]{12}))?(.*)$");
        static string LabelId(string thread)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(thread)),0,6)
                    .Replace("-","").ToLowerInvariant();
        }
        static string Describe(string action, string detail)
        {
            switch (action)
            {
                case "PAUSE_NETWORK_WAIT": return T("连接中断，等待原地继续", "Disconnected · waiting to resume");
                case "PAUSE_NETWORK_CHECK": return T("连接反复中断，每 5 分钟复查", "Repeated disconnects · checking every 5 min");
                case "PAUSE_NETWORK_OFFLINE": return T("网络离线，稍后再检查", "Offline · checking later");
                case "PAUSE_NETWORK_WINDOW": return T("请保持 Codex 窗口打开", "Keep Codex open and visible");
                case "PAUSE_NETWORK_BUSY": return T("正在输入或有草稿，暂不切换", "Waiting for an idle, empty composer");
                case "PAUSE_NETWORK_TITLE": return T("请展开侧栏，确认对话名称唯一", "Show the sidebar and use unique chat names");
                case "PAUSE_NETWORK_BUTTON": return T("未找到对应的「继续」按钮，将复查", "Continue unavailable · checking again");
                case "PAUSE_NETWORK_CHANGED": return T("对话状态变化，稍后复查", "Thread changed · checking again");
                case "PAUSE_NETWORK_STARTING": return T("已点击原生「继续」，等待运行确认", "Clicked Continue · awaiting activity");
                case "PAUSE_NETWORK_UNCONFIRMED": return T("恢复未确认，已暂停以免重复", "Resume unconfirmed · no repeat click");
                case "PAUSE_NETWORK_LIMIT": return T("网络连续失败 3 次，等待你恢复", "Three retries failed · manual review");
                case "NETWORK_RESUMED": return T("网络暂停后已恢复运行", "Resumed after a connection failure");
                case "QUOTA_NATIVE_RETRY": return T("额度暂停后尝试原生继续", "Quota retry via native Continue");
                case "QUOTA_NATIVE_RESUMED": return T("额度暂停后已恢复运行", "Resumed after a usage limit");
                case "NETWORK_FAILED_AGAIN": return T("恢复后再次中断", "Connection failed again");
                case "NETWORK_CHANGED": return T("对话状态已变化", "Conversation changed");
                case "QUEUE_STARTED": return T("已确认新一轮运行", "New turn confirmed");
                case "QUEUE_CHANGED": return T("排队后状态已变化，请查看对话", "Thread changed after queueing");
                case "QUEUE_VISITED": return T("已打开对话，等待原队列启动", "Opened thread · checking queue");
                case "QUEUE_WAITING": return T("排队未启动，未重复发送", "Still queued · no duplicate sent");
                case "QUEUE_BLOCKED": return T("未能唤醒，请查看对话状态", "Wake blocked · check thread status");
                case "QUEUE_UNCONFIRMED": return T("启动未确认，未重复发送", "Start unconfirmed · no resend");
                case "RESUME_REQUESTED": return T("已点原生「继续」，等待新一轮", "Continue clicked · awaiting a new turn");
                case "PAUSE_RESUMED": return T("已确认暂停的对话重新运行", "Paused thread resumed");
                case "RESUME_UNCONFIRMED": return T("继续结果未确认，已阻止重复点击", "Resume unconfirmed · repeat clicks blocked");
                case "RESUME_SKIPPED":
                    switch (detail.Trim())
                    {
                        case "code=10": return T("请保持一个 Codex 窗口可见", "Keep one Codex window visible");
                        case "code=11": return T("正在输入或有草稿，已跳过", "Typing or draft detected · skipped");
                        case "code=12": return T("请检查对话重名或展开侧栏", "Check titles and expand the sidebar");
                        case "code=13": return T("没有可用的原生「继续」，已跳过", "No native Continue available · skipped");
                        case "code=15": return T("离线，已跳过本次恢复", "Offline · resume skipped");
                        case "code=17": return T("对话活跃或有待处理操作，已跳过", "Active or blocked · skipped");
                        default: return T("对话或守护设置已变化，已跳过", "Thread or settings changed · skipped");
                    }
                case "INTERRUPT_REQUESTED": return T("已按确认继续一次，等待运行", "One-time resume requested");
                case "INTERRUPT_RESUMED": return T("已确认中断的对话恢复运行", "Interrupted thread resumed");
                case "QUEUE_CONTINUE":
                    if (detail.Contains("recovery=proxy")) return T("代理恢复，已提交一次续跑", "Proxy available · retry queued");
                    if (detail.Contains("recovery=confirmed")) return T("手动确认额度，已重试", "User confirmed availability · retry queued");
                    if (detail.Contains("recovery=reset")) return T("已到重置时间，已重试", "Reset due · retry queued");
                    if (detail.Contains("recovery=manual")) return T("手动重试已排队", "Manual retry queued");
                    return T("续跑已排队，等待启动", "Follow-up queued · awaiting start");
                case "BLOCK_CONTINUE": return T("已通过 Stop 钩子续跑", "Continued via Stop hook");
                case "PAUSE_COMPLETED": return T("检测到任务完成，已暂停", "Marked complete · paused");
                case "PAUSE_QUOTA": return T("达到使用上限，等待恢复", "Usage limit · waiting");
                case "PAUSE_INTERRUPTED": return T("已中断，未自动重启", "Interrupted · no restart");
                case "PAUSE_STOP_PHRASE": return T("收到停止暗号", "Stop phrase matched");
                case "PAUSE_STALLED": return T("连续多轮无进展，已暂停", "Repeated replies · paused");
                case "PAUSE_MAX_LOOPS": return T("已达轮数上限", "Turn limit reached");
                case "PAUSE_NEEDS_INPUT": return T("等待你的回复或确认", "Waiting for input or approval");
                case "PAUSE_QUEUE_FAILED": case "QUEUE_FAILED": return T("提交未确认，请先检查队列", "Unconfirmed submission · check queue");
                case "PILOT_INTERRUPTED": return T("上次守护异常结束，重新打开后保持暂停", "Unclean exit detected · monitoring stays off");
                case "PILOT_FAULT_MEMORY": return T("守护时内存不足", "Out of memory during monitoring");
                case "PILOT_FAULT_APPLICATION": return T("主程序遇到异常", "Application error");
                case "PILOT_WINDOWS_EXIT": return T("Windows 会话结束", "Windows session ended");
                case "PILOT_UPDATE_EXIT": return T("为安装更新退出", "Closed to update");
                case "PILOT_CLEAN_EXIT": return T("正常退出", "Pilot closed normally");
                case "DAEMON_STARTED": return T("守护进程启动", "Monitor started");
                case "DAEMON_STOPPED": case "MONITOR_STOPPED": return T("守护已停止", "Monitoring stopped");
                case "DAEMON_CHECK_RECOVERED": return T("检查恢复正常", "Checks resumed");
                case "MONITOR_RESTARTING": return T("进程退出，尝试恢复", "Monitor exited · restarting");
                case "MONITOR_RESTORED": return T("守护进程已恢复", "Monitor restarted");
                case "MONITOR_PAUSED": return T("未能恢复守护，已暂停", "Monitoring paused after exit");
                case "MONITOR_RETRY_FAILED": return T("恢复失败，稍后重试", "Restart failed · retry scheduled");
                case "DAEMON_CHECK_FAILED":
                    var m = Regex.Match(detail, @"\bstage=([a-z]+)");
                    return m.Success ? HealthText(m.Groups[1].Value) : T("守护检查异常，旧记录未提供原因", "Monitor check failed · no details recorded");
                case "CANCELLED": return T("已取消待发指令", "Pending follow-up cancelled");
                default: return action;
            }
        }
        static bool Attention(ThreadRow row)
        {
            string code = Condition(row);
            return row.queueUnknown || (code != "running" && code != "sleep" && code != "idle" &&
                code != "queued" && code != "completed" && code != "stop_phrase");
        }
        internal string Dashboard(string history, string empty)
        {
            DrawTime();
            var names = new Dictionary<string, string>();
            foreach (var row in rows) names[LabelId(row.id)] = row.name;
            var lines = new List<string>();
            sends = recovered = completed = failures = 0;
            var now = DateTime.Now;
            foreach (string line in history.Split('\n'))
            {
                var m = Entry.Match(line.TrimEnd());
                DateTime when;
                if (!m.Success || !DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out when)) continue;
                string action = m.Groups[2].Value, detail = m.Groups[4].Value, name;
                if (when >= now.AddHours(-24) && when <= now)
                {
                    if (action == "QUEUE_CONTINUE" || action == "BLOCK_CONTINUE") sends++;
                    if (action == "QUOTA_NATIVE_RETRY") recovered++;
                    if (action == "QUEUE_CONTINUE" && (detail.Contains("recovery=proxy")
                        || detail.Contains("recovery=reset") || detail.Contains("recovery=confirmed"))) recovered++;
                    if (action == "PAUSE_COMPLETED") completed++;
                    if (action == "DAEMON_CHECK_FAILED" || action == "QUEUE_FAILED" || action == "MONITOR_RETRY_FAILED") failures++;
                }
                if (!names.TryGetValue(m.Groups[3].Value, out name)) name = m.Groups[3].Length > 0 ?
                    T("其他对话","Other thread") : "Pilot";
                if (name.Length > 34) name = name.Substring(0,33) + "…";
                lines.Add(rawLog ? line.TrimEnd() : when.ToString("MM-dd HH:mm:ss") + "    " +
                    name + "   ·   " + Describe(action, detail));
            }
            L("RunsLabel").Text = T("续跑提交", "Submitted");
            L("RunsMetric").Text = sends.ToString("N0");
            L("RecoveredLabel").Text = T("限额重试", "Quota retries");
            L("RecoveredMetric").Text = recovered.ToString("N0");
            L("DoneLabel").Text = T("判定完成", "Marked done");
            L("DoneMetric").Text = completed.ToString("N0");
            L("HistoryTitle").Text = rawLog ? T("原始日志", "Raw log") : T("最近动态", "Recent activity");
            B("RawLog").Content = rawLog ? T("查看摘要", "Show summary") : T("原始日志", "Raw log");
            B("RawLog").MinWidth = Language.English ? 128 : 88;
            var selected = rows.Where(r => Picked(r.id)).ToList();
            int issues = selected.Count(Attention);
            L("WatchSummary").Text = string.Format(T("已选 {0}   ·   运行 {1}   ·   休眠 {2}   ·   需查看 {3}",
                "{0} selected   ·   {1} running   ·   {2} sleeping   ·   {3} to review"),
                selected.Count, selected.Count(r => Condition(r) == "running"), selected.Count(r => Condition(r) == "sleep"), issues);
            string detailText = selected.Count == 0 ? T("勾选左侧对话后，点击启动守护。", "Select threads, then start monitoring.") :
                !cfg.enabled ? T("守护已关闭。对话状态来自 Codex，Pilot 不会自动发送指令。",
                    "Monitoring is off. Thread status comes from Codex. Pilot will not send follow-ups.") :
                T("守护已开启。遇到中断或审批时会等待你处理。", "Monitoring is on. Interruptions and approvals stay under your control.");
            if (issues > 0)
            {
                var reasons = selected.Where(Attention).OrderByDescending(Stale).Select(r =>
                    (r.name.Length > 26 ? r.name.Substring(0,25) + "…" : r.name) + "   ·   " +
                    (r.queueUnknown ? T("队列不可读，暂不续跑", "Queue unreadable · waiting") : StateText(r)));
                detailText = string.Join("\n", reasons);
            }
            if (healthIssue.Length != 0) detailText = HealthText(healthIssue) + "\n" + detailText;
            if (readError) detailText = T("读取对话失败。请检查 Python 和 Codex 数据目录。", "Cannot read threads. Check Python and the Codex profile.");
            L("Diagnostic").Text = detailText;
            L("Diagnostic").ToolTip = detailText;
            L("LogFooter").Text = T("时长为本次或上次守护，其余统计取自近 24 小时的本机日志。最多显示 120 条。",
                "Time is per session. Counts cover retained events in the last 24 hours. Up to 120 entries shown.");
            return lines.Count == 0 ? empty : string.Join("\n", lines.Skip(Math.Max(0,lines.Count-120)));
        }
        internal string ReportBody()
        {
            // Deliberate allowlist. Never include raw errors, paths, titles, IDs, configuration or log lines.
            return T("### 遇到的问题\n请描述现象和预期结果，勿粘贴密钥或私人信息。\n\n### 复现步骤\n1. \n\n### 匿名诊断",
                "### What happened?\nDescribe the problem and expected result. Omit private data and secrets.\n\n### Steps\n1. \n\n### Diagnostics")
                + "\n- Codex Pilot " + Updates.Current + "\n- Windows x64, build " + Environment.OSVersion.Version.Build
                + "\n- Monitoring: " + (cfg.enabled ? "on" : "off") + "\n- Selected: " + rows.Count(r=>Picked(r.id))
                + "\n- Needs review: " + rows.Count(r=>Picked(r.id) && Attention(r))
                + "\n- 24h follow-ups / quota retries / errors: " + sends + " / " + recovered + " / " + failures
                + "\n- Monitor: " + (readError ? "inventory" : !cfg.enabled ? "off" :
                    Stages.Contains(healthIssue) || healthIssue == "silent" || healthIssue == "restart" ? healthIssue : "active");
        }
        void Report()
        {
            RefreshLogs();
            try
            {
                string url = "https://github.com/HenryLabsHQ/Codex-Pilot/issues/new?body=" + Uri.EscapeDataString(ReportBody());
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch
            {
                string msg = T("未能打开浏览器，请从项目主页进入 Issues。", "Could not open the browser. Open Issues on the project page.");
                L("SettingsFeedback").Text = L("LogFooter").Text = msg;
            }
        }
    }
}
