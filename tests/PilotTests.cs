using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CodexRalphController;

// Standalone STA regression suite. No login, daemon, polling, queue or visible window.
internal static class PilotTests
{
    const string A = "offline-alpha", B = "offline-beta", C = "offline-gamma";
    const string Prompt = "保留我的原文 / Original";
    const string Draft = "待保存的指令\r\nKeep the draft, including 中文.";
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
    static string Home, Config, LanguageFile;

    static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    static T Control<T>(Window window, string id) where T : class
    {
        var control = window.FindName(id) as T;
        Check(control != null, "Missing control " + id);
        return control;
    }

    // OnClick performs CheckBox/RadioButton's toggle before notifying Click handlers.
    static void Click(Window window, string id)
    {
        var button = Control<ButtonBase>(window, id);
        Check(button.IsEnabled && button.Visibility == Visibility.Visible, "Unavailable control " + id);
        button.GetType().GetMethod("OnClick", BindingFlags.NonPublic | BindingFlags.Instance)
            .Invoke(button, null);
    }

    static RalphConfig Read()
    {
        Check(!File.Exists(Path.Combine(Home, "hooks", "ralph-daemon.pid")), "A daemon was launched.");
        return Json.Deserialize<RalphConfig>(File.ReadAllText(Config, Utf8));
    }

    static void Seed()
    {
        string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pilot-fixture-" + Guid.NewGuid().ToString("N"));
        Check(!File.Exists(root) && !Directory.Exists(root), "Test directory already exists.");
        Home = Path.Combine(root, ".codex");
        Directory.CreateDirectory(Path.Combine(Home, "hooks"));
        Config = Path.Combine(Home, "ralph-loop-config.json");
        LanguageFile = Path.Combine(Home, "ralph-language.txt");
        File.WriteAllText(LanguageFile, "zh", Utf8);
        // Omit the new settings so this also covers upgrading a legacy configuration.
        var settings = new {
            enabled = true, mode = "hybrid", delaySeconds = 4, minTurnSeconds = 25,
            defaultPrompt = "Default", maxInlineBlocks = 3,
            presets = new[] { new { name = "原始模板", prompt = Prompt }, new { name = "Second", prompt = "Other" } },
            threads = new Dictionary<string, object> {
                { A, new { name = "Alpha", enabled = true, useDefaultPrompt = false, prompt = Prompt } },
                { B, new { name = "Beta", enabled = false, useDefaultPrompt = true } },
                { C, new { name = "Gamma", enabled = true, useDefaultPrompt = true } }
            }
        };
        File.WriteAllText(Config, Json.Serialize(settings), Utf8);
    }

    static List<ThreadRow> Sample()
    {
        return new List<ThreadRow> {
            new ThreadRow { id = A, name = "Alpha", enabled = true, status = "idle", updatedAt = 12,
                totalTokens = 123456, inputTokens = 100000, cachedInputTokens = 70000,
                outputTokens = 23456, reasoningOutputTokens = 712, lastTokens = 98 },
            new ThreadRow { id = C, name = "Gamma", enabled = true, status = "idle", updatedAt = 10 },
            new ThreadRow { id = B, name = "Beta", status = "idle", updatedAt = 8,
                totalTokens = 1500000, inputTokens = 1400000, cachedInputTokens = 1200000,
                outputTokens = 100000, reasoningOutputTokens = 1000, lastTokens = 423 }
        };
    }

