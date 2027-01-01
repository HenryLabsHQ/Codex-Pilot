using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using CodexRalphController;

// Offline, STA integration tests. Compile alongside src/*.cs with the same
// Shell.xaml resource as the application, /target:exe and /main:UITests.
internal static class UITests
{
    private const string A = "00000000-0000-4000-8000-000000000001";
    private const string B = "00000000-0000-4000-8000-000000000002";
    private const string Global = "全局初始值";
    private const string OriginalA = "甲的独立指令";
    private const string DraftA = "草稿甲\r\n第二行和 \"引号\"";
    private const string DraftGlobal = "全局草稿\r\n保留换行";
    private const string EditedName = "整理进度";
    private const string EditedBody = "检查进度\r\n记录结果到 C:\\temp\\";
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

    // Independent JSON schema subset so the tests inspect the persisted file,
    // not a possibly stale in-memory copy of the application's configuration.
    public sealed class StoredPreset
    {
        public string name { get; set; }
        public string prompt { get; set; }
    }

    public sealed class StoredThread
    {
        public bool enabled { get; set; }
        public bool useDefaultPrompt { get; set; }
        public string prompt { get; set; }
        public string stopPhrase { get; set; }
        public int maxLoops { get; set; }
    }

    public sealed class StoredConfig
    {
        public bool enabled { get; set; }
        public string defaultPrompt { get; set; }
        public List<StoredPreset> presets { get; set; }
        public Dictionary<string, StoredThread> threads { get; set; }
    }

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    private static T Get<T>(Window window, string name) where T : class
    {
        T control = window.FindName(name) as T;
        Check(control != null, "Control not found: " + name);
        return control;
    }

