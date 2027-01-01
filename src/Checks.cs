using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace CodexRalphController
{
    internal sealed partial class Controller
    {
        internal sealed class CheckReport
        {
            public bool python { get; set; }
            public bool inventory { get; set; }
            public bool queue { get; set; }
            public bool state { get; set; }
            public int selected { get; set; }
            public int found { get; set; }
            public int errors { get; set; }
            public int interrupted { get; set; }
            public int blocked { get; set; }
            public int duplicate { get; set; }
            public string transport { get; set; }
        }

        bool preflighting;
        int checkWarnings, checkFailures;
        string checkKey, firstFailure;
        long lastInventory;
        string inventoryStamp;

        string CheckKey()
        {
            return cfg.recoveryOnly + "|" + prefs.networkRecovery + "|" + prefs.proxyRecovery + "|" +
                cfg.forceContinue + "|" + cfg.forceInterrupted + "|" + cfg.forceIntervalSeconds + "|" +
                string.Join("|", cfg.threads.Where(t=>t.Value.enabled).Select(t=>t.Key).OrderBy(k=>k));
        }

        void AddCheck(string name, string message, bool ok, bool required)
        {
            if (!ok)
            {
                if (!required) checkWarnings++;
                else
                {
                    checkFailures++;
                    if (firstFailure == null) firstFailure = name + " · " + message;
                }
            }
            var line = new DockPanel { LastChildFill = true };
            var label = new TextBlock { Text = name, Width = 113, FontSize = 13, FontWeight = FontWeights.DemiBold };
            line.Children.Add(label);
            var badge = new TextBlock { Text = ok ? T("通过", "Pass") : required ? T("未通过", "Fix") : T("提醒", "Note"),
                Margin = new Thickness(12,0,0,0), FontSize = 13, FontWeight = ok ? FontWeights.Normal : FontWeights.DemiBold };
            badge.SetResourceReference(TextBlock.ForegroundProperty, ok ? "Muted" : "Ink");
            DockPanel.SetDock(badge,Dock.Right);
            line.Children.Add(badge);
            var detail = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 };
            detail.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            line.Children.Add(detail);
            var border = new Border { BorderThickness = new Thickness(0,0,0,1), Padding = new Thickness(0,10,0,10), Child = line };
            border.SetResourceReference(Border.BorderBrushProperty, "Hair");
            N<StackPanel>("CheckRows").Children.Add(border);
        }

        async Task<bool> RunChecks(bool auto)
        {
            if (preflighting || closing || installing) return false;
            string key = CheckKey();
            preflighting = true;
            checkWarnings = checkFailures = 0;
            firstFailure = null;
            B("Recheck").Content = T("重新体检", "Check again");
            B("Recheck").IsEnabled = false;
            L("CheckHelp").Text = T("仅检查本机，不发送消息，不消耗模型额度。启动前会自动复查。",
                "Local checks only. No prompts or model calls. Runs again before every start.");
            L("CheckSummary").Text = T("正在检查守护环境…", "Checking your setup…");
            N<StackPanel>("CheckRows").Children.Clear();
            Status();
            try
            {
                bool scripts = new[] { "ralph-daemon.mjs", "ralph-queue-relay.mjs", "ralph-helper.py" }
                    .All(n => File.Exists(Path.Combine(hooks,n)));
                var inspect = LocalDesktop ? Task.Run(() => NativeContinue.InspectWindow()) : Task.FromResult(0);
                var python = Commands.RunAsync(Commands.Tool("python.exe"), 15000, "-I", "-B", Helper, "preflight");
                var node = Commands.RunAsync(Commands.Tool("node.exe"), 5000, "--version");
                var desktop = await Task.WhenAny(inspect, Task.Delay(2400));
                int windows = desktop == inspect ? await inspect : 0;
                var result = await python;
                var version = await node;
                if (closing) return false;
                int major;
                bool nodeOk = version.Ok && int.TryParse(version.Output.Trim().TrimStart('v').Split('.')[0], out major) && major >= 18;
                CheckReport report = result.Ok ? json.Deserialize<CheckReport>(result.Output) : null;
                bool pyOk = report != null && report.python;
                bool cli = Commands.ResolveCodex(cfg.codexExe).Length != 0;
                AddCheck(T("运行环境", "Runtime"),
                    !scripts ? T("守护脚本不全，请重新安装。", "Repair missing scripts with the installer.") :
                    !pyOk ? T("请用安装包修复 Python 和辅助脚本。", "Run Setup to repair the Python runtime and helper.") :
                    !nodeOk ? T("请用安装包修复 Node.js。", "Run Setup to repair the Node.js runtime.") : T("运行组件和脚本可用", "Runtimes and scripts ready"),
                    scripts && pyOk && nodeOk, true);
                AddCheck(T("Codex 程序", "Codex CLI"), cli ? T("已找到程序", "Executable found") :
                    T("未找到 Codex，请检查安装。", "Check the Codex installation."), cli, true);
                if (report != null)
                {
                    bool has = report.selected > 0;
                    bool valid = has && report.inventory && report.found > 0;
                    AddCheck(T("勾选对话", "Selection"), !has ? T("先在左侧勾选对话。", "Select threads in the sidebar.") :
                        !valid ? T("找不到可读的对话，请刷新。", "No readable threads. Refresh the list.") :
                        report.found + " / " + report.selected + T(" 个可找到", " found") +
                        (report.found == report.selected ? "" : T("，其余已跳过", " · others skipped")),
                        valid && report.found == report.selected, !valid);
                    AddCheck(T("队列和记录", "Queue & state"),
                        !report.state ? T("守护记录损坏，请先备份并修复。", "Back up and repair the monitor state.") :
                        !report.queue ? T("队列暂时不可读，请刷新后重试。", "Queue unavailable. Refresh and retry.") :
                        T("可以读取", "Readable"), report.queue && report.state, true);
                    AddCheck(T("连接", "Connection"),
                        report.transport == "offline" ? T("本机代理未响应，将等待恢复。", "Local proxy offline. Pilot will wait.") :
                        report.transport == "listening" ? T("本机代理在监听，未测试上游额度。", "Local proxy listening. Quota not tested.") :
                        T("使用系统网络，未向外发送探测。", "System network. No external probe."), report.transport != "offline", false);
                    AddCheck(T("原生继续", "Continue"), windows != 1 ?
                        (windows > 1 ? T("请只保留一个可见的 Codex 窗口。", "Keep one Codex window visible.") :
                        T("请打开 Codex 并保持窗口可见。", "Keep a Codex window visible.")) :
                        report.duplicate > 0 ? T("有同名或无标题对话，恢复时会跳过。", "Ambiguous titles will be skipped.") :
                        T("已找到 Codex 窗口", "Codex window available"), windows == 1 && report.duplicate == 0, false);
                    if (cfg.forceContinue)
                        AddCheck(T("强制继续", "Force resume"), L("ForceSummary").Text +
                            (windows == 1 ? "" : T(" · 等待 Codex 窗口", " · waiting for Codex")),
                            windows == 1 && !cfg.forceInterrupted, false);
                    AddCheck(T("异常恢复", "Recovery"), !prefs.networkRecovery ?
                        T("断线和排队恢复已关，可在设置中开启。", "Connection and queue recovery is off in Settings.") :
                        report.errors + T(" 个网络中断，", " disconnected, ") +
                        report.interrupted + T(" 个已中断，", " interrupted, ") + report.blocked + T(" 个排队或待确认", " queued or pending approval"),
                        prefs.networkRecovery && report.blocked == 0 && report.interrupted == 0, false);
                }
                if (!cfg.recoveryOnly && !HookInstalled()) AddCheck("Stop Hook",
                    T("未检测到，将由后台守护检查。", "Not detected. Background monitoring will check instead."),false,false);
                if (key != CheckKey() || (auto && (Modal || !ready || readError || NeedsSave(rows.Where(r=>Picked(r.id)).Select(r=>r.id).ToArray()))))
                    AddCheck(T("配置变更", "Changes"), T("配置或对话已变化，请保存后重试。", "Settings changed. Save and retry."), false, true);
                checkKey = key;
                L("CheckSummary").Text = checkFailures > 0 ? T("请先处理未通过的检查", "Fix the failed checks before starting") :
                    checkWarnings > 0 ? T("可以守护，另有提醒  ", "Ready with notes  ") + checkWarnings : T("已具备守护条件", "Ready to monitor");
                if (auto && checkFailures > 0) GuardNotice(firstFailure);
                return checkFailures == 0;
            }
            catch
            {
                checkKey = key;
                string error = T("体检未完成，请检查运行环境后重试。", "Checks failed. Verify your setup and retry.");
                AddCheck(T("体检", "Checks"), error, false, true);
                L("CheckSummary").Text = error;
                if (auto && !closing) GuardNotice(error);
                return false;
            }
            finally
            {
                preflighting = false;
                if (!closing) { B("Recheck").IsEnabled = true; Status(); }
            }
        }

        // The timer still supervises the monitor every four seconds. Only the
        // expensive inventory subprocess is skipped when its inputs are unchanged.
        string InventoryStamp()
        {
            try
            {
                var paths = new[] { file, Path.Combine(hooks, "ralph-state.json"), Path.Combine(home, "session_index.jsonl"),
                    Path.Combine(home, "pilot-settings.json") }
                    .Concat(Directory.EnumerateFiles(home,"*.sqlite*").Where(p => Path.GetFileName(p).StartsWith("state_") ||
                        Path.GetFileName(p).StartsWith("queue_")).OrderBy(p=>p))
                    .Concat(rows.Where(r=>Picked(r.id) || current==r.id).Concat(rows.Take(80)).Select(r=>r.rolloutPath)
                        .Where(p=>!string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase));
                var value = new StringBuilder();
                foreach (var path in paths)
                {
                    var f = new FileInfo(Path.IsPathRooted(path) ? path : Path.Combine(home, path));
                    value.Append(path).Append('|');
                    if (f.Exists) value.Append(f.Length).Append('|').Append(f.LastWriteTimeUtc.Ticks);
                    value.Append('\n');
                }
                return value.ToString();
            }
            catch { return ""; }
        }

        bool InventoryDue()
        {
            if (readError || !ready || lastInventory == 0 || string.IsNullOrEmpty(inventoryStamp)) return true;
            long elapsed = Clock - lastInventory;
            if (elapsed < 0 || elapsed >= (rows.Any(r=>Picked(r.id) && WaitingForQuota(r)) ? 10000 :
                Window.IsVisible && Window.WindowState != WindowState.Minimized ? 28000 : 60000)) return true;
            return inventoryStamp != InventoryStamp();
        }
    }
}