    static void LanguageAndDrafts()
    {
        var c = new Controller(Home, false);
        var w = c.Window;
        c.SetRows(Sample());
        var field = Control<TextBox>(w, "Prompt");
        var phrase = Control<TextBox>(w, "Phrase");
        var picker = Control<ComboBox>(w, "Presets");
        var smart = Control<CheckBox>(w, "SmartStop");
        Check(!Read().enabled && Read().threads[A].enabled && !Read().threads[B].enabled, "Legacy startup was not paused.");
        Check(field.Text == Prompt && smart.IsChecked == true && Read().stallLimit == 3, "Legacy defaults missing.");
        Check(Control<TextBlock>(w, "GuardText").Text == "启动守护", "Chinese startup label missing.");
        field.Text = Draft;
        phrase.Text = "结束 / Done";
        Control<TextBox>(w, "Loops").Text = "8";
        picker.SelectedIndex = 1;
        Click(w, "Lang");
        Check(File.ReadAllText(LanguageFile).Trim() == "en" &&
              Control<TextBlock>(w, "StallHint").Text.Contains("3") &&
              Control<TextBlock>(w, "StallHint").Text.Contains("stall"), "English interface not applied.");
        Check(field.Text == Draft && phrase.Text == "结束 / Done" && picker.SelectedIndex == 1 &&
              Control<TextBox>(w, "Loops").Text == "8", "Language change reset a draft or selection.");
        Click(w, "SmartStop");
        var stored = Read();
        Check(!stored.autoComplete && !stored.enabled && stored.stallLimit == 3, "Smart stop preference was not independent.");
        Check(stored.threads[A].prompt == Prompt && stored.presets[0].name == "原始模板" &&
              stored.presets[0].prompt == Prompt, "Language/settings changes wrote unsaved text.");
        c.SelectThread(B);
        c.SelectThread(A);
        Check(field.Text == Draft, "Draft lost after changing language and thread.");
        Click(w, "Lang");
        Check(File.ReadAllText(LanguageFile).Trim() == "zh" && field.Text == Draft &&
              Control<TextBlock>(w, "StallHint").Text.Contains("无进展"), "Chinese switch lost draft or labels.");
        w.Close();
        Check(!Read().enabled && Read().threads[A].prompt == Prompt, "Closing saved the draft or started monitoring.");
        Console.WriteLine("PASS paused startup, language switches, draft retention, smart stop defaults and independent save");
    }

    static void ModeAndGroups()
    {
        var c = new Controller(Home,false);
        var w = c.Window;
        c.SetRows(Sample());
        Check(Control<RadioButton>(w,"ContinuousMode").IsChecked==true, "Legacy monitor mode changed");
        Click(w,"RecoveryMode");
        Check(Read().recoveryOnly && !Read().enabled && Read().mode=="hybrid","Recovery mode did not save independently");
        Click(w,"EditGroups");
        var name = Control<TextBox>(w,"GroupNameEdit");
        name.Text = "  Release  ";
        Click(w,"CreateGroup");
        Click(w,"MovePicked");
        var saved = Read();
        Check(saved.groups.Count==1 && saved.threads[A].group=="Release" && saved.threads[C].group=="Release" &&
            string.IsNullOrEmpty(saved.threads[B].group), "Group membership mismatch");
        name.Text = "release";
        Click(w,"CreateGroup");
        Check(Read().groups.Count==1,"Case-only duplicate group allowed");
        name.Text = "Testing";
        Click(w,"RenameGroup");
        Click(w,"CloseTools");
        var filter = Control<ComboBox>(w,"GroupFilter");
        filter.SelectedIndex = 1;
        Check(Control<StackPanel>(w,"ThreadStack").Children.Count==1 && Read().threads[A].enabled &&
            Read().threads[C].enabled,"Filtering changed the monitored set");
        filter.SelectedIndex = 2;
        Click(w,"Lang");
        Check(filter.SelectedIndex==2 && Control<StackPanel>(w,"ThreadStack").Children.Count==2,
            "Switching language reset the group");
        Click(w,"Lang");
        w.Close();
        c = new Controller(Home,false);
        w = c.Window;
        c.SetRows(Sample());
        Check(Control<RadioButton>(w,"RecoveryMode").IsChecked==true && Read().threads[C].group=="Testing" && !Read().enabled,
              "Restart did not keep group, mode or paused state");
        c.SelectThread(B);
        Click(w,"EditGroups");
        Control<TextBox>(w,"GroupNameEdit").Text="Second group";
        Click(w,"CreateGroup");
        Click(w,"MoveCurrent");
        Click(w,"SelectGroup");
        saved=Read();
        Check(!saved.enabled && saved.threads[B].enabled && !saved.threads[A].enabled && !saved.threads[C].enabled,
            "Select group changed the wrong selections");
        Click(w,"EditGroups");
        Click(w,"RemoveGroup");
        Click(w,"CloseTools");
        saved=Read();
        Check(saved.groups.Count==1 && saved.threads[B].enabled && string.IsNullOrEmpty(saved.threads[B].group) &&
            saved.threads[A].prompt==Prompt && saved.presets[0].prompt==Prompt && saved.presets.Count==2,
            "Group removal damaged selection, templates or prompts");
        Click(w,"ContinuousMode");
        w.Close();
        Console.WriteLine("PASS groups, filters, explicit selection, recovery mode and preserved prompts across restart");
    }

