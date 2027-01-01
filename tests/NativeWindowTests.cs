using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using CodexRalphController;

// Use only this process's off-screen window. No Codex profile, process or database is needed.
internal static class NativeWindowTests
{
    sealed class ChatButton : Button
    {
        protected override AutomationPeer OnCreateAutomationPeer() { return new Peer(this); }
        sealed class Peer : ButtonAutomationPeer
        {
            public Peer(ChatButton b) : base(b) { }
            protected override string GetClassNameCore() { return AutomationProperties.GetHelpText(Owner); }
        }
    }
    sealed class Composer : TextBox
    {
        protected override AutomationPeer OnCreateAutomationPeer() { return new Peer(this); }
        sealed class Peer : TextBoxAutomationPeer
        {
            public Peer(Composer b) : base(b) { }
            protected override string GetClassNameCore() { return "ProseMirror"; }
        }
    }
    sealed class Document : UserControl
    {
        protected override AutomationPeer OnCreateAutomationPeer() { return new Peer(this); }
        sealed class Peer : FrameworkElementAutomationPeer, IValueProvider
        {
            public Peer(Document doc) : base(doc) { }
            protected override AutomationControlType GetAutomationControlTypeCore() { return AutomationControlType.Document; }
            protected override string GetClassNameCore() { return "SampleChat"; }
            protected override bool IsControlElementCore() { return true; }
            public override object GetPattern(PatternInterface t) { return t == PatternInterface.Value ? this : base.GetPattern(t); }
            public string Value { get { return "app://-/index.html"; } }
            public bool IsReadOnly { get { return true; } }
            public void SetValue(string s) { throw new InvalidOperationException(); }
        }
    }
    static ChatButton Make(string title, string css, Action run)
    {
        var b = new ChatButton { Content = title };
        AutomationProperties.SetName(b, title);
        AutomationProperties.SetHelpText(b, css);
        b.Click += (s, e) => run();
        return b;
    }
    static void Check(bool ok, string why)
    {
        if (!ok) throw new InvalidOperationException(why);
    }
    static async Task<int> Attempt(IntPtr hwnd, string name, string action, bool revoke)
    {
        int reads = 0;
        var target = new NativeTarget { id = "fixture", name = name, turn = "t1", action = action,
            daemon = Process.GetCurrentProcess().Id, owner = Process.GetCurrentProcess().Id, code = 503 };
        var result = await Task.Run(() => NativeContinue.CheckWindow(
            () => ++reads > 1 && revoke ? null : target, false, () => AutomationElement.FromHandle(hwnd), () => 1u));
        await Task.Delay(100);
        return result;
    }
    [STAThread]
    public static int Main()
    {
        int rc = 1, visits = 0, resumed = 0, continued = 0, wrong = 0;
        var app = new Application();
        var w = new Window { Left = -16300, Top = -16000, Width = 650, Height = 480,
            ShowActivated = false, ShowInTaskbar = false, Title = "Pilot isolated test" };
        var doc = new Document();
        AutomationProperties.SetAutomationId(doc, "RootWebArea");
        var panel = new StackPanel();
        doc.Content = panel;
        w.Content = doc;
        var text = new TextBlock();
        var edit = new Composer();
        var queue = new GroupBox();
        var rail = new StackPanel();
        queue.Content = rail;
        string active = "Original";
        Action<string> go = name => {
            active = name;
            AutomationProperties.SetName(doc, name);
            text.Text = name == "Network" ? "unexpected status 503 Service Unavailable" : name;
            queue.Visibility = name == "Paused" ? Visibility.Visible : Visibility.Collapsed;
            if (name == "Queued") visits++;
        };
        foreach (string title in new[] { "Original", "Queued", "Paused", "Interrupted", "Network" })
        {
            string t = title;
            panel.Children.Add(Make(t, "x sidebar-item", () => go(t)));
        }
        var activeItem = Make("Active", "x sidebar-item", () => wrong++);
        var spinner = new System.Windows.Controls.Primitives.StatusBar();
        AutomationProperties.SetName(spinner,"Working");
        spinner.Items.Add("Working");
        activeItem.Content = spinner;
        panel.Children.Add(activeItem);
        panel.Children.Add(text);
        panel.Children.Add(queue);
        rail.Children.Add(new TextBlock { Text = "由于你中断了当前响应，队列已暂停" });
        rail.Children.Add(Make("继续", "no-drag", () => { if (active == "Paused") resumed++; else wrong++; }));
        rail.Children.Add(Make("排队消息操作", "no-drag", () => wrong++));
        var bar = new StackPanel();
        panel.Children.Add(new GroupBox { Content = bar });
        bar.Children.Add(edit);
        bar.Children.Add(Make("Continue", "other", () => wrong++));
        var sendButton = Make("Send", "size-token-button-composer", () => wrong++);
        bar.Children.Add(sendButton);
        bar.Children.Add(Make("继续", "size-token-button-composer", () => {
            if (active == "Interrupted" || active == "Network") continued++; else wrong++;
        }));
        go("Original");
        w.Loaded += async (s, e) => {
            try
            {
                IntPtr handle = new WindowInteropHelper(w).Handle;
                int r = await Attempt(handle, "Queued", "visit", true);
                Check(r == 14 && visits == 0, "Revoked visit changed chat. Code " + r);
                edit.Text = "unsent";
                r = await Attempt(handle, "Queued", "visit", false);
                Check(r == 11 && visits == 0 && edit.Text == "unsent", "Draft was disturbed. Code " + r);
                edit.Clear();
                r = await Attempt(handle, "Queued", "visit", false);
                Check(r == 0 && active == "Original" && visits == 1 && wrong == 0, "Queue visit failed. Code " + r);
                r = await Attempt(handle, "Paused", "resumeQueue", false);
                Check(r == 0 && active == "Original" && resumed == 1 && wrong == 0, "Queue resume failed. Code " + r);
                r = await Attempt(handle, "Interrupted", "resumeTurn", false);
                Check(r == 0 && active == "Original" && continued == 1 && wrong == 0, "One-shot resume failed. Code " + r);
                r = await Attempt(handle, "Network", "network", false);
                Check(r == 0 && active == "Original" && continued == 2 && wrong == 0, "Network recovery failed. Code " + r);
                var scan = await Task.Run(() => NativeContinue.ScanSidebar(new[] {"Interrupted","Paused","Missing","Active"},
                    () => AutomationElement.FromHandle(handle)));
                Check(scan["Interrupted"] == "check" && scan["Missing"] == "title", "Sidebar did not distinguish a missing thread.");
                Check(scan["Active"] == "active", "A processing indicator was missed.");
                r = await Attempt(handle, "Active", "checkTurn", false);
                Check(r == 17 && active == "Original" && wrong == 0, "Active thread was opened or resumed.");
                r = await Attempt(handle, "Interrupted", "checkTurn", false);
                Check(r == 17 && active == "Original" && continued == 2 && wrong == 0, "Enabled Send was not respected.");
                sendButton.IsEnabled = false;
                r = await Attempt(handle, "Interrupted", "checkTurn", false);
                Check(r == 0 && active == "Original" && continued == 3 && wrong == 0, "Stale-running check missed native Continue. Code " + r);
                r = await Attempt(handle, "Paused", "checkQueue", false);
                Check(r == 0 && active == "Original" && resumed == 2 && wrong == 0, "Pause check used the wrong Continue.");
                r = await Attempt(handle, "Paused", "checkTurn", false);
                Check(r == 14 && active == "Original" && resumed == 2 && continued == 3 && wrong == 0, "Unexpected queue was ignored.");
                r = await Attempt(handle, "Interrupted", "checkTurn", true);
                Check(r == 14 && active == "Original" && continued == 3 && wrong == 0, "Revoked check clicked Continue.");
                Console.WriteLine("PASS sidebar scan, stale running records, Send blocker, separate queue and composer, revocation");
                Console.WriteLine("PASS isolated window, draft and revocation, idle queue, two Continue buttons, interruption, network and return");
                rc = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine("FAIL " + ex); }
            finally { w.Close(); }
        };
        app.Run(w);
        return rc;
    }
}
