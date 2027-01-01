using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CodexRalphController;

// Offline integration test. The test executable itself is the only queue stub.
// Build into tests/ with the application's sources, /main:EngineTests,
// /target:exe and the Shell.xaml resource. No desktop window is displayed.
internal static class EngineTests
{
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
    static readonly string Self = Assembly.GetExecutingAssembly().Location;
    static readonly string Base = AppDomain.CurrentDomain.BaseDirectory;
    const string StubEnv = "RALPH_ENGINE_TEST_HOME";
    const string Prompt = "模拟指令\r\n\"测试\" C:\\path with spaces\\";
    static string home;
    static string ConfigPath { get { return Path.Combine(home, "ralph-loop-config.json"); } }
    static string PidPath { get { return Path.Combine(home, "hooks", "ralph-daemon.pid"); } }
    static string Calls { get { return Path.Combine(home, "calls.jsonl"); } }
    static string Id(int n) { return "00000000-0000-4000-8000-" + n.ToString("D12"); }
    static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    static int Stub(string[] args)
    {
        home = Environment.GetEnvironmentVariable(StubEnv);
        if (string.IsNullOrWhiteSpace(home) ||
            !Path.GetFullPath(home).StartsWith(Path.Combine(Base, "engine-fixture-"), StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(home, "fixture.marker"))) return 92;
        if (args.Length != 6 || args[0] != "queue" || args[1] != "--thread" ||
            args[3] != "--message" || args[5] != "--resume" || args[2] != Id(1) || args[4] != Prompt)
        {
            File.AppendAllText(Calls, "UNEXPECTED\n", Utf8);
            return 93;
        }
        File.AppendAllText(Calls, Json.Serialize(args) + "\n", Utf8);
        if (File.Exists(Path.Combine(home, "force-failure")))
        {
            Console.Error.WriteLine("PRIVATE_TEST_ERROR");
            return 37;
        }
        return 0;
    }

    static void Seed()
    {
        string root = Path.Combine(Base, "engine-fixture-" + Guid.NewGuid().ToString("N"));
        Check(!File.Exists(root) && !Directory.Exists(root), "Fixture must be new");
        home = Path.Combine(root, ".codex");
        string hooks = Directory.CreateDirectory(Path.Combine(home, "hooks")).FullName;
        foreach (string file in new[] {"ralph-helper.py", "ralph-queue-relay.mjs", "ralph-daemon.mjs", "ralph-stop-hook.mjs"})
            File.Copy(Path.Combine(Base, "..", "hooks", file), Path.Combine(hooks, file));
        Environment.SetEnvironmentVariable(StubEnv, home, EnvironmentVariableTarget.Process);
        Environment.SetEnvironmentVariable("CODEX_HOME", home, EnvironmentVariableTarget.Process);
        File.WriteAllText(Path.Combine(home, "fixture.marker"), "offline", Utf8);
        Check(File.Exists(Self) && Commands.ResolveCodex(Self) == Self, "Queue must resolve to the test itself.");
        var cfg = new RalphConfig {
            enabled = true, mode = "hybrid", delaySeconds = 600, minTurnSeconds = 25, maxInlineBlocks = 3,
            defaultPrompt = Prompt, codexExe = Self, presets = new List<PresetItem>(),
            threads = new Dictionary<string, ThreadConfig>()
        };
        for (int i = 1; i <= 5; i++)
            cfg.threads[Id(i)] = new ThreadConfig { name = "Fixture " + i, enabled = i != 5,
                useDefaultPrompt = true, prompt = "", stopPhrase = "", maxLoops = 1 };
        File.WriteAllText(ConfigPath, Json.Serialize(cfg), Utf8);
        const string python = @"
import json, sqlite3, sys, pathlib
home = pathlib.Path(sys.argv[1])
assert home.name == '.codex' and home.parent.name.startswith('engine-fixture-') and (home/'fixture.marker').exists()
db = sqlite3.connect(home/'state_5.sqlite')
queue = sqlite3.connect(home/'queue_1.sqlite')
db.execute('CREATE TABLE threads (id TEXT, name TEXT, rollout_path TEXT, updated_at INTEGER, archived INTEGER)')
queue.execute('CREATE TABLE queued_items (thread_id TEXT)')
names = ['Alpha enabled', 'Beta hidden', 'Alpha running', 'Alpha queued', 'Alpha unchecked']
for i,name in enumerate(names,1):
    tid = '00000000-0000-4000-8000-%012d' % i
    events = ['task_started'] if i == 3 else ['task_started', 'task_complete']
    f = home / ('fixture-%d.jsonl' % i)
    f.write_text(''.join(json.dumps({'payload':{'type':event,'turn_id':'turn-%d'%i}})+'\n' for event in events), encoding='utf8')
    db.execute('INSERT INTO threads VALUES(?,?,?,?,0)', (tid,name,str(f),1750000000-i))
    if i == 4: queue.execute('INSERT INTO queued_items VALUES(?)',(tid,))
db.commit()
queue.commit()
db.close()
queue.close()
";
        var created = Commands.RunAsync(Commands.Tool("python.exe"), 10000, "-I", "-c", python, home).Result;
        Check(created.Ok, "SQLite fixtures failed: " + created.Error);
    }