    static void Metric(Window w, string id, string exact)
    {
        var box = Control<TextBlock>(w, id);
        Check(Convert.ToString(box.ToolTip) == exact, id + " expected " + exact + ", got " + box.ToolTip);
    }

    static void UsageOrder(Window w, params string[] expected)
    {
        var panel = Control<StackPanel>(w, "UsageRows");
        Check(panel.Children.Count == expected.Length, "Unexpected number of visible usage rows.");
        for (int i = 0; i < expected.Length; i++)
        {
            var row = (Border)panel.Children[i];
            Check(AutomationProperties.GetName(row) == expected[i], "Unexpected row at " + i + ": " + AutomationProperties.GetName(row));
        }
    }

    static void Usage()
    {
        var c = new Controller(Home, false);
        var w = c.Window;
        c.SetRows(Sample());
        Check(Control<CheckBox>(w, "SmartStop").IsChecked == false, "Smart stop preference lost on reopen.");
        Click(w, "SmartStop");
        Check(Read().autoComplete && !Read().enabled, "Toggling detection started monitoring.");
        string details = Convert.ToString(Control<Button>(w, "ThreadUsage").ToolTip);
        Check(details.Contains("70,000") && details.Contains("712") && details.Contains("98"), "Usage breakdown missing.");
        Click(w, "ThreadUsage");
        Check(Control<Grid>(w, "UsagePage").Visibility == Visibility.Visible &&
              Control<Grid>(w, "EditorPage").Visibility == Visibility.Collapsed, "Usage page did not open.");
        UsageOrder(w, "Alpha 123,456", "Gamma —", "Beta 1,500,000");
        Metric(w, "TotalCount", "1,623,456");
        Metric(w, "InputCount", "1,500,000");
        Metric(w, "CachedCount", "1,270,000");
        Metric(w, "OutputCount", "123,456");
        Check(Control<TextBlock>(w, "TotalCount").Text == "1.62M", "Large total was not formatted.");
        Click(w, "SortUsage");
        UsageOrder(w, "Beta 1,500,000", "Alpha 123,456", "Gamma —");
        Click(w, "Lang");
        Check(Control<TextBlock>(w, "UsageSubtitle").Text.Contains("2 of 3"), "Usage labels failed to update in place.");
        UsageOrder(w, "Beta 1,500,000", "Alpha 123,456", "Gamma —");
        Click(w, "Checked");
        UsageOrder(w, "Alpha 123,456", "Gamma —");
        Metric(w, "TotalCount", "123,456");
        var search = Control<TextBox>(w, "Search");
        search.Text = "gAmMa";
        UsageOrder(w, "Gamma —");
        Metric(w, "TotalCount", "—");
        search.Text = "Beta";
        UsageOrder(w);
        Check(Control<TextBlock>(w, "NoUsage").Visibility == Visibility.Visible, "Missing empty result hint.");
        Click(w, "All");
        UsageOrder(w, "Beta 1,500,000");
        Metric(w, "TotalCount", "1,500,000");
        search.Clear();
        Click(w, "SortUsage");
        UsageOrder(w, "Alpha 123,456", "Gamma —", "Beta 1,500,000");
        var fresh = Sample();
        fresh[0].totalTokens = 3000123456L;
        c.SetRows(fresh);
        Metric(w, "TotalCount", "3,001,623,456");
        Click(w, "Lang");
        w.Close();
        Console.WriteLine("PASS token totals, unknown values, 64-bit refresh, sort, search and checked-only filtering");
    }

