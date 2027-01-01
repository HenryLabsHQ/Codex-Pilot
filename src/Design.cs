using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Runtime.InteropServices;

namespace CodexRalphController
{
    internal sealed partial class Controller
    {
        public Window Window { get; private set; }

        T N<T>(string key)
            where T : class
        {
            return (T)Window.FindName(key);
        }

        Button B(string key)
        {
            return N<Button>(key);
        }

        TextBlock L(string key)
        {
            return N<TextBlock>(key);
        }

        TextBox E(string key)
        {
            return N<TextBox>(key);
        }

        void Show(string key, bool visible)
        {
            N<UIElement>(key).Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        void Click(string name, Action fn)
        {
            B(name).Click += (s, e) => fn();
        }

        Brush Paint(string name)
        {
            return (Brush)Window.FindResource(name);
        }

        bool dark, large;
        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);
        void TrimWindow()
        {
            var handle = new WindowInteropHelper(Window).Handle;
            if (handle == IntPtr.Zero)
                return;
            int round = 2, dim = dark ? 1 : 0;
            try
            {
                DwmSetWindowAttribute(handle, 33, ref round, 4);
                DwmSetWindowAttribute(handle, 20, ref dim, 4);
            }
            catch
            {
            }
        }

        void SetTheme(bool value, bool persist)
        {
            dark = value;
            string[] keys =
            {
                "Page",
                "Side",
                "Card",
                "Ink",
                "Muted",
                "Line",
                "Hair",
                "Wash",
                "Track",
                "Off",
                "Selected",
                "Hover",
                "Press",
                "FocusLine"
            };
            string[] colors = (value ? "1D1D1F 171719 28282A F5F5F5 ABABAF 3D3D40 333336 2B2B2E 101012 65656A 333336 12FFFFFF 30FFFFFF 85858B" : "FFFFFF F6F6F7 FFFFFF 18181A 69696F DFDFe2 EAEAEC F4F4F5 EAEAEC BCBDC2 E7E7E9 11000000 26000000 99999F").Split(' ');
            for (int i = 0; i < keys.Length; i++)
            {
                var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + colors[i]));
                brush.Freeze();
                Application.Current.Resources[keys[i]] = brush;
            }