    private static void Click(Window window, string name)
    {
        var button = Get<Button>(window, name);
        Check(button.IsEnabled, "Unexpected disabled button: " + name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static List<ThreadRow> Rows(bool reverse)
    {
        var rows = new List<ThreadRow>
        {
            new ThreadRow { id = A, name = "测试甲", status = "idle", enabled = true },
            new ThreadRow { id = B, name = "测试乙", status = "idle", enabled = false }
        };
        if (reverse) rows.Reverse();
        return rows;
    }

    private static string Seed()
    {
        string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ui-fixture-" + Guid.NewGuid().ToString("N"));
        Check(!Directory.Exists(root) && !File.Exists(root), "Expected a new fixture path.");
        string home = Path.Combine(root, ".codex");
        Directory.CreateDirectory(Path.Combine(home, "hooks"));
        var seed = new
        {
            enabled = true, mode = "hybrid", delaySeconds = 4, minTurnSeconds = 25,
            maxInlineBlocks = 3, stopPhrase = "", codexExe = "", defaultPrompt = Global,
            presets = new[]
            {
                new { name = "第一项", prompt = "第一项原文" },
                new { name = "第二项", prompt = "第二项原文" }
            },
            threads = new Dictionary<string, object>
            {
                { A, new { name = "测试甲", enabled = true, useDefaultPrompt = false,
                    prompt = OriginalA, maxLoops = 6, stopPhrase = "甲结束" } },
                { B, new { name = "测试乙", enabled = false, useDefaultPrompt = true,
                    prompt = "", maxLoops = 0, stopPhrase = "" } }
            }
        };
        File.WriteAllText(Path.Combine(home, "ralph-loop-config.json"), Json.Serialize(seed), new UTF8Encoding(false));
        return home;
    }

    private static StoredConfig Read(string home)
    {
        var cfg = Json.Deserialize<StoredConfig>(File.ReadAllText(Path.Combine(home, "ralph-loop-config.json"), Encoding.UTF8));
        Check(!cfg.enabled, "Guard must remain paused.");
        Check(!File.Exists(Path.Combine(home, "hooks", "ralph-daemon.pid")), "Unexpected guard process.");
        Check(cfg.threads.Count == 2 && cfg.threads[A].enabled && !cfg.threads[B].enabled, "Thread checks changed.");
        Check(cfg.presets.Count == 2 && cfg.presets[0].name == "第一项" && cfg.presets[0].prompt == "第一项原文", "Unrelated preset changed.");
        return cfg;
    }

    private static void CheckPreset(StoredConfig cfg, bool edited)
    {
        Check(cfg.presets[1].name == (edited ? EditedName : "第二项") &&
              cfg.presets[1].prompt == (edited ? EditedBody : "第二项原文"), "Wrong saved preset name or prompt.");
    }

    private static void Run(string home)
    {
        File.WriteAllText(Path.Combine(home, "ralph-language.txt"), "zh");
        var c = new Controller(home, false);
        var w = c.Window;
        CheckPreset(Read(home), false);
        c.SetRows(Rows(false));
        c.SelectThread(A);
        c.ShowPreviousExit();
        Check(Get<Border>(w, "GuardNotice").Visibility == Visibility.Visible &&
            Get<TextBlock>(w, "GuardReason").Text.Contains("未正常结束") && !Read(home).enabled,
            "An interrupted run must warn once and remain paused.");
        Click(w, "DismissGuardNotice");
        c.ShowPreviousExit();
        Check(Get<Border>(w, "GuardNotice").Visibility != Visibility.Visible, "Replayed recovery notice.");
        Console.WriteLine("PASS unclean exit warning, dismiss once, never start automatically");
        var prompt = Get<TextBox>(w, "Prompt");
        var useDefault = Get<CheckBox>(w, "UseDefault");
        Check(useDefault.IsChecked == false && prompt.Text == OriginalA, "Incorrect initial custom prompt.");
        Console.WriteLine("PASS paused legacy startup and retained thread selections");

        prompt.Text = DraftA;
        Get<TextBox>(w, "Loops").Text = "9";
        Get<TextBox>(w, "Phrase").Text = "完成甲";
        c.SetRows(Rows(true));
        Check(prompt.Text == DraftA, "Polling overwrote the current draft.");
        c.SelectThread(B);
        Check(useDefault.IsChecked == true && prompt.Text == Global, "Global prompt did not load.");
        c.SelectThread(A);
        Check(prompt.Text == DraftA, "Switching threads discarded the custom draft.");
        Check(Get<TextBox>(w, "Loops").Text == "9" && Get<TextBox>(w, "Phrase").Text == "完成甲",
            "Switching threads discarded the per-thread parameters.");
        useDefault.IsChecked = true;
        Check(prompt.Text == Global, "Global prompt not restored.");
        prompt.Text = DraftGlobal;
        useDefault.IsChecked = false;
        Check(prompt.Text == DraftA, "Default switch lost the custom draft.");
        useDefault.IsChecked = true;
        Check(prompt.Text == DraftGlobal, "Default switch lost the global draft.");
        useDefault.IsChecked = false;
        var cfg = Read(home);
        Check(cfg.threads[A].prompt == OriginalA && cfg.defaultPrompt == Global, "Draft was saved without a save action.");
        Console.WriteLine("PASS poll, row reorder, thread switch and global/custom drafts");

        var picker = Get<ComboBox>(w, "Presets");
        picker.SelectedIndex = 1;
        Click(w, "EditPreset");
        var overlay = Get<FrameworkElement>(w, "Overlay");
        var name = Get<TextBox>(w, "PresetName");
        var body = Get<TextBox>(w, "PresetBody");
        Check(overlay.Visibility == Visibility.Visible && name.Text == "第二项" && body.Text == "第二项原文",
            "Wrong editor selection.");
        name.Text = "不应保存";
        body.Text = "忽略这段";
        Click(w, "CancelPreset");
        Check(overlay.Visibility != Visibility.Visible, "Cancel did not close template editor.");
        CheckPreset(Read(home), false);
        Click(w, "EditPreset");
        Check(name.Text == "第二项" && body.Text == "第二项原文", "Canceled text was retained.");
        name.Text = EditedName;
        body.Text = EditedBody;
        Click(w, "SavePreset");
        Check(overlay.Visibility != Visibility.Visible, "Save did not close template editor.");
        cfg = Read(home);
        CheckPreset(cfg, true);
        Check(cfg.defaultPrompt == Global && cfg.threads[A].prompt == OriginalA && prompt.Text == DraftA,
            "Template editing unexpectedly applied a prompt or changed a draft.");
        Console.WriteLine("PASS template sheet cancel and independent save");

        Click(w, "Save");
        cfg = Read(home);
        CheckPreset(cfg, true);
        Check(!cfg.threads[A].useDefaultPrompt && cfg.threads[A].prompt == DraftA &&
            cfg.threads[A].maxLoops == 9 && cfg.threads[A].stopPhrase == "完成甲", "Custom save missed fields.");
        Check(cfg.defaultPrompt == Global, "Custom save altered the global text.");
        c.SelectThread(B);
        Check(useDefault.IsChecked == true, "Wrong default selection on thread B.");
        prompt.Text = DraftGlobal;
        Click(w, "Save");
        cfg = Read(home);
        CheckPreset(cfg, true);
        Check(cfg.defaultPrompt == DraftGlobal && cfg.threads[B].useDefaultPrompt &&
              cfg.threads[A].prompt == DraftA, "Global save overwrote a custom thread.");
        Console.WriteLine("PASS independent custom and global saves");
        w.Close();

        var reopened = new Controller(home, false);
        var next = reopened.Window;
        reopened.SetRows(Rows(false));
        reopened.SelectThread(A);
        reopened.ShowPreviousExit();
        Check(Get<Border>(next, "GuardNotice").Visibility != Visibility.Visible, "Normal reopen warned about an old run.");
        Check(Get<TextBox>(next, "Prompt").Text == DraftA, "Custom prompt lost after reopen.");
        reopened.SelectThread(B);
        Check(Get<TextBox>(next, "Prompt").Text == DraftGlobal, "Global prompt lost after reopen.");
        Get<ComboBox>(next, "Presets").SelectedIndex = 1;
        Click(next, "EditPreset");
        Check(Get<TextBox>(next, "PresetName").Text == EditedName && Get<TextBox>(next, "PresetBody").Text == EditedBody,
            "Template name or multiline prompt lost after reopen.");
        Click(next, "CancelPreset");
        CheckPreset(Read(home), true);
        next.Close();
        Console.WriteLine("PASS paused reopen, template round trip and saved prompts");
    }

    [STAThread]
    public static int Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        try
        {
            Run(Seed());
            app.Shutdown();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL: " + ex);
            return 1;
        }
    }
}