    static void Pauses()
    {
        var c = new Controller(Home, false);
        var w = c.Window;
        var rows = Sample();
        var a = rows[0];
        a.pauseReason = "stalled";
        a.stallCount = 3;
        c.SetRows(rows);
        var meta = Control<TextBlock>(w, "ThreadMeta");
        var retry = Control<Button>(w, "ResumeThread");
        var wake = Control<Button>(w, "WakeOne");
        Check(meta.Text.Contains("无进展") && retry.Visibility != Visibility.Visible, "Paused guard offered a live retry.");
        // Simulate an active monitor in memory only. There is no daemon, CLI or helper in this fixture.
        var field = typeof(Controller).GetField("cfg", BindingFlags.NonPublic | BindingFlags.Instance);
        var cfg = (RalphConfig)field.GetValue(c);
        cfg.enabled = true;
        c.SetRows(rows);
        Check(retry.Visibility == Visibility.Visible && retry.IsEnabled && !wake.IsEnabled, "Stalled thread cannot be retried safely.");
        Click(w, "ResumeThread");
        string key = Read().threads[A].resumeKey;
        Check(!string.IsNullOrEmpty(key) && !retry.IsEnabled, "Retry did not persist a request and block duplicates.");
        c.SetRows(rows);
        Check(!retry.IsEnabled && Read().threads[A].resumeKey == key, "Polling allowed a duplicate retry.");
        a.resumeKey = key;
        a.pauseReason = "completed";
        c.SetRows(rows);
        Check(meta.Text.Contains("已完成") && retry.IsEnabled, "Acknowledged request did not release the button.");
        a.pauseReason = "quota";
        a.status = "limited";
        a.quotaLimited = true;
        a.quotaResetAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
        c.SetRows(rows);
        Check(meta.Text.Contains("额度重置") && retry.Visibility == Visibility.Visible && retry.IsEnabled &&
            retry.Content.ToString() == "重试一次" && !wake.IsEnabled, "Future reset lacks a gated confirmation.");
        a.proxyRecovered = true;
        c.SetRows(rows);
        Check(meta.Text.Contains("代理已恢复") && retry.Visibility != Visibility.Visible && !wake.IsEnabled,
            "Proxy recovery allowed a second manual retry.");
        a.proxyRecovered = false;
        a.quotaResetAt = 0;
        c.SetRows(rows);
        Check(meta.Text.Contains("额度待恢复") && retry.Visibility == Visibility.Visible && !wake.IsEnabled, "Unknown reset lacks manual option.");
        a.status = "aborted";
        a.quotaLimited = false;
        a.pauseReason = "interrupted";
        c.SetRows(rows);
        Check(meta.Text.Contains("已中断") && !wake.IsEnabled, "Interrupted thread offered a send.");
        a.lastTurnId = "aborted-1";
        c.SetRows(rows);
        Check(retry.Visibility == Visibility.Visible && retry.Content.ToString() == "继续一次",
            "Explicit one-shot resume missing.");
        a.queued = true; a.queueCount = 1; a.queueKey = "single";
        c.SetRows(rows);
        Check(meta.Text.Contains("队列暂停") && retry.Content.ToString() == "恢复原队列" && !wake.IsEnabled,
            "Paused queue was confused with a new send.");
        a.queueCount = 2;
        c.SetRows(rows);
        Check(retry.Visibility != Visibility.Visible && !wake.IsEnabled, "Ambiguous queue offered a resume.");
        a.status = "idle"; a.queueCount = 1; a.pauseReason = ""; a.queueOwned = true;
        a.queueSince = DateTimeOffset.UtcNow.AddMinutes(-2).ToUnixTimeMilliseconds();
        c.SetRows(rows);
        Check(meta.Text.Contains("排队未启动") && !wake.IsEnabled, "Stalled queue is hidden.");
        a.status = "running";
        c.SetRows(rows);
        Check(meta.Text.Contains("运行中") && meta.Text.Contains("排队"), "Running thread masked by queue.");
        Check(NativeContinue.IsQueueContinue("继续","no-drag") &&
            !NativeContinue.IsQueueContinue("继续","size-token-button-composer") &&
            !NativeContinue.IsQueueContinue("Send","no-drag"), "Queue button selector accepted the composer.");
        a.queued = a.queueOwned = false; a.queueCount = 0; a.queueKey = ""; a.queueSince = 0;
        a.status = "idle";
        a.pauseReason = "needs_input";
        a.approvalRequired = true;
        a.status = "running";
        c.SetRows(rows);
        Check(meta.Text.Contains("等待确认") && retry.Visibility != Visibility.Visible && !wake.IsEnabled, "Approval state was not protected.");
        a.status = "error";
        a.approvalRequired = false;
        a.pauseReason = "network_wait";
        a.lastTurnId = "unique-failure";
        a.networkRecovery = a.networkError = true;
        a.errorStatus = 503;
        a.pauseUntil = DateTimeOffset.UtcNow.AddSeconds(25).ToUnixTimeMilliseconds();
        c.SetRows(rows);
        Check(meta.Text.Contains("503") && retry.IsEnabled && retry.Content.ToString() == "原地继续" &&
            wake.Visibility != Visibility.Visible, "Network failure offered prompt submission.");
        Click(w, "ResumeThread");
        Check(Read().threads[A].resumeErrorTurn == a.lastTurnId && !retry.IsEnabled, "Retry not tied to failed turn.");
        a.pauseReason = "network_starting";
        c.SetRows(rows);
        Check(meta.Text.Contains("等待运行") && retry.Visibility != Visibility.Visible, "Repeated native click was offered.");
        Check(NativeContinue.IsContinue("继续","button size-token-button-composer") &&
            NativeContinue.IsContinue("Continue","size-token-button-composer") &&
            !NativeContinue.IsContinue("Send","size-token-button-composer") &&
            !NativeContinue.IsContinue("继续","message-action"), "Wrong native action selector.");
        a.pauseReason = "";
        // Stop through the controller. Change() replaces the in-memory config.
        Click(w,"Guard");
        c.SetRows(new List<ThreadRow>{a});
        Check(!Control<Button>(w,"WakeChecked").IsEnabled && meta.Text.Contains("启动守护"), "Network pause offered batch send.");
        var option = Control<CheckBox>(w, "NetworkRecovery");
        Check(option.IsChecked == true, "Network recovery default missing.");
        option.IsChecked = false; // TogglePattern does not raise Click
        string settings = Path.Combine(Home, "pilot-settings.json");
        Check(!Json.Deserialize<PilotPreferences>(File.ReadAllText(settings, Utf8)).networkRecovery,
            "Accessibility toggle did not persist.");
        Click(w, "NetworkRecovery");
        Check(Json.Deserialize<PilotPreferences>(File.ReadAllText(settings, Utf8)).networkRecovery,
            "Mouse toggle did not persist.");
        Console.WriteLine("PASS network countdown, native Continue only, turn-bound retry and duplicate protection");
        w.Close();
        Check(!Read().enabled, "Normal shutdown did not pause the fixture.");
        Console.WriteLine("PASS pause labels, duplicate retry prevention, quota wait, interruption and approval state");
    }

