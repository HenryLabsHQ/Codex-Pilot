using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Diagnostics;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

[assembly: System.Reflection.AssemblyTitle("Codex Pilot")]
[assembly: System.Reflection.AssemblyCompany("HenryLabsHQ")]
[assembly: System.Reflection.AssemblyProduct("Codex Pilot")]
[assembly: System.Reflection.AssemblyDescription("Unofficial Windows companion for local Codex threads")]
[assembly: System.Reflection.AssemblyVersion("2.1.0.9")]
[assembly: System.Reflection.AssemblyInformationalVersion("2.1.0-beta.9")]
namespace CodexRalphController
{
    internal static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length > 0 && (args[0] == "--uninstall" || args[0] == "--remove-copy"))
            {
                Environment.ExitCode = Removal.Run(args);
                return;
            }
            if (args.Length > 0 && args[0] == "--native-continue")
            {
                Environment.ExitCode = args.Length == 2 ? NativeContinue.Run(args[1]) : 14;
                return;
            }
            bool first;
            using (var mutex = new System.Threading.Mutex(true, @"Local\CodexRalphController_ManualGuard", out first))
            {
                if (!first)
                {
                    try
                    {
                        using (var signal = System.Threading.EventWaitHandle.OpenExisting(Controller.RestoreEvent))
                            if (signal.Set()) return;
                    }
                    catch (System.Threading.WaitHandleCannotBeOpenedException) { }
                    var self = Process.GetCurrentProcess();
                    foreach (var p in Process.GetProcessesByName(self.ProcessName))
                        if (p.Id != self.Id && p.SessionId == self.SessionId && p.MainWindowHandle != IntPtr.Zero)
                        {
                            if (IsIconic(p.MainWindowHandle))
                                ShowWindow(p.MainWindowHandle, 9);
                            SetForegroundWindow(p.MainWindowHandle);
                            break;
                        }

                    return;
                }

                try
                {
                    var app = new Application();
                    string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    var c = new Controller(Path.Combine(profile, ".codex"), true);
                    try { app.Run(c.Window); }
                    catch (Exception ex) { c.RecordInterruptedExit(ex); throw; }
                    finally { c.CleanupOnExit(); }
                }
                catch (Exception ex)
                {
                    MessageBox.Show(Language.Pick("控制台遇到错误，将退出。", "Codex Pilot encountered an error and will close. ") + ex.GetBaseException().Message, Language.Pick("Codex 永动控制台", "Codex Pilot"), MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hwnd, int mode);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool IsIconic(IntPtr hwnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SetForegroundWindow(IntPtr hwnd);
    }

    internal sealed partial class Controller
    {
        readonly string home, hooks, file;
        readonly JavaScriptSerializer json = new JavaScriptSerializer
        {
            MaxJsonLength = 16 * 1024 * 1024
        };
        readonly DispatcherTimer timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(4)
        };
        readonly bool poll;
        RalphConfig cfg;
        List<ThreadRow> rows = new List<ThreadRow>();
        string current, globalDraft;
        bool loading, ready, readError, closing, sending, starting, stopFailed;
        int presetIndex;
        class Draft
        {
            public bool Global;
            public string Custom, Phrase, Loops;
        }

        readonly Dictionary<string, Draft> drafts = new Dictionary<string, Draft>();
        bool Global
        {
            get
            {
                return N<CheckBox>("UseDefault").IsChecked == true;
            }
        }

        bool Modal
        {
            get
            {
                return N<Grid>("Overlay").Visibility == Visibility.Visible || ToolsOpen;
            }
        }

        bool ExpandedDirty
        {
            get
            {
                return globalDraft != null || drafts.Count > 0 || E("Delay").Text != cfg.delaySeconds.ToString() || E("MinTurn").Text != cfg.minTurnSeconds.ToString();
            }
        }

        internal Controller(string profileHome, bool polling)
        {
            home = profileHome;
            poll = polling;
            file = Path.Combine(home, "ralph-loop-config.json");
            hooks = Path.Combine(home, "hooks");
            Language.Init(home);
            ReadConfig();
            InitWindow();
            loading = true;
            E("Delay").Text = cfg.delaySeconds.ToString();
            E("MinTurn").Text = cfg.minTurnSeconds.ToString();
            ReloadPresets(0);
            WireEditor();
            WirePilot();
            WireSettings();
            WireDesktop();
            WireGuardTools();
            WirePauseChecks();
            loading = false;
            LoadEditor();
            Header();
            Status();
            Click("Refresh", async () =>
            {
                await Refresh(true);
            });
            Click("WakeOne", async () =>
            {
                await Wake(false);
            });
            Click("WakeChecked", async () =>
            {
                if (cfg.enabled) await CheckPaused(false, null);
                else await Wake(true);
            });
            Click("Guard", async () =>
            {
                await ToggleGuard();
            });
            Click("DismissGuardNotice", HideGuardNotice);
            Click("StartCurrent", async () => await StartCurrentThread());
            Window.Closing += (s, e) =>
            {
                if (installing && !installReady) { e.Cancel = true; return; }
                if (!closing && !installReady && !exitRequested && prefs.trayOnClose && tray != null)
                {
                    e.Cancel = true;
                    Window.Hide();
                    return;
                }
                if (poll && (ExpandedDirty || (Modal && !ToolsOpen)) && MessageBox.Show(Window, Language.Pick("还有未保存的编辑。关闭会丢弃这些草稿，确定关闭吗？", "Close and discard your unsaved edits?"), Language.Pick("未保存的更改", "Unsaved changes"), MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }

                closing = true;
                if (!StopGuard())
                {
                    closing = false;
                    e.Cancel = true;
                    return;
                }

                RecoveryLog(installReady ? "PILOT_UPDATE_EXIT" : sessionEnding ? "PILOT_WINDOWS_EXIT" : "PILOT_CLEAN_EXIT");
                timer.Stop();
                updateTimer.Stop();
                DisposeDesktop();
            };
            if (poll)
            {
                timer.Tick += async (s, e) => await Refresh(false, true);
                Window.IsVisibleChanged += (s,e) => { if (Window.IsVisible) lastInventory = 0; };
                Window.StateChanged += (s,e) => { if (Window.WindowState != WindowState.Minimized) lastInventory = 0; };
                Window.Loaded += async (s, e) =>
                {
                    timer.Start();
                    await Refresh(false);
                    ShowPreviousExit();
                };
            }
        }

        void ReadConfig()
        {
            if (File.Exists(file))
            {
                cfg = json.Deserialize<RalphConfig>(File.ReadAllText(file, Encoding.UTF8).TrimStart('\uFEFF'));
                if (cfg == null)
                    throw new InvalidDataException(Language.Pick("配置为空，已保留原文件。", "Empty configuration. The original file was preserved."));
            }
            else
            {
                cfg = new RalphConfig
                {
                    mode = "hybrid",
                    delaySeconds = 4,
                    minTurnSeconds = 25,
                    maxInlineBlocks = 3,
                    defaultPrompt = Language.Pick("继续完成当前任务，汇报进展和验证结果。", "Continue the current task. Report progress and verification results.")
                };
            }

            if (cfg.stallLimit < 2 || cfg.stallLimit > 100) cfg.stallLimit = 3;
            if (!ValidInterval(cfg.forceIntervalSeconds)) cfg.forceIntervalSeconds = 30;
            if (cfg.threads == null)
                cfg.threads = new Dictionary<string, ThreadConfig>();
            if (cfg.presets == null)
                cfg.presets = new List<PresetItem>();
            if (cfg.presets.Any(p => p == null) || cfg.threads.Values.Any(t => t == null))
                throw new InvalidDataException(Language.Pick("模板或对话配置有误，已保留原文件。", "Invalid template or thread settings. The original file was preserved."));
            cfg.groups = (cfg.groups ?? new List<string>()).Concat(cfg.threads.Values.Select(t => t.group))
                .Where(g => !string.IsNullOrWhiteSpace(g)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            interruptedOnOpen = cfg.enabled;
            if (cfg.enabled)
            {
                cfg.enabled = false;
                cfg.ownerPid = 0;
                Write(cfg);
            }
        }

        void Write(RalphConfig next)
        {
            Directory.CreateDirectory(home);
            string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, json.Serialize(next), new UTF8Encoding(false));
                if (File.Exists(file))
                    File.Replace(temp, file, null);
                else
                    File.Move(temp, file);
            }
            finally
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
        }

        // Publish the new in-memory settings only after the atomic file replacement.
        bool Change(Action<RalphConfig> edit)
        {
            try
            {
                var copy = json.Deserialize<RalphConfig>(json.Serialize(cfg));
                edit(copy);
                Write(copy);
                cfg = copy;
                return true;
            }
            catch (Exception ex)
            {
                Note(Language.Pick("保存失败，原配置已保留", "Save failed. Your previous settings are intact."));
                if (poll)
                    MessageBox.Show(Window, ex.Message, Language.Pick("保存失败", "Save failed"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
        }

        static ThreadConfig Ensure(RalphConfig c, string id, string name)
        {
            ThreadConfig t;
            if (!c.threads.TryGetValue(id, out t))
            {
                t = new ThreadConfig
                {
                    name = name,
                    useDefaultPrompt = true,
                    prompt = "",
                    stopPhrase = ""
                };
                c.threads[id] = t;
            }

            return t;
        }

        bool SetPicked(ThreadRow r, bool value)
        {
            if (starting || installing || preflighting) return false;
            if (!Change(c =>
            {
                var t = Ensure(c, r.id, r.name);
                if (t.enabled != value) t.pauseRequest = null;
                t.enabled = value;
                t.name = r.name;
            }))
                return false;
            HideGuardNotice();
            RenderRows();
            Status();
            if (!cfg.enabled)
                Note(value ? Language.Pick("已勾选，启动守护后生效", "Selected for monitoring") : Language.Pick("已取消勾选", "Deselected"));
            return true;
        }

        internal void SetRows(List<ThreadRow> list)
        {
            rows = list.Where(r => r != null && !string.IsNullOrWhiteSpace(r.id)).GroupBy(r => r.id).Select(g => g.First()).ToList();
            ObserveChanges(rows);
            foreach (var r in rows)
                r.name = string.IsNullOrWhiteSpace(r.name) ? r.id : r.name.Replace("\n", " ").Replace("\r", " ");
            ready = true;
            readError = false;
            if (current == null || !rows.Any(r => r.id == current))
            {
                HideGuardNotice();
                current = rows.Count == 0 ? null : rows[0].id;
                LoadEditor();
            }

            RenderRows();
            Status();
        }

        internal void SelectThread(string id)
        {
            if (!rows.Any(r => r.id == id) || Modal)
                return;
            N<RadioButton>("ConfigTab").IsChecked = true;
            if (current == id)
                return;
            HideGuardNotice();
            current = id;
            LoadEditor();
            Header();
            RenderRows();
        }

        Draft Initial(string id)
        {
            ThreadConfig t = null;
            if (id != null)
                cfg.threads.TryGetValue(id, out t);
            return new Draft
            {
                Global = t == null || t.useDefaultPrompt || string.IsNullOrWhiteSpace(t.prompt),
                Custom = t == null || string.IsNullOrWhiteSpace(t.prompt) ? null : t.prompt,
                Phrase = t == null ? "" : (t.stopPhrase ?? ""),
                Loops = t == null ? "0" : t.maxLoops.ToString()
            };
        }

        Draft DraftFor(string id)
        {
            Draft d;
            return id != null && drafts.TryGetValue(id, out d) ? d : Initial(id);
        }

        static string Canon(string value)
        {
            return (value ?? "").Replace("\r\n", "\n");
        }

        string GlobalText
        {
            get
            {
                return globalDraft ?? cfg.defaultPrompt ?? "";
            }
        }

        void LoadEditor()
        {
            loading = true;
            var d = DraftFor(current);
            N<CheckBox>("UseDefault").IsChecked = d.Global;
            E("Prompt").Text = d.Global ? GlobalText : (d.Custom ?? GlobalText);
            E("Phrase").Text = d.Phrase;
            E("Loops").Text = d.Loops;
            int match = cfg.presets.FindIndex(p => Canon(p.prompt).Trim() == Canon(E("Prompt").Text).Trim());
            if (match >= 0)
                N<ComboBox>("Presets").SelectedIndex = match;
            loading = false;
            EditorMeta();
            Hint();
        }

        // A global draft is shared. Custom text, limits and stop phrases are per thread.
        void CaptureDraft(bool switchMode)
        {
            if (loading)
                return;
            var d = DraftFor(current);
            var old = Initial(current);
            d.Loops = E("Loops").Text;
            d.Phrase = E("Phrase").Text;
            if (!switchMode)
            {
                if (Global)
                    globalDraft = Canon(E("Prompt").Text) == Canon(cfg.defaultPrompt) ? null : E("Prompt").Text;
                else
                    d.Custom = E("Prompt").Text;
            }

            d.Global = Global;
            if (current != null)
            {
                if (d.Global == old.Global && Canon(d.Custom) == Canon(old.Custom) && d.Phrase == old.Phrase && d.Loops == old.Loops)
                    drafts.Remove(current);
                else
                    drafts[current] = d;
            }

            if (switchMode)
                LoadEditor();
            else
            {
                EditorMeta();
                Hint();
            }
        }

        void EditorMeta()
        {
            L("Count").Text = E("Prompt").Text.Length.ToString("N0") + Language.Pick(" 字符", " characters");
            Show("Placeholder", E("Phrase").Text.Length == 0);
            L("LoopsHint").Text = E("Loops").Text == "0" ? Language.Pick("不限", "Unlimited") : Language.Pick("轮", " turns");
        }

        void Note(string text)
        {
            L("Feedback").Text = text;
            L("Feedback").ToolTip = text;
            if (N<RadioButton>("LogsTab").IsChecked == true)
                L("LogFooter").Text = text;
        }

        void Hint()
        {
            bool dirty = (Global && globalDraft != null) || (current != null && drafts.ContainsKey(current)) || E("Delay").Text != cfg.delaySeconds.ToString() || E("MinTurn").Text != cfg.minTurnSeconds.ToString();
            Note((dirty ? Language.Pick("未保存   ·   ", "Unsaved   ·   ") : "") + (Global ? Language.Pick("指令适用于所有使用全局默认的对话", "Applies to all threads using the default") : Language.Pick("指令仅适用于当前对话", "Applies only to this thread")));
        }

        void WireEditor()
        {
            foreach (string name in new[]
            {
                "Prompt",
                "Phrase",
                "Loops"
            }

            )
                E(name).TextChanged += (s, e) => CaptureDraft(false);
            foreach (string name in new[]
            {
                "Delay",
                "MinTurn"
            }

            )
                E(name).TextChanged += (s, e) =>
                {
                    if (!loading)
                        Hint();
                };
            N<CheckBox>("UseDefault").Checked += (s, e) => CaptureDraft(true);
            N<CheckBox>("UseDefault").Unchecked += (s, e) => CaptureDraft(true);
            Click("Save", () => SaveEditor());
            Click("EditPreset", () => OpenPreset(N<ComboBox>("Presets").SelectedIndex));
            Click("NewPreset", () => OpenPreset(-1));
            Click("SavePreset", () => CommitPreset());
            Click("CancelPreset", EndPreset);
            Click("Apply", () =>
            {
                int i = N<ComboBox>("Presets").SelectedIndex;
                if (i < 0 || i >= cfg.presets.Count)
                    return;
                E("Prompt").Text = cfg.presets[i].prompt ?? "";
                Note(Global ? Language.Pick("已套用，保存后更新全局默认指令", "Applied. Save to update the default prompt.") : Language.Pick("已套用，保存后更新本对话指令", "Applied. Save to update this thread."));
            });
        }

        bool SaveEditor()
        {
            int loops, delay, min;
            if (!int.TryParse(E("Loops").Text, out loops) || loops < 0 || loops > 99999)
            {
                Note(Language.Pick("最大轮数请填写 0 到 99999", "Enter a turn limit from 0 to 99999"));
                return false;
            }

            if (!int.TryParse(E("Delay").Text, out delay) || delay < 2 || delay > 600)
            {
                Note(Language.Pick("续跑延迟请填写 2 到 600 秒", "Enter a delay from 2 to 600 seconds"));
                return false;
            }

            if (!int.TryParse(E("MinTurn").Text, out min) || min < 5 || min > 300)
            {
                Note(Language.Pick("快速回复阈值请填写 5 到 300 秒", "Enter a fast reply threshold from 5 to 300 seconds"));
                return false;
            }

            string prompt = E("Prompt").Text;
            if (string.IsNullOrWhiteSpace(prompt))
            {
                Note(Language.Pick("请先填写续跑指令", "Enter a follow-up prompt first"));
                return false;
            }

            var row = rows.FirstOrDefault(r => r.id == current);
            if (!Change(c =>
            {
                c.delaySeconds = delay;
                c.minTurnSeconds = min;
                if (Global)
                    c.defaultPrompt = prompt;
                if (row != null)
                {
                    var tc = Ensure(c, current, row.name);
                    tc.maxLoops = loops;
                    tc.stopPhrase = E("Phrase").Text.Trim();
                    tc.useDefaultPrompt = Global;
                    if (!Global)
                        tc.prompt = prompt;
                }
            }))
                return false;
            if (Global)
                globalDraft = null;
            if (current != null)
                drafts.Remove(current);
            loading = true;
            E("Delay").Text = delay.ToString();
            E("MinTurn").Text = min.ToString();
            loading = false;
            RenderRows();
            HideGuardNotice();
            Note((Global ? Language.Pick("全局默认指令已保存", "Default prompt saved") : Language.Pick("对话配置已保存", "Thread settings saved")) + "   ·   " + DateTime.Now.ToString("HH:mm"));
            return true;
        }

        void ReloadPresets(int index)
        {
            var box = N<ComboBox>("Presets");
            box.Items.Clear();
            foreach (var p in cfg.presets)
                box.Items.Add(p.name ?? "");
            bool any = box.Items.Count > 0;
            B("EditPreset").IsEnabled = B("Apply").IsEnabled = box.IsEnabled = any;
            Show("NoPresets", !any);
            if (any)
                box.SelectedIndex = Math.Max(0, Math.Min(index, box.Items.Count - 1));
        }

        void OpenPreset(int i)
        {
            if (i < -1 || i >= cfg.presets.Count)
                return;
            presetIndex = i;
            L("SheetTitle").Text = i < 0 ? Language.Pick("新建模板", "New template") : Language.Pick("编辑模板", "Edit template");
            E("PresetName").Text = i < 0 ? "" : cfg.presets[i].name;
            E("PresetBody").Text = i < 0 ? E("Prompt").Text : cfg.presets[i].prompt;
            L("SheetHint").Text = Language.Pick("只保存模板。要更新对话，请套用后保存配置。", "Only the template changes. Apply and save to update a thread.");
            Show("Overlay", true);
            E("PresetName").Focus();
            if (SystemParameters.ClientAreaAnimation)
            {
                N<Border>("Sheet").BeginAnimation(UIElement.OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(125)));
            }
        }

        void EndPreset()
        {
            Show("Overlay", false);
            E("Prompt").Focus();
        }

        void CommitPreset()
        {
            if (!Modal)
                return;
            string name = E("PresetName").Text.Trim(), body = E("PresetBody").Text;
            if (name.Length == 0 || string.IsNullOrWhiteSpace(body))
            {
                L("SheetHint").Text = Language.Pick("请填写模板名称和内容。", "Enter a name and text for the template.");
                return;
            }

            if (cfg.presets.Where((p, i) => i != presetIndex).Any(p => string.Equals((p.name ?? "").Trim(), name, StringComparison.OrdinalIgnoreCase)))
            {
                L("SheetHint").Text = Language.Pick("已有同名模板，请换个名称。", "That name is in use. Choose a different one.");
                return;
            }

            var item = new PresetItem
            {
                name = name,
                prompt = body
            };
            if (!Change(c =>
            {
                if (presetIndex < 0)
                    c.presets.Add(item);
                else
                    c.presets[presetIndex] = item;
            }))
                return;
            ReloadPresets(presetIndex < 0 ? cfg.presets.Count - 1 : presetIndex);
            EndPreset();
            Note(Language.Pick("模板已保存，套用后可更新对话指令", "Template saved. Apply it to update a prompt."));
        }
    }
}
