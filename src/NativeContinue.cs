using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using Element = System.Windows.Automation.AutomationElement;

namespace CodexRalphController
{
    internal sealed class NativeTarget
    {
        public string name { get; set; }
        public string id { get; set; }
        public string turn { get; set; }
        public string action { get; set; }
        public int code { get; set; }
        public int daemon { get; set; }
        public int owner { get; set; }
    }

    // A short-lived, bounded UI Automation client. Never place the saved prompt in
    // the composer, simulate Enter or use a screen coordinate as a fallback.
    internal static class NativeContinue
    {
        const int NoWindow = 10, Busy = 11, WrongThread = 12, NoButton = 13, Changed = 14, Offline = 15;
        const int Uncertain = 20;
        [StructLayout(LayoutKind.Sequential)]
        struct InputState { public uint size, tick; }
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref InputState info);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        static uint LastInput()
        {
            var state = new InputState { size = 8 };
            return GetLastInputInfo(ref state) ? state.tick : unchecked((uint)Environment.TickCount);
        }

        static NativeTarget Read(string token)
        {
            string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            var r = Commands.RunAsync(Commands.Tool("python.exe"), 4500, "-I", "-B", Path.Combine(home, "hooks",
                "ralph-helper.py"), "native-target", token).GetAwaiter().GetResult();
            if (!r.Ok) return null;
            var t = new JavaScriptSerializer().Deserialize<NativeTarget>(r.Output);
            if (t == null || string.IsNullOrWhiteSpace(t.name) || string.IsNullOrEmpty(t.id) ||
                string.IsNullOrEmpty(t.turn) || t.daemon <= 0 || t.owner <= 0) return null;
            using (var owner = Process.GetProcessById(t.owner))
            using (var daemon = Process.GetProcessById(t.daemon))
                if (owner.HasExited || daemon.HasExited || !string.Equals(owner.MainModule.FileName,
                    System.Reflection.Assembly.GetExecutingAssembly().Location, StringComparison.OrdinalIgnoreCase)) return null;
            return t;
        }