    static void ForceChecks()
    {
        Seed();
        var c = new Controller(Home, false);
        var w = c.Window;
        var rows = Sample();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var r in rows)
        {
            r.status = "running"; r.lastTurnId = "turn-"+r.id; r.lastEventTime = "stamp";
            r.lastEventType = "task_started"; r.lastActivityAt = now-300000;
        }
        c.SetRows(rows);
        var toggle = Control<CheckBox>(w,"ForceContinue");
        Check(toggle.IsChecked == false && Read().forceIntervalSeconds == 30 && !Read().enabled, "Upgrade silently enabled recovery");
        Click(w,"EditForce");
        Check(Control<RadioButton>(w,"ForcePeriodic").IsChecked == true && !Controller.ValidInterval(0) &&
              !Controller.ValidInterval(4) && !Controller.ValidInterval(3600), "Unexpected interval");
        Click(w,"ForceImmediate");
        Click(w,"CancelForce");
        Check(!Read().forceContinue && Read().forceIntervalSeconds == 30, "Cancel enabled recovery");
        Click(w,"EditForce");
        Click(w,"SaveForce");
        Check(toggle.IsChecked == true && Read().forceIntervalSeconds == 30 && !Read().enabled, "Editing checks started monitoring");
        Click(w,"EditForce");
        Click(w,"ForceImmediate");
        Click(w,"SaveForce");
        Check(Read().forceIntervalSeconds == 3 && !Read().forceInterrupted, "Fast mode did not save safely");
        Click(w,"Lang");
        Check(Control<TextBlock>(w,"ForceLabel").Text.Contains("Force resume"), "Missing English label");
        Click(w,"Lang");
        var field = typeof(Controller).GetField("cfg", BindingFlags.NonPublic | BindingFlags.Instance);
        var cfg = (RalphConfig)field.GetValue(c);
        cfg.enabled = true; cfg.runId = "test";
        c.SetRows(rows);
        Check(Control<Button>(w,"WakeChecked").IsEnabled && Control<TextBlock>(w,"WakeCheckedLabel").Text.Contains("继续") &&
            Control<Button>(w,"ResumeThread").IsEnabled, "Active monitor hid pause controls");
        var a=rows[0];
        Check(c.CanCheckPause(a,true) && !c.CanCheckPause(rows[2],true), "Wrong selection scope");
        a.sleepUntil = now + 90000;
        Check(!c.CanCheckPause(a,true) && !c.CanCheckPause(a,false), "Sleeping chat eligible");
        a.sleepUntil = 0; a.approvalRequired = true;
        Check(!c.CanCheckPause(a,true), "Approval ignored");
        a.approvalRequired = false; a.status = "aborted"; a.lastEventType = "turn_aborted"; a.pauseReason = "interrupted";
        Check(!c.CanCheckPause(a,true) && c.CanCheckPause(a,false), "Manual stop not preserved");
        a.status = "running"; a.lastEventType = "task_started"; a.pauseReason = "";
        c.ReadSidebar = names => new Dictionary<string,string> { {"Alpha","check"}, {"Gamma","active"}, {"Beta","check"} };
        var priorContext = System.Threading.SynchronizationContext.Current;
        System.Threading.SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(w.Dispatcher));
        var task = c.CheckPaused(true,null);
        var frame = new System.Windows.Threading.DispatcherFrame();
        task.ContinueWith(t => w.Dispatcher.BeginInvoke(new Action(()=>frame.Continue=false)));
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        System.Threading.SynchronizationContext.SetSynchronizationContext(priorContext);
        task.GetAwaiter().GetResult();
        var saved = Read();
        var p = saved.threads[A].pauseRequest;
        Check(p != null && p.automatic && p.turn == a.lastTurnId && p.activity == a.lastActivityAt && p.run == "test" &&
              saved.threads[B].pauseRequest == null && saved.threads[C].pauseRequest == null &&
              string.IsNullOrEmpty(saved.threads[A].resumeKey) && !c.CanCheckPause(a,true), "Unsafe or duplicate check");
        toggle.IsChecked = false;
        Check(!Read().forceContinue && Read().threads[A].pauseRequest == null && Read().presets[0].prompt == Prompt &&
            Read().threads[A].prompt == Prompt && Read().enabled, "Turning off failed to revoke or rewrote prompts");
        w.Close();
        Console.WriteLine("PASS optional pause checks, intervals, active and interrupted states, exact selected scope, revocation and unchanged presets");
    }

    [STAThread]
    public static int Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        try
        {
            Seed();
            LanguageAndDrafts();
            Usage();
            Pauses();
            ModeAndGroups();
            ForceChecks();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL: " + ex);
            return 1;
        }
        finally { app.Shutdown(); }
    }
}