    static RalphConfig Read()
    {
        var cfg = Json.Deserialize<RalphConfig>(File.ReadAllText(ConfigPath, Utf8));
        Check(cfg.codexExe == Self, "The fixture must not resolve to a real CLI.");
        return cfg;
    }

    static T Field<T>(Controller c, string name)
    {
        return (T)typeof(Controller).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(c);
    }
    static T UI<T>(Controller c, string name) where T : class
    {
        return (T)c.Window.FindName(name);
    }
    static string Feedback(Controller c) { return UI<TextBlock>(c,"Feedback").Text; }
    static void Click(Controller c, string name)
    {
        Button button = UI<Button>(c, name);
        Check(button.IsEnabled, "Disabled button " + name + " " + Feedback(c));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
    static void Wait(Controller c, Func<bool> done)
    {
        var watch = Stopwatch.StartNew();
        while (!done() && watch.ElapsedMilliseconds < 15000)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer {Interval = TimeSpan.FromMilliseconds(15)};
            timer.Tick += (s,e) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
        Check(done(), "Dispatcher timeout: " + Feedback(c));
    }

    static void WaitIdle(Controller c)
    {
        Wait(c, () => !Field<bool>(c,"refreshing") && !Field<bool>(c,"sending") && !Field<bool>(c,"starting"));
    }

    static void CheckCalls(int count)
    {
        string[] calls = File.Exists(Calls) ? File.ReadAllLines(Calls, Utf8) : new string[0];
        Check(calls.Length == count && calls.All(s => s != "UNEXPECTED"), "Unexpected queue target or duplicate submission.");
        foreach (string text in calls)
        {
            var args = Json.Deserialize<string[]>(text);
            Check(args[2] == Id(1) && args[4] == Prompt, "Wrong simulated id or prompt");
        }
    }

    static string Start(Controller c)
    {
        Check(Read().codexExe == Self && File.Exists(Self), "No valid test stub");
        Click(c, "Guard");
        WaitIdle(c);
        var cfg = Read();
        Check(cfg.enabled && !string.IsNullOrEmpty(cfg.runId) && File.Exists(PidPath), "Failed to start: " + Feedback(c));
        var owned = Field<Process>(c, "daemon");
        Check(owned != null && !owned.HasExited && owned.Id == Json.Deserialize<DaemonPidInfo>(File.ReadAllText(PidPath)).pid,
            "PID ownership mismatch");
        Check(cfg.runId == Json.Deserialize<DaemonPidInfo>(File.ReadAllText(PidPath)).runId,
            "Guard reported startup before registration.");
        Check(UI<TextBlock>(c,"GuardText").Text.Contains("停止"), "Guard UI did not update");
        return cfg.runId;
    }

    static void Run()
    {
        Seed();
        File.WriteAllText(Path.Combine(home, "ralph-language.txt"), "zh");
        var c = new Controller(home, true);
        try
        {
            Check(!Read().enabled && !File.Exists(PidPath), "Not paused on launch");
            Check(!c.Window.IsVisible, "Integration run must stay hidden.");
            Click(c, "Refresh");
            WaitIdle(c);
            Check(Field<bool>(c,"ready") && Field<List<ThreadRow>>(c, "rows").Count == 5, "Unexpected inventory: " + Feedback(c));
            CheckCalls(0);
            Console.WriteLine("PASS hidden WPF startup + read-only simulated SQLite inventory");
            Click(c, "ShowChecks");
            Wait(c, () => !Field<bool>(c,"preflighting"));
            Check(Field<int>(c,"checkFailures")==0 && Field<int>(c,"checkWarnings")>0 &&
                UI<StackPanel>(c,"CheckRows").Children.Count>=7 && !Read().enabled && !File.Exists(PidPath),
                "Manual checks failed or started the guard");
            Click(c,"CloseTools");
            string record = Path.Combine(home, "hooks", "ralph-state.json");
            File.WriteAllText(record, "{broken", Utf8);
            Click(c,"Guard");
            WaitIdle(c);
            Check(!Read().enabled && !File.Exists(PidPath) && Field<int>(c,"checkFailures")>0 &&
                UI<Border>(c,"GuardNotice").Visibility==Visibility.Visible &&
                File.ReadAllText(record)=="{broken","Invalid state was overwritten or failed to block launch");
            File.Delete(record);
            Click(c,"Refresh");
            WaitIdle(c);
            var due = typeof(Controller).GetMethod("InventoryDue", BindingFlags.NonPublic | BindingFlags.Instance);
            Check(!(bool)due.Invoke(c,null), "Quiet inventory forced a helper launch");
            File.AppendAllText(Path.Combine(home,"fixture-1.jsonl"),"\n",Utf8);
            Check((bool)due.Invoke(c,null), "Rollout change missed by the inventory cache");
            CheckCalls(0);
            Console.WriteLine("PASS local preflight, damaged state blocks launch, idle cache and immediate file invalidation");
            UI<TextBox>(c, "Search").Text = "ALPHA";
            Check(UI<StackPanel>(c, "ThreadStack").Children.Count == 4, "Filter mismatch");
            Click(c, "WakeChecked");
            Check(!UI<Button>(c,"WakeChecked").IsEnabled, "Repeat click not blocked");
            WaitIdle(c);
            CheckCalls(1);
            Check(Feedback(c).Contains("已提交 1 个") && Feedback(c).Contains("跳过 2 个"), "Bad batch feedback: " + Feedback(c));
            Console.WriteLine("PASS filtered batch sends once, ignores hidden, unchecked, running and queued rows");
            c.SelectThread(Id(1));
            File.WriteAllText(Path.Combine(home,"force-failure"), "fail", Utf8);
            Click(c, "WakeOne");
            WaitIdle(c);
            CheckCalls(2);
            Check(Feedback(c).Contains("失败") && Feedback(c).Contains("37") && !Feedback(c).Contains("PRIVATE_TEST_ERROR"),
                "Incorrect queue failure feedback: " + Feedback(c));
            Console.WriteLine("PASS stub exit 37 produces failure feedback with no private output");
            UI<TextBox>(c, "Search").Clear();
            string first = Start(c);
            Check(Field<int>(c,"checkFailures")==0 && !UI<RadioButton>(c,"RecoveryMode").IsEnabled,
                "Automatic preflight did not run or mode can change mid-run");
            var crashed = Field<Process>(c,"daemon");
            crashed.Kill();
            crashed.WaitForExit();
            Click(c,"Refresh");
            WaitIdle(c);
            var restored = Field<Process>(c,"daemon");
            Check(restored != null && restored != crashed && !restored.HasExited && Read().enabled && Read().runId == first, "Monitor recovery failed");
            Click(c,"Guard");
            WaitIdle(c);
            Check(!Read().enabled && !File.Exists(PidPath) && Field<Process>(c,"daemon") == null, "Guard didn't stop.");
            string second = Start(c);
            Check(first != second, "Guard reused its run identifier");
            c.RecordInterruptedExit(new InvalidOperationException("private exception text"));
            c.CleanupOnExit();
            Check(File.ReadAllText(Path.Combine(home,"hooks","pilot-interrupted.txt")) == "APPLICATION",
                "Missing anonymous failure marker");
            Check(!File.ReadAllText(Path.Combine(home,"hooks","ralph-loop.log")).Contains("private exception text"),
                "Exception details must remain private");
            Check(!Read().enabled && !File.Exists(PidPath) && Field<Process>(c,"daemon") == null, "Guard survived a simulated dispatcher failure.");
            c.Window.Close();
            Check(!Read().enabled && !File.Exists(PidPath) && Field<Process>(c,"daemon") == null, "Guard survived closing.");
            CheckCalls(2);
            Console.WriteLine("PASS real Node daemon start, stop, fresh run id and close-to-stop without automatic sends");
            var single = Read();
            var afterFailure = new Controller(home, false);
            afterFailure.ShowPreviousExit();
            Check(!Read().enabled && UI<Border>(afterFailure,"GuardNotice").Visibility == Visibility.Visible &&
                !File.Exists(Path.Combine(home, "hooks", "pilot-interrupted.txt")), "Unclean exit not reported once");
            afterFailure.Window.Close();
            foreach (var t in single.threads.Values) t.enabled = false;
            File.WriteAllText(ConfigPath, Json.Serialize(single), Utf8);
            c = new Controller(home,true);
            Click(c,"Refresh");
            WaitIdle(c);
            c.SelectThread(Id(1));
            Click(c,"Guard");
            Check(!Read().enabled && !File.Exists(PidPath) && UI<Border>(c,"GuardNotice").Visibility == Visibility.Visible,
                "An empty selection should offer help without launching.");
            Click(c,"StartCurrent");
            WaitIdle(c);
            var live = Read();
            Check(live.enabled && live.threads[Id(1)].enabled && live.threads.Values.Count(t=>t.enabled)==1 &&
                File.Exists(PidPath) && UI<Border>(c,"GuardNotice").Visibility==Visibility.Collapsed,
                "Start current did not guard precisely the current thread.");
            c.Window.Close();
            Check(!Read().enabled && !File.Exists(PidPath), "Close did not stop single-thread mode.");
            CheckCalls(2);
            Console.WriteLine("PASS dispatcher cleanup, visible empty-selection help, choose current, normal close");
        }
        finally
        {
            var child = Field<Process>(c,"daemon");
            if (child != null && !child.HasExited) { child.Kill(); child.WaitForExit(2000); }
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
            if (args.Length != 0) return Stub(args);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            Run();
            app.Shutdown();
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine("FAIL " + ex); return 1; }
    }
}