            if (Window == null)
                return;
            N<System.Windows.Shapes.Path>("ThemeShape").Data = Geometry.Parse(dark ? "M17 12 A5 5 0 1 1 7 12 A5 5 0 1 1 17 12 M12 1 V3 M12 21 V23 M1 12 H3 M21 12 H23 M4 4 L5.5 5.5 M18.5 18.5 L20 20 M4 20 L5.5 18.5 M18.5 5.5 L20 4" : "M21 13.5 A9 9 0 1 1 10.5 3 A7.4 7.4 0 0 0 21 13.5 Z");
            B("Theme").ToolTip = dark ? Language.Pick("切换浅色模式", "Switch to light mode") : Language.Pick("切换深色模式", "Switch to dark mode");
            TrimWindow();
            if (persist)
                try
                {
                    Directory.CreateDirectory(home);
                    File.WriteAllText(Path.Combine(home, "ralph-appearance.txt"), dark ? "dark" : "light");
                }
                catch
                {
                    Note(Language.Pick("本次已切换，外观偏好未能保存", "Theme changed but could not be saved"));
                }
        }

        void InitWindow()
        {
            bool night = false;
            try
            {
                night = File.ReadAllText(Path.Combine(home, "ralph-appearance.txt")).Trim() == "dark";
            }
            catch
            {
            }

            SetTheme(night, false);
            using (var stream = typeof(Controller).Assembly.GetManifestResourceStream("Shell.xaml"))
                Window = (Window)System.Windows.Markup.XamlReader.Load(stream);
            SetTheme(night, false);
            Window.SourceInitialized += (s, e) => TrimWindow();
            var wa = SystemParameters.WorkArea;
            Window.Width = Math.Min(Window.Width, wa.Width);
            Window.Height = Math.Min(Window.Height, wa.Height);
            Window.MinHeight = Math.Min(Window.MinHeight, wa.Height);
            Window.MinWidth = Math.Min(Window.MinWidth, wa.Width);
            Window.StateChanged += (s, e) =>
            {
                bool max = Window.WindowState == WindowState.Maximized;
                N<Border>("Frame").Padding = max ? new Thickness(SystemParameters.WindowResizeBorderThickness.Left + 4) : new Thickness(0);
            };
            Window.SizeChanged += (s, e) =>
            {
                bool tight = Window.ActualWidth < 1070;
                N<ColumnDefinition>("SideColumn").Width = new GridLength(tight ? 254 : 296);
                N<Grid>("EditorPage").Margin = tight || Window.ActualHeight < 730 ? new Thickness(22, 16, 22, 16) : new Thickness(34, 24, 34, 23);
                N<Grid>("Parameters").Margin = Window.ActualHeight < 730 ? new Thickness(0, 14, 0, 13) : new Thickness(0, 24, 0, 22);
                N<DockPanel>("ThreadHeader").Margin = new Thickness(0, 0, 0, Window.ActualHeight < 730 ? 14 : 24);
            };
            Click("Minimize", () => Window.WindowState = WindowState.Minimized);
            Click("Maximize", () => Window.WindowState = Window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
            Click("Close", () => Window.Close());
            Click("Theme", () => SetTheme(!dark, true));
            Click("ClearSearch", () => E("Search").Clear());
            Click("CopyId", () =>
            {
                try
                {
                    if (current != null)
                    {
                        Clipboard.SetText(current);
                        Note(Language.Pick("已复制对话 ID", "Thread ID copied"));
                    }
                }
                catch
                {
                    Note(Language.Pick("剪贴板正被占用", "Clipboard is busy"));
                }
            });
            Click("Expand", () => Expand(!large));
            Click("Folder", () =>
            {
                try
                {
                    Directory.CreateDirectory(hooks);
                    System.Diagnostics.Process.Start("explorer.exe", "\"" + hooks + "\"");
                }
                catch
                {
                    Note(Language.Pick("打开目录失败", "Could not open the folder"));
                }
            });
            E("Search").TextChanged += (s, e) =>
            {
                Show("SearchHint", E("Search").Text.Length == 0);
                Show("ClearSearch", E("Search").Text.Length > 0);
                RenderRows(true);
            };
            N<RadioButton>("All").Checked += (s, e) => RenderRows(true);
            N<RadioButton>("Checked").Checked += (s, e) => RenderRows(true);
            N<RadioButton>("LogsTab").Checked += (s, e) =>
            {
                Show("UsagePage", false);
                Show("LogPage", true);
                Show("EditorPage", false);
                L("LogFooter").Text = Language.Pick("最近 120 条记录，仅保存在本机。分享前请检查会话名称和内容。", "The last 120 local entries. Check for sensitive details before sharing.");
                RefreshLogs();
            };
            N<RadioButton>("ConfigTab").Checked += (s, e) =>
            {
                Show("UsagePage", false);
                Show("LogPage", false);
                Show("EditorPage", true);
            };
            Window.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
                {
                    e.Handled = true;
                    if (ToolsOpen) return;
                    if (Modal)
                        CommitPreset();
                    else if (N<RadioButton>("ConfigTab").IsChecked == true)
                        SaveEditor();
                }
                else if (e.Key == Key.Escape)
                {
                    if (ToolsOpen)
                        CloseTools();
                    else if (Modal)
                        EndPreset();
                    else if (OnSettings)
                        N<RadioButton>("ConfigTab").IsChecked = true;
                    else if (large)
                        Expand(false);
                    else
                        E("Search").Clear();
                    e.Handled = true;
                }
                else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && !Modal)
                {
                    E("Search").Focus();
                    E("Search").SelectAll();
                    e.Handled = true;
                }
            };
        }

        void Expand(bool value)
        {
            large = value;
            Show("ModeStrip", !large);
            Show("Parameters", !large);
            Show("ThreadHeader", !large);
            B("Expand").ToolTip = large ? Language.Pick("收起编辑区 (Esc)", "Collapse editor (Esc)") : Language.Pick("展开编辑区", "Expand editor");
            E("Prompt").Focus();
        }

        static string StateText(ThreadRow row)
        {
            if (row.approvalRequired) return T("等待确认", "Approval needed");
            if (row.status == "running")
            {
                if (Sleeping(row)) return T("休眠至 ", "Sleeping until ") + LocalTime(row.sleepUntil);
                if (!string.IsNullOrEmpty(row.pauseCheckKey))
                {
                    switch (row.queueWakeState)
                    {
                        case "checking": return T("正在核对原生继续", "Checking Continue");
                        case "waiting": return Clock - row.pauseCheckAt >= 45000 ?
                            T("结果未确认 · 未重复点击", "Unconfirmed · no repeat click") :
                            T("已点继续 · 等待启动", "Resuming · awaiting activity");
                        case "uncertain": return T("结果未确认 · 未重复点击", "Unconfirmed · no repeat click");
                        case "busy": return T("等待输入结束或清空草稿", "Waiting for an empty composer");
                        case "button": return T("未找到原生继续", "Continue unavailable");
                        case "title": return T("请检查侧栏和重名", "Check sidebar and titles");
                        case "window": return T("请打开 Codex 窗口", "Open Codex");
                        case "offline": return T("离线 · 等待恢复", "Offline · waiting");
                    }
                }
                if (row.queued) return T("运行中 · 有排队消息", "Running · message queued");
                if (Stale(row)) return T("疑似卡住 · ", "Check thread · ") +
                    ((Clock - Math.Max(row.lastActivityAt, row.sleepUntil)) / 60000) + T(" 分钟无活动", " min inactive");
                return Language.Pick("运行中", "Running");
            }
            if (!string.IsNullOrEmpty(PauseLabel(row))) return PauseLabel(row);
            if (row.queueUnknown) return T("队列不可读，已暂缓", "Queue unavailable");
            if (row.queued && row.status != "error")
            {
                if (row.queueCount > 1) return T("多条消息待处理 · 查看队列", "Multiple messages · check queue");
                switch (row.queueWakeState)
                {
                    case "busy": return T("已排队 · 等待输入结束", "Queued · waiting for idle");
                    case "window": return T("已排队 · 请打开 Codex", "Queued · open Codex");
                    case "title": return T("已排队 · 检查侧栏和重名", "Queued · check sidebar");
                    case "offline": return T("已排队 · 等待联网", "Queued · offline");
                    case "uncertain": return T("启动未确认 · 查看队列", "Unconfirmed · check queue");
                }
                if (QueueDelayed(row)) return T("排队未启动 · 请打开对话", "Still queued · open thread");
                return T("已排队 · 等待启动", "Queued · awaiting start");
            }
            if (row.queueUnconfirmed) return T("启动未确认 · 查看 Codex", "Start unconfirmed · check Codex");
            switch (row.status)
            {
                case "idle":
                    return Language.Pick("空闲", "Idle");
                case "error":
                    if (row.errorStatus == 401 || row.errorStatus == 403) return T("请检查登录或权限", "Check sign-in or permissions");
                    if (row.errorStatus == 429) return T("请求受限，请查看 Codex", "Rate limited · check Codex");
                    return T("运行异常，请查看 Codex", "Error · check Codex") + (row.errorStatus > 0 ? " " + row.errorStatus : "");
                case "aborted":
                    return Language.Pick("已中断", "Interrupted");
                default:
                    return Language.Pick("历史对话", "Past thread");
            }
        }

        string When(ThreadRow row)
        {
            if (row.updatedAt > 0 && row.updatedAt < 253402300799L)
            {
                var t = DateTimeOffset.FromUnixTimeSeconds(row.updatedAt).LocalDateTime;
                if (t.Date == DateTime.Today)
                    return Language.Pick("今天 ", "Today ") + t.ToString("HH:mm");
                if (t.Date == DateTime.Today.AddDays(-1))
                    return Language.Pick("昨天 ", "Yesterday ") + t.ToString("HH:mm");
                return t.ToString("MM-dd HH:mm");
            }

            return row.updatedStr ?? "";
        }

        string activeSignature = "";
        bool Picked(string id)
        {
            ThreadConfig tc;
            return cfg.threads.TryGetValue(id, out tc) && tc != null && tc.enabled;
        }

        List<ThreadRow> Filtered(bool selectionOnly)
        {
            var q = E("Search").Text.Trim();
            bool checkedOnly = selectionOnly || N<RadioButton>("Checked").IsChecked == true;
            return rows.Where(r => MatchesGroup(r.id) && (!checkedOnly || Picked(r.id)) && (q.Length == 0 || r.name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 || r.id.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
        }

        void UpdateBatchWake()
        {
            var selected = Filtered(true);
            int idle = selected.Count(r => r.status == "idle" && !r.queued && !r.queueUnknown && !r.queueUnconfirmed &&
                !r.approvalRequired && !WaitingForQuota(r) && string.IsNullOrEmpty(r.pauseReason));
            var wake = B("WakeChecked");
            L("WakeCheckedLabel").Text = cfg.enabled ? (scanning ? T("正在检查…", "Checking…") :
                T("检查并继续已勾选", "Resume selected")) : T("唤醒已勾选", "Wake selected");
            AutomationProperties.SetName(wake, L("WakeCheckedLabel").Text);
            wake.IsEnabled = ready && !sending && !starting && !installing && !stopFailed &&
                (cfg.enabled ? !scanning && selected.Count > 0 : idle > 0);
            ToolTipService.SetShowOnDisabled(wake, true);
            wake.ToolTip = cfg.enabled ? T("仅检查当前列表勾选的对话。跳过运行中、休眠和待确认任务，不发模板。",
                "Check the selected chats in this list. Skip running, sleeping or blocked chats. No saved prompts.") :
                idle > 0 ? T("仅向列表内已勾选的空闲对话发送一次指令。", "Send one prompt to each selected idle chat in this list.") :
                selected.Any(r => r.networkError && r.networkRecovery) ?
                    T("网络暂停请点「启动守护」。Pilot 会使用原生「继续」，不发送模板。", "Start monitoring to use Continue without sending a prompt.") :
                    T("当前没有可唤醒的已勾选空闲对话。", "No selected idle chats to wake.");
        }

        void RenderRows(bool scroll = false)
        {
            UpdateUsage();
            var panel = N<StackPanel>("ThreadStack");
            var items = Filtered(false);
            Show("LoadOlder", ready && string.IsNullOrEmpty(groupFilter) && rows.Count >= listLimit && N<RadioButton>("All").IsChecked == true);
            var selected = rows.Count(r => Picked(r.id));
            N<RadioButton>("Checked").Content = Language.Pick("已勾选  ", "Selected  ") + selected;
            UpdateBatchWake();
            Show("Empty", items.Count == 0 && B("LoadOlder").Visibility != Visibility.Visible);
            L("Empty").Text = readError ? Language.Pick("读取失败，请点刷新", "Read failed. Refresh to retry.") : rows.Count == 0 ? Language.Pick("暂无可用对话", "No threads yet") : E("Search").Text.Length > 0 ? Language.Pick("没有匹配的对话", "No matching threads") : Language.Pick("还没有勾选对话", "No threads selected");
            if (groupFilter != null && !readError && items.Count == 0)
                L("Empty").Text = T("此分组没有匹配的对话", "No matching threads in this group");
            if (scroll)
                N<ScrollViewer>("Scroller").ScrollToTop();
            string signature = current + "|" + string.Join("|", items.Select(r => r.id + ":" + r.name + ":" + When(r) + ":" + StateText(r) + ":" + Picked(r.id) + ":" + drafts.ContainsKey(r.id)));
            if (activeSignature == signature)
                return;
            activeSignature = signature;
            double offset = N<ScrollViewer>("Scroller").VerticalOffset;
            panel.Children.Clear();
            foreach (var row in items)
            {
                var id = row.id;
                bool chosen = current == id;
                var entry = new Border
                {
                    CornerRadius = new CornerRadius(12),
                    Margin = new Thickness(1, 1, 1, 2),
                    Height = 62,
                    Padding = new Thickness(5, 0, 2, 0)
                };
                entry.SetResourceReference(Border.BackgroundProperty, chosen ? "Selected" : "Side");
                entry.MouseEnter += (s, e) => entry.SetResourceReference(Border.BackgroundProperty, chosen ? "Selected" : "Hover");
                entry.MouseLeave += (s, e) => entry.SetResourceReference(Border.BackgroundProperty, chosen ? "Selected" : "Side");
                var box = new Grid();
                box.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(33) });
                box.ColumnDefinitions.Add(new ColumnDefinition());
                var pick = new CheckBox
                {
                    IsChecked = Picked(id),
                    Style = (Style)Window.FindResource("Pick"),
                    ToolTip = Language.Pick("加入或移出守护列表", "Include in monitoring")
                };
                AutomationProperties.SetName(pick, Language.Pick("勾选 ", "Select ") + row.name);
                pick.Click += (s, e) =>
                {
                    if (!SetPicked(row, pick.IsChecked == true))
                        pick.IsChecked = Picked(id);
                };
                box.Children.Add(pick);
                var labels = new Grid
                {
                    Margin = new Thickness(6, 0, 7, 0),
                    Background = Brushes.Transparent,
                    Focusable = true,
                    Cursor = Cursors.Hand,
                    ToolTip = row.name + (GroupOf(id) == "" ? "" : "\n" + GroupOf(id))
                };
                labels.RowDefinitions.Add(new RowDefinition { Height = new GridLength(33) });
                labels.RowDefinitions.Add(new RowDefinition());
                var title = new TextBlock
                {
                    Text = row.name,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    FontWeight = chosen ? FontWeights.DemiBold : FontWeights.Normal,
                    FontSize = 14,
                    Margin = new Thickness(0, 0, 0, 3)
                };
                var info = new TextBlock
                {
                    Text = (drafts.ContainsKey(id) ? Language.Pick("草稿", "Draft") : StateText(row)) +
                        (row.networkError ? "" : "   ·   " + When(row)),
                    ToolTip = StateText(row) + "   ·   " + When(row),
                    FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 1, 0, 0)
                };
                info.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
                Grid.SetRow(info, 1);
                labels.Children.Add(title);
                labels.Children.Add(info);
                Grid.SetColumn(labels, 1);
                labels.MouseLeftButtonUp += (s, e) => SelectThread(id);
                labels.KeyDown += (s, e) =>
                {
                    if (e.Key == Key.Enter || e.Key == Key.Space)
                    {
                        SelectThread(id);
                        e.Handled = true;
                    }
                };
                AutomationProperties.SetName(labels, row.name);
                box.Children.Add(labels);
                entry.Child = box;
                panel.Children.Add(entry);
            }

            if (!scroll && offset > 0)
                N<ScrollViewer>("Scroller").ScrollToVerticalOffset(offset);
        }

        void Header()
        {
            var row = rows.FirstOrDefault(x => x.id == current);
            L("ThreadTitle").Text = row == null ? Language.Pick("选择一个对话", "Select a thread") : row.name;
            L("ThreadTitle").ToolTip = row == null ? null : row.name + (GroupOf(row.id) == "" ? "" : "\n" + GroupOf(row.id));
            L("ThreadMeta").Text = row == null ? Language.Pick("从左侧选择对话，或编辑全局默认指令", "Choose a thread or edit the default prompt") : StateText(row) + "    ·    " + When(row) + Language.Pick("    ·    已循环 ", "    ·    Turns  ") + row.loopCount + Language.Pick(" 次    ·    ", "    ·    ") + row.id.Substring(0, Math.Min(8, row.id.Length));
            B("CopyId").Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
            B("CopyId").ToolTip = row == null ? null : Language.Pick("复制对话 ID\n", "Copy thread ID\n") + row.id;
            B("WakeOne").IsEnabled = ready && !sending && !starting && row != null && !row.queued && row.status == "idle" && !row.queueUnknown && !row.queueUnconfirmed;
            B("WakeOne").ToolTip = row != null && row.status == "running" ? Language.Pick("对话正在运行", "Thread is running") : row != null && row.queued ? Language.Pick("对话已在队列中", "Thread is already queued") : Language.Pick("向当前对话发送一次已保存的指令", "Send the saved prompt to this thread once");
            UpdateThreadInfo(row);
            N<CheckBox>("UseDefault").IsEnabled = row != null;
            E("Phrase").IsEnabled = E("Loops").IsEnabled = row != null;
        }

        void Status()
        {
            Header();
            RenderGuardTools();
            bool on = cfg.enabled;
            if (prefs != null && OnSettings) RenderUpdateAction();
            bool retry = stopFailed;
            L("Status").Text = retry ? Language.Pick("停止未完成", "Stop failed") : starting ? Language.Pick("正在启动", "Starting") : on ? Language.Pick("守护中", "Active") : Language.Pick("待机中", "Idle");
            L("GuardText").Text = retry ? Language.Pick("重试停止", "Retry stop") : starting ? Language.Pick("正在启动", "Starting") : on ? Language.Pick("停止守护", "Stop") : Language.Pick("启动守护", "Start");
            AutomationProperties.SetName(B("Guard"), L("GuardText").Text);
            N<System.Windows.Shapes.Path>("GuardShape").Data = Geometry.Parse(on || retry ? "M5 5 H19 V19 H5 Z" : "M6 4 L19 12 L6 20 Z");
            N<System.Windows.Shapes.Ellipse>("StatusDot").SetResourceReference(System.Windows.Shapes.Shape.FillProperty, on ? "Ink" : "Off");
            B("Guard").IsEnabled = !starting && ((!sending && !preflighting) || on);
            UpdateBatchWake();
            var ids = rows.Where(r => Picked(r.id)).Select(r => r.name).ToArray();
            B("Guard").ToolTip = on ? Language.Pick("停止后不会撤回已发送的任务", "Stopping leaves submitted tasks in place") : ids.Length == 0 ? Language.Pick("请先勾选对话", "Select a thread first") : Language.Pick("对全部 ", "Monitor all ") + ids.Length + Language.Pick(" 个已勾选对话开启守护\n", " selected threads\n") + string.Join("\n", ids.Take(8));
            L("EngineInfo").Text = (HookInstalled() ? Language.Pick("Stop Hook 已配置", "Stop hook configured") : Language.Pick("未检测到 Stop Hook 配置", "No stop hook configured")) + "    ·    " + (Alive() ? Language.Pick("守护进程运行中", "Monitor running") : Language.Pick("守护进程未启动", "Monitor stopped"));
            if (prefs != null) UpdateHealthLabel();
        }
    }
}
