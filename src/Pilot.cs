using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace CodexRalphController
{
    internal sealed partial class Controller
    {
        bool sortByUsage;
        string usageSignature;
        static string T(string chinese, string english)
        {
            return Language.English ? english : chinese;
        }

        void WirePilot()
        {
            B("Lang").Content = T("EN", "中文");
            Click("Lang", ToggleLanguage);
            B("LoadOlder").Click += async (s, e) =>
            {
                if (refreshing || closing) return;
                B("LoadOlder").IsEnabled = false;
                int previous = listLimit;
                listLimit += 40;
                await Refresh(true);
                if (readError) listLimit = previous;
                if (!closing) B("LoadOlder").IsEnabled = true;
            };
            Click("ThreadUsage", () => N<RadioButton>("UsageTab").IsChecked = true);
            Click("SortUsage", () => { sortByUsage = !sortByUsage; UpdateUsage(); });
            Click("ResumeThread", async () => {
                var row = rows.FirstOrDefault(r=>r.id == current);
                if (row != null && row.status == "running") await CheckPaused(false, row.id);
                else ResumeThread();
            });
            N<RadioButton>("UsageTab").Checked += (s, e) =>
            {
                Show("LogPage", false);
                Show("EditorPage", false);
                Show("UsagePage", true);
                UpdateUsage();
            };
            var smart = N<CheckBox>("SmartStop");
            smart.IsChecked = cfg.autoComplete;
            smart.Click += (s, e) =>
            {
                if (!Change(c => c.autoComplete = smart.IsChecked == true))
                    smart.IsChecked = cfg.autoComplete;
                else Note(cfg.autoComplete ? T("已开启完成判断", "Completion detection enabled") :
                    T("已关闭完成判断，空转保护仍然生效", "Completion detection off. Stall protection stays on."));
            };
            SafetyHint();
            Window.SizeChanged += (s, e) =>
            {
                bool compact = Window.ActualWidth < 1090;
                Show("StatusPill", !compact);
                foreach (string key in new[] {"ConfigTab", "LogsTab", "UsageTab"})
                    N<RadioButton>(key).Width = compact ? 89 : 101;
            };
        }

        void SafetyHint()
        {
            L("StallHint").Text = string.Format(T("连续 {0} 轮无进展暂停", "Pause after {0} stalled turns"), cfg.stallLimit);
            L("StallHint").ToolTip = T("限额后等待重置。设置中可选择在本机代理恢复后重试一次。",
                "Wait for the reset after a usage limit. Settings can allow one retry when your local proxy recovers.");
        }

        void ToggleLanguage()
        {
            if (Modal) return;
            Language.Set(!Language.English);
            GroupMenu();
            B("Lang").Content = T("EN", "中文");
            // Re-measure after switching languages in a compact window.
            B("Apply").Content = new TextBlock { Text = (string)Window.FindResource("Text039") };
            // Only refresh interface labels. User prompts, selections and drafts stay intact.
            SetTheme(dark, false);
            HideGuardNotice();
            activeSignature = null;
            usageSignature = null;
            EditorMeta();
            Header();
            Status();
            RenderRows();
            UpdateUsage();
            SafetyHint();
            Hint();
            RenderSettings();
            if (N<RadioButton>("LogsTab").IsChecked == true) RefreshLogs();
            B("Expand").ToolTip = large ? T("收起编辑区 (Esc)", "Collapse editor (Esc)") : T("展开编辑区", "Expand editor");
            L("LogFooter").Text = T("最近 120 条记录，仅保存在本机。分享前请检查会话名称和内容。",
                "The last 120 local entries. Check for sensitive details before sharing.");
            try
            {
                Directory.CreateDirectory(home);
                File.WriteAllText(Path.Combine(home, "ralph-language.txt"), Language.English ? "en" : "zh");
            }
            catch { Note(T("语言偏好未能保存", "Language preference could not be saved.")); }
        }

        static long ResetAt(ThreadRow r)
        {
            return Math.Max(r.pauseUntil, r.quotaResetAt);
        }

        static bool WaitingForQuota(ThreadRow r)
        {
            if (r.pauseReason == "queue_failed" && ResetAt(r) <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                return false;
            return r.quotaLimited || r.pauseReason == "quota" || r.status == "limited";
        }

        static string PauseLabel(ThreadRow r)
        {
            if (r.status == "aborted")
            {
                if (r.queueUnknown) return T("已中断 · 队列不可读", "Interrupted · queue unavailable");
                if (r.queueWakeState == "checking") return T("正在核对中断的对话", "Checking interruption");
                if (r.queueWakeState == "waiting" || r.queueWakeState == "uncertain")
                    return T("已请求继续 · 请查看 Codex", "Resume requested · check Codex");
                if (!string.IsNullOrEmpty(r.queueWakeState))
                    return T("仍已中断 · 请在 Codex 继续", "Still interrupted · check Codex");
                if (r.queued && (r.queueCount != 1 || string.IsNullOrEmpty(r.queueKey)))
                    return T("已中断 · 请在 Codex 查看队列", "Interrupted · review queue in Codex");
                return r.queued ? T("已中断 · 队列暂停", "Interrupted · queue paused") : T("已中断", "Interrupted");
            }
            if (r.pauseReason == "network_unconfirmed") return T("恢复未确认，请查看", "Resume unconfirmed");
            if (r.pauseReason == "network_starting") return T("已点继续，等待运行", "Continue clicked · checking");
            if (r.recoveryOnly && r.quotaLimited && !r.networkRecovery)
                return T("额度暂停，原生恢复已关", "Usage limit · native recovery off");
            if (WaitingForQuota(r) && !r.nativeQuota)
            {
                if (r.proxyRecovered) return T("代理已恢复，准备重试", "Proxy active · retry pending");
                long time = ResetAt(r);
                if (time <= 0 || time > 253402214400000L)
                    return T("额度待恢复", "Quota paused");
                if (time <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                    return T("已到重置时间", "Reset due");
                return T("额度重置 ", "Reset ") + LocalTime(time) + "  ·  " + Duration(time - Clock);
            }
            if (r.approvalRequired) return T("等待确认", "Approval needed");
            if (((r.status == "error" && r.networkError) || r.nativeQuota) &&
                (string.IsNullOrEmpty(r.pauseReason) || r.pauseReason == "quota" || r.pauseReason.StartsWith("network_", StringComparison.Ordinal)))
            {
                string status = r.errorStatus > 0 ? " " + r.errorStatus : "";
                if (r.queueUnknown) return T("队列不可读，等待检查", "Queue unavailable");
                if (!r.networkRecovery && !r.nativeQuota) return T("连接中断，自动恢复已关", "Disconnected · recovery off") + status;
                switch (r.pauseReason)
                {
                    case "network_wait":
                        long left = r.pauseUntil - Clock;
                        return (r.nativeQuota ? T("额度恢复重试", "Quota retry") : T("网络暂停", "Disconnected") + status) + " · " + (left > 0 ?
                            Duration(left) + T(" 后继续", " until retry") : T("准备继续", "Resuming"));
                    case "network_check":
                        return T("等待网络复查 · ", "Next network check · ") + Duration(r.pauseUntil - Clock);
                    case "network_window": return T("请打开 Codex 窗口", "Open the Codex window");
                    case "network_busy": return T("等待输入结束或清空草稿", "Waiting for an empty composer");
                    case "network_title": return T("请展开侧栏并检查重名", "Check sidebar and duplicate names");
                    case "network_button": return T("等待原生「继续」按钮", "Waiting for Continue");
                    case "network_offline": return T("离线，等待网络", "Offline · waiting for network");
                    case "network_changed": return T("对话状态变化，稍后复查", "Rechecking thread state");
                    case "network_limit": return T("连续 3 次失败，已暂停", "Paused after 3 retries");
                    default: return r.nativeQuota ? T("额度恢复，等待原生继续", "Quota cleared · waiting for Continue") :
                        T("网络暂停", "Disconnected") + status + T(" · 启动守护可恢复", " · start monitor to retry");
                }
            }
            switch (r.pauseReason)
            {
                case "completed": return T("任务已完成", "Completed");
                case "needs_input": return T("等待输入", "Needs input");
                case "stalled": return T("无进展，已暂停", "Stalled");
                case "max_loops": return T("已达轮数上限", "Turn limit");
                case "stop_phrase": return T("已收到停止暗号", "Stop phrase");
                case "queue_failed": return T("提交失败，已暂停", "Queue failed");
                case "interrupted": return T("已中断", "Interrupted");
                default: return "";
            }
        }

        static bool CanResume(ThreadRow row)
        {
            if (row == null || row.queueUnknown || row.approvalRequired || row.status == "running") return false;
            if (row.status == "aborted")
                return row.pauseReason == "interrupted" && !string.IsNullOrEmpty(row.lastTurnId) &&
                    !row.stopPhraseHit && !row.quotaLimited && row.queueWakeState != "checking" &&
                    row.queueWakeState != "waiting" && row.queueWakeState != "uncertain" &&
                    (!row.queued || (row.queueCount == 1 && !string.IsNullOrEmpty(row.queueKey)));
            if (row.queued) return false;
            if (WaitingForQuota(row) && !row.nativeQuota) return !row.recoveryOnly && row.pauseReason == "quota" && !row.proxyRecovered &&
                (ResetAt(row) == 0 || ResetAt(row) > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if ((row.status == "error" && row.networkError) || row.nativeQuota)
                return (row.nativeQuota || row.networkRecovery) && !string.IsNullOrEmpty(row.lastTurnId) &&
                    !string.IsNullOrEmpty(row.pauseReason) && row.pauseReason.StartsWith("network_", StringComparison.Ordinal)
                    && row.pauseReason != "network_starting";
            if (row.recoveryOnly) return false;
            return row.pauseReason == "completed" || row.pauseReason == "needs_input" ||
                row.pauseReason == "stalled" || row.pauseReason == "queue_failed";
        }

        void ResumeThread()
        {
            var row = rows.FirstOrDefault(x => x.id == current);
            if (!CanResume(row) || !ready || sending || !cfg.enabled || !Picked(current)) return;
            if (NeedsSave(new[] { current })) { Note(T("请先保存指令", "Save the prompt first.")); return; }
            bool interrupted = row.status == "aborted";
            string run = cfg.runId;
            if (interrupted)
            {
                var choice = cfg.threads[current];
                if (choice.maxLoops > 0 && row.loopCount >= choice.maxLoops)
                { Note(T("已达轮数上限", "Turn limit reached.")); return; }
                var text = row.queued ?
                    T("只恢复这个对话里已暂停的一条排队消息吗？不会再发一条指令。", "Resume the one paused message in this thread? No new prompt will be sent.") :
                    T("只对这个已中断的对话点一次 Codex 的「继续」吗？不会发送模板。", "Click Continue once for this interrupted thread? No template will be sent.");
                if (MessageBox.Show(Window, row.name + "\n\n" + text + "\n" +
                    T("恢复后会继续执行任务，可能消耗额度。", "Resuming can use your quota."),
                    T("仅恢复一次", "Resume once"), MessageBoxButton.YesNo, MessageBoxImage.Question,
                    MessageBoxResult.No) != MessageBoxResult.Yes) return;
                var latest = rows.FirstOrDefault(x => x.id == current);
                if (!CanResume(latest) || latest.id != row.id || latest.status != "aborted" ||
                    latest.lastTurnId != row.lastTurnId || latest.queued != row.queued || latest.queueKey != row.queueKey ||
                    cfg.runId != run || !cfg.enabled || !Picked(current) || !ready || sending || closing) return;
            }
            bool quota = WaitingForQuota(row) && !row.nativeQuota;
            if (quota)
            {
                string question = ResetAt(row) > 0 ?
                    T("尚未到预计重置时间。", "The estimated reset is still ahead. ") :
                    T("没有可用的重置时间。", "No reset time was reported. ");
                if (MessageBox.Show(Window, question +
                    T("如果你已确认服务恢复，现在向这个对话发送一次已保存的续跑指令吗？",
                      "If service is available again, send the saved prompt once to this thread?"),
                    T("重试一次", "Retry once"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                var latest = rows.FirstOrDefault(x => x.id == current);
                if (latest == null || latest.id != row.id || !CanResume(latest) || !WaitingForQuota(latest) ||
                    latest.lastTurnId != row.lastTurnId || ResetAt(latest) != ResetAt(row) ||
                    !cfg.enabled || !Picked(current) || !ready || sending || closing) return;
            }
            if (Change(c => {
                var target = c.threads[current];
                target.resumeKey = Guid.NewGuid().ToString("N");
                target.resumeInterruptedTurn = interrupted ? row.lastTurnId : null;
                target.resumeQueueKey = interrupted ? row.queueKey ?? "" : null;
                target.resumeRun = interrupted ? run : null;
                target.resumeUntil = interrupted ? Clock + 45000 : 0;
                target.resumeErrorTurn = row.networkError || row.nativeQuota ? row.lastTurnId : null;
                target.confirmQuotaTurn = quota ? row.lastTurnId : null;
                target.confirmQuotaUntil = quota ? ResetAt(row) : 0;
            }))
            {
                B("ResumeThread").IsEnabled = false;
                Note(T("已请求恢复，守护进程会重新检查当前对话", "Resume requested. The monitor will check this thread again."));
            }
        }

        static string Count(long? n)
        {
            return n.HasValue ? n.Value.ToString("N0", CultureInfo.InvariantCulture) : "—";
        }
        static string Compact(long? n)
        {
            if (!n.HasValue || n.Value < 1000000) return Count(n);
            return (n.Value / 1000000.0).ToString("0.##", CultureInfo.InvariantCulture) + "M";
        }
        static string UsageDetails(ThreadRow row)
        {
            return T("累计 Token   ", "Total tokens   ") + Count(row.totalTokens) + "\n" +
                T("输入   ", "Input   ") + Count(row.inputTokens) + T("   ·   含缓存 ", "   ·   incl. cached ") + Count(row.cachedInputTokens) + "\n" +
                T("输出   ", "Output   ") + Count(row.outputTokens) + T("   ·   含推理 ", "   ·   incl. reasoning ") + Count(row.reasoningOutputTokens) + "\n" +
                T("最近一次   ", "Last call   ") + Count(row.lastTokens);
        }

        void UpdateThreadInfo(ThreadRow r)
        {
            Show("ThreadUsage", r != null);
            Show("WakeOne", true);
            Show("ResumeThread", false);
            if (r == null) return;
            B("ThreadUsage").Content = r.totalTokens.HasValue ? Compact(r.totalTokens) + " tokens" : T("暂无用量", "No usage data");
            B("ThreadUsage").ToolTip = UsageDetails(r);
            L("ThreadMeta").ToolTip = L("ThreadMeta").Text;
            bool inspect = cfg.enabled && Picked(r.id) && r.status == "running" && !r.approvalRequired &&
                !Sleeping(r) && !r.queueUnknown && !r.quotaLimited && !string.IsNullOrEmpty(r.lastTurnId);
            bool resume = cfg.enabled && Picked(r.id) && (CanResume(r) || inspect);
            Show("ResumeThread", resume);
            if (resume)
            {
                Show("WakeOne", false);
                B("ResumeThread").Content = inspect ? T("检查并继续", "Check & resume") : r.status == "aborted" ?
                    (r.queued ? T("恢复原队列", "Resume queue") : T("继续一次", "Resume once")) :
                    r.networkError || r.nativeQuota ? T("原地继续", "Continue") :
                    WaitingForQuota(r) ? T("重试一次", "Retry once") : T("恢复守护", "Resume");
                B("ResumeThread").ToolTip = inspect ? T("核对这条对话的实际状态。只有暂停且能继续时才会操作。",
                    "Check this chat in Codex. Only act if it is paused and Continue is available.") : r.status == "aborted" ?
                    T("只在你确认后恢复当前对话一次，不会重复发送指令。", "Resume this thread once after confirmation, without resending.") :
                    r.networkError || r.nativeQuota ?
                    T("重新检查并点击 Codex 的「继续」，不会发送模板。", "Check again and use Continue without sending a prompt.") : null;
                var key = cfg.threads[r.id].resumeKey;
                B("ResumeThread").IsEnabled = ready && !sending && !scanning && !AwaitingCheck(r) &&
                    (inspect ? CanCheckPause(r,false) : (string.IsNullOrEmpty(key) || r.resumeKey == key ||
                    (r.status == "aborted" && cfg.threads[r.id].resumeUntil <= Clock)));
                ToolTipService.SetShowOnDisabled(B("ResumeThread"), true);
            }
            bool limit = WaitingForQuota(r);
            if (r.status == "error") Show("WakeOne", false);
            if (limit || r.status == "error" || r.status == "aborted" || r.approvalRequired || (cfg.enabled && Picked(r.id)))
            {
                B("WakeOne").IsEnabled = false;
                B("WakeOne").ToolTip = r.status == "aborted" ?
                    T("勾选并启动守护后，可单独确认继续一次。", "Select and monitor this thread to confirm a one-time resume.") :
                    cfg.enabled && Picked(r.id) && string.IsNullOrEmpty(PauseLabel(r))
                    ? T("已由守护接管，避免重复发送", "Already monitored. Stop monitoring before a manual wake.")
                    : StateText(r);
            }
        }

        static long? SumKnown(IEnumerable<ThreadRow> items, Func<ThreadRow, long?> selector)
        {
            var known = items.Select(selector).Where(x => x.HasValue && x.Value >= 0).ToList();
            if (known.Count == 0) return null;
            decimal sum = known.Sum(n => (decimal)n.Value);
            return sum > long.MaxValue ? (long?)null : (long)sum;
        }
        void ShowMetric(string name, long? value)
        {
            L(name).Text = Compact(value);
            L(name).ToolTip = Count(value);
        }

        void UpdateUsage()
        {
            if (N<RadioButton>("UsageTab").IsChecked != true) return;
            var list = Filtered(false);
            if (sortByUsage) list = list.OrderByDescending(r => r.totalTokens ?? -1).ToList();
            var sig = (sortByUsage ? "s" : "t") + string.Join("|", list.Select(r =>
                r.id + ":" + r.name + ":" + StateText(r) + ":" + UsageDetails(r)));
            if (usageSignature == sig) return;
            usageSignature = sig;
            var box = N<StackPanel>("UsageRows");
            var scroller = N<ScrollViewer>("UsageScroll");
            double previous = scroller.VerticalOffset;
            box.Children.Clear();
            Show("NoUsage", list.Count == 0);
            L("UsageSubtitle").Text = string.Format(T("当前列表中 {0} / {1} 个对话有用量记录", "Usage available for {0} of {1} visible threads"),
                list.Count(r => r.totalTokens.HasValue), list.Count);
            B("SortUsage").Content = sortByUsage ? T("按最近更新", "Most recent") : T("按用量排序", "Most tokens");
            ShowMetric("TotalCount", SumKnown(list, r => r.totalTokens));
            ShowMetric("InputCount", SumKnown(list, r => r.inputTokens));
            ShowMetric("CachedCount", SumKnown(list, r => r.cachedInputTokens));
            ShowMetric("OutputCount", SumKnown(list, r => r.outputTokens));
            double max = list.Select(r => r.totalTokens ?? 0L).DefaultIfEmpty(0L).Max();
            foreach (var item in list)
            {
                var row = item;
                var wrap = new Border { Padding = new Thickness(12, 9, 12, 10), Cursor = Cursors.Hand,
                    ToolTip = row.name + "\n" + UsageDetails(row), Focusable = true, CornerRadius = new CornerRadius(9),
                    Background = Brushes.Transparent, Margin = new Thickness(0,1,0,1) };
                AutomationProperties.SetName(wrap, row.name + " " + Count(row.totalTokens));
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition());
                foreach (int width in new[] {116,112,118}) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width) });
                var title = new StackPanel { Margin = new Thickness(0,0,18,0) };
                title.Children.Add(new TextBlock { Text = row.name, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeights.Medium });
                var status = new TextBlock { Text = StateText(row), FontSize = 12, Margin = new Thickness(0,3,0,0) };
                status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                title.Children.Add(status);
                grid.Children.Add(title);
                var counts = new[] {row.inputTokens, row.outputTokens, row.totalTokens};
                for (int i=0;i<counts.Length;i++)
                {
                    var metric = new TextBlock { Text = Count(counts[i]), VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Right, FontSize = 13, FontWeight = i==2 ? FontWeights.DemiBold : FontWeights.Normal };
                    if (i!=2) metric.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                    Grid.SetColumn(metric, i+1);
                    grid.Children.Add(metric);
                }
                if (max>0 && row.totalTokens.GetValueOrDefault()>0)
                {
                    var bar = new Border { Width=Math.Max(3, 96*row.totalTokens.Value/max), Height=3,
                        CornerRadius = new CornerRadius(2), HorizontalAlignment=HorizontalAlignment.Right, VerticalAlignment=VerticalAlignment.Bottom };
                    bar.SetResourceReference(Border.BackgroundProperty, "Ink");
                    Grid.SetColumn(bar,3);
                    grid.Children.Add(bar);
                }
                wrap.MouseEnter += (s,e)=>wrap.SetResourceReference(Border.BackgroundProperty, "Wash");
                wrap.MouseLeave += (s,e)=>wrap.Background=Brushes.Transparent;
                wrap.MouseLeftButtonUp += (s,e)=>SelectThread(row.id);
                wrap.KeyDown += (s,e)=>{ if(e.Key==Key.Enter || e.Key==Key.Space) {SelectThread(row.id); e.Handled=true;} };
                wrap.Child=grid;
                box.Children.Add(wrap);
            }
            scroller.ScrollToVerticalOffset(previous);
        }
    }
}