        static IEnumerable<Element> Controls(Element root, ControlType type)
        {
            return root.FindAll(TreeScope.Descendants, new PropertyCondition(Element.ControlTypeProperty, type))
                .Cast<Element>();
        }
        static IEnumerable<Element> Buttons(Element doc, string title)
        {
            return doc.FindAll(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(Element.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(Element.NameProperty, title))).Cast<Element>();
        }
        static Element Unique(IEnumerable<Element> matches)
        {
            var items = matches.Take(2).ToArray();
            return items.Length == 1 ? items[0] : null;
        }
        static Element Sidebar(Element doc, string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            return Unique(Buttons(doc, name).Where(x => x.Current.ClassName.Split(' ').Contains("sidebar-item")
                && x.Current.IsEnabled && !x.Current.IsOffscreen));
        }
        // The rollout may end in task_started after a crash. The desktop still
        // knows which threads are working. A missing spinner is a reason to
        // inspect a chat, never permission to send a message.
        static bool HasActivity(Element item)
        {
            return item == null || Controls(item, ControlType.StatusBar).Any(x => !x.Current.IsOffscreen);
        }
        internal static Dictionary<string, string> ScanSidebar(string[] titles, Func<Element> locate = null)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                var w = locate == null ? Unique(Element.RootElement.FindAll(TreeScope.Children,
                    Condition.TrueCondition).Cast<Element>().Where(IsDesktop)) : locate();
                var doc = w == null ? null : Document(w);
                if (doc == null) return result;
                foreach (string name in titles.Distinct(StringComparer.Ordinal))
                {
                    var item = Sidebar(doc, name);
                    result[name] = item == null ? "title" : HasActivity(item) ? "active" : "check";
                }
            }
            catch { result.Clear(); }
            return result;
        }
        static bool Blocked(Element doc, string name)
        {
            if (HasActivity(Sidebar(doc, name))) return true;
            return Controls(doc, ControlType.Button).Any(b => !b.Current.IsOffscreen && b.Current.IsEnabled &&
                (Regex.IsMatch(b.Current.Name ?? "", @"^(?:批准|允许一次|始终允许|同意并继续|Approve|Allow once|Always allow|Allow this session)$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
                 (b.Current.ClassName.Split(' ').Contains("size-token-button-composer") &&
                    Regex.IsMatch(b.Current.Name ?? "", @"^(?:Stop|Send|停止|发送|傳送)(?:$|\s)", RegexOptions.IgnoreCase))));
        }
        static Element Document(Element window)
        {
            return Unique(Controls(window, ControlType.Document).Where(d => d.Current.AutomationId == "RootWebArea" &&
                ((ValuePattern)d.GetCurrentPattern(ValuePattern.Pattern)).Current.Value.StartsWith(
                    "app://-/", StringComparison.OrdinalIgnoreCase)));
        }
        static bool IsDesktop(Element w)
        {
            try
            {
                if (w.Current.ClassName != "Chrome_WidgetWin_1" || !w.Current.IsEnabled ||
                    IsIconic((IntPtr)w.Current.NativeWindowHandle) || w.Current.IsOffscreen) return false;
                using (var p = Process.GetProcessById(w.Current.ProcessId))
                {
                    if (!string.Equals(p.ProcessName, "ChatGPT", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(p.ProcessName, "Codex", StringComparison.OrdinalIgnoreCase)) return false;
                    string path = p.MainModule.FileName;
                    return Regex.IsMatch(path, @"\\WindowsApps\\OpenAI\.(Codex|ChatGPT)_[^\\]+\\app\\(ChatGPT|Codex)\.exe$",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                        || Regex.IsMatch(path, @"\\(?:Programs|OpenAI)\\(?:Codex|ChatGPT)\\(?:app\\)?(?:ChatGPT|Codex)\.exe$",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                }
            }
            catch { return false; }
        }
        static bool EmptyEditor(Element scope)
        {
            var edit = Unique(Controls(scope, ControlType.Edit).Where(x => x.Current.ClassName.Split(' ').Contains("ProseMirror")));
            object pattern;
            if (edit == null || !edit.TryGetCurrentPattern(ValuePattern.Pattern, out pattern)) return false;
            var text = ((ValuePattern)pattern).Current.Value;
            return text != null && text.Trim('\n','\r').Length == 0;
        }
        internal static bool IsContinue(string name, string classes)
        {
            return (name == "继续" || name == "Continue" || name == "繼續") &&
                (classes ?? "").Split(' ').Contains("size-token-button-composer");
        }
        internal static bool IsQueueContinue(string name, string classes)
        {
            return (name == "继续" || name == "Continue" || name == "Resume" || name == "繼續") &&
                !(classes ?? "").Split(' ').Contains("size-token-button-composer");
        }
        static Element QueueButton(Element doc)
        {
            // A paused queue and the empty composer can both say "Continue".
            // Require the queue's own menu and pause notice in the same region.
            var matches = new List<Element>();
            foreach (var b in Controls(doc, ControlType.Button).Where(x =>
                IsQueueContinue(x.Current.Name, x.Current.ClassName) && x.Current.IsEnabled && !x.Current.IsOffscreen))
            {
                var group = TreeWalker.RawViewWalker.GetParent(b);
                if (group == null || group.Current.ControlType != ControlType.Group) continue;
                var area = group.Current.BoundingRectangle;
                if (area.IsEmpty || !area.Contains(b.Current.BoundingRectangle) ||
                    Controls(group, ControlType.Edit).Any()) continue;
                var menus = Controls(group, ControlType.Button).Where(x => !x.Current.IsOffscreen &&
                    Regex.IsMatch(x.Current.Name ?? "", @"^(排队消息操作|排隊訊息操作|Queued message actions|Queued message options)$",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
                if (Unique(menus) == null) continue;
                if (Controls(doc, ControlType.Text).Any(x => !x.Current.IsOffscreen &&
                    area.Contains(x.Current.BoundingRectangle) && Regex.IsMatch(x.Current.Name ?? "",
                        @"队列已暂停|佇列已暫停|\bqueue (?:is |was |has been )?paused\b",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))) matches.Add(b);
            }
            return Unique(matches);
        }
        static bool Same(NativeTarget a, NativeTarget b)
        {
            return a != null && b != null && a.id == b.id && a.turn == b.turn && a.name == b.name &&
                a.action == b.action && a.code == b.code && a.daemon == b.daemon && a.owner == b.owner;
        }
        static Element Button(Element doc)
        {
            var button = Unique(Controls(doc, ControlType.Button).Where(x =>
                IsContinue(x.Current.Name, x.Current.ClassName) && !x.Current.IsOffscreen && x.Current.IsEnabled));
            if (button == null) return null;
            Element parent = button;
            for (int i=0; i<6; ++i)
            {
                parent = TreeWalker.RawViewWalker.GetParent(parent);
                if (parent == null || parent.Current.ControlType == ControlType.Document) break;
                if (EmptyEditor(parent)) return button;
            }
            return null;
        }
        static bool MatchesError(Element doc, int code)
        {
            string pattern = code == -1 ? @"(?:使用上限|用量上限|已达到.{0,4}限额|usage limit|hit your limit|quota exceeded)" :
                code > 0 ? @"\b(?:unexpected status|http(?: status)?|status code)[: ]+" + code + @"\b"
                : @"(?:stream disconnected|connection (?:was )?(?:reset|closed|refused|timed out)|timed out|"
                + @"error sending request|unreachable|dns error|econnreset|etimedout|broken pipe|service unavailable|"
                + @"gateway timeout|server overloaded|网络|连接超时|连接已重置|服务器繁忙)";
            var re = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return Controls(doc, ControlType.Text).Any(x => re.IsMatch(x.Current.Name ?? ""));
        }
        static void Click(Element el)
        {
            ((InvokePattern)el.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        }
        static Element WaitFor(Element window, string name)
        {
            var clock = Stopwatch.StartNew();
            do
            {
                Thread.Sleep(90);
                var doc = Document(window);
                if (doc != null && doc.Current.Name == name && EmptyEditor(doc)) return doc;
            } while (clock.ElapsedMilliseconds < 2900);
            return null;
        }

        // Preflight only reads the desktop. It never selects a chat or invokes a control.
        internal static int InspectWindow()
        {
            try
            {
                var candidates = Element.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition)
                    .Cast<Element>().Where(IsDesktop).Take(2).ToArray();
                if (candidates.Length != 1) return candidates.Length;
                return Document(candidates[0]) == null ? 0 : 1;
            }
            catch { return 0; }
        }

        // The daemon waits for a new turn before reporting recovery, even after Invoke.
        internal static int CheckDesktop(Func<NativeTarget> read, bool inspectOnly)
        {
            if (!NetworkInterface.GetIsNetworkAvailable()) return Offline;
            return CheckWindow(read, inspectOnly, () => Unique(Element.RootElement.FindAll(TreeScope.Children,
                Condition.TrueCondition).Cast<Element>().Where(IsDesktop)), LastInput);
        }

        internal static int CheckWindow(Func<NativeTarget> read, bool inspectOnly,
            Func<Element> locate, Func<uint> lastInput)
        {
            Element window = null;
            NativeTarget t = null;
            string original = null;
            bool invoked = false, moved = false;
            uint input = lastInput();
            try
            {
                t = read();
                if (t == null) return Changed;
                bool probe = t.action == "checkTurn" || t.action == "checkQueue";
                bool visit = t.action == "visit", queue = t.action == "resumeQueue" || t.action == "checkQueue",
                    restart = t.action == "resumeTurn" || t.action == "checkTurn";
                if (!visit && !queue && !restart && !string.IsNullOrEmpty(t.action) && t.action != "network") return Changed;
                window = locate();
                if (window == null) return NoWindow;
                var hwnd = (IntPtr)window.Current.NativeWindowHandle;
                if (!inspectOnly && hwnd == GetForegroundWindow() &&
                    unchecked((uint)Environment.TickCount - input) < 2500) return Busy;
                var doc = Document(window);
                if (doc == null) return NoWindow;
                original = doc.Current.Name;
                if (probe && HasActivity(Sidebar(doc, t.name))) return 17;
                if (original != t.name || visit)
                {
                    if (inspectOnly) return WrongThread;
                    if (!Same(t, read())) return Changed;
                    doc = Document(window);
                    if (doc == null || doc.Current.Name != original || IsIconic(hwnd)) return Changed;
                    var dest = Sidebar(doc, t.name);
                    if (dest == null || Sidebar(doc, original) == null) return WrongThread;
                    if (probe && HasActivity(dest)) return 17;
                    if (!EmptyEditor(doc) || lastInput() != input) return Busy;
                    // Visiting an idle thread is itself the one permitted action.
                    if (visit) invoked = true;
                    Click(dest);
                    moved = original != t.name;
                }
                doc = WaitFor(window, t.name);
                if (visit)
                {
                    if (doc == null) return Uncertain;
                    Thread.Sleep(1500);
                    return 0;
                }
                if (doc == null || Sidebar(doc, t.name) == null) return WrongThread;
                if (probe && Blocked(doc, t.name)) return 17;
                var timer = Stopwatch.StartNew();
                while (queue ? QueueButton(doc) == null : Button(doc) == null || (!restart && !MatchesError(doc, t.code)))
                {
                    if (timer.ElapsedMilliseconds > 2500) return NoButton;
                    Thread.Sleep(150);
                    doc = Document(window);
                    if (doc == null || doc.Current.Name != t.name) return WrongThread;
                }
                var fresh = read();
                if (!Same(t, fresh)) return Changed;
                doc = Document(window);
                if (doc == null || doc.Current.Name != t.name || !EmptyEditor(doc) ||
                    (!queue && !restart && !MatchesError(doc, t.code)) || (!queue && QueueButton(doc) != null))
                    return Changed;
                if (probe && Blocked(doc, t.name)) return 17;
                var control = queue ? QueueButton(doc) : Button(doc);
                if (control == null) return NoButton;
                if (lastInput() != input || IsIconic(hwnd)) return Busy;
                if (inspectOnly) return 0;
                // Verify owner liveness again right before invoking the native control.
                using (var daemon = Process.GetProcessById(t.daemon))
                    if (daemon.HasExited) return Changed;
                invoked = true;
                Click(control);
                Thread.Sleep(200);
                return 0;
            }
            catch { return invoked ? Uncertain : Changed; }
            finally
            {
                try
                {
                    if (moved && input == lastInput())
                    {
                        var doc = Document(window);
                        if (doc != null && doc.Current.Name == t.name && EmptyEditor(doc))
                        {
                            var back = Sidebar(doc, original);
                            if (back != null && input == lastInput()) Click(back);
                        }
                    }
                }
                catch { /* A user change or closing the app wins. */ }
            }
        }
        internal static int Run(string token)
        {
            Guid id;
            if (!Guid.TryParseExact(token, "D", out id)) return Changed;
            return CheckDesktop(() => Read(token), false);
        }
    }
}
