using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using CodexRalphController;

// Compile against the application sources with /main:DropdownTests and the
// production Shell.xaml resource. No actual user profile or CLI is needed.
internal static class DropdownTests
{
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    static void CheckHitTests(Window w)
    {
        const uint WM_NCHITTEST = 0x84;
        const int HTCLIENT = 1;
        var button = (Button)w.FindName("Guard");
        var handle = new WindowInteropHelper(w).Handle;
        Assert(handle != IntPtr.Zero && w.Opacity == 1 && w.WindowState == WindowState.Normal, "Invalid hit-test window.");
        Assert(button.ActualWidth > 24 && button.ActualHeight > 8, "Guard has no rendered bounds.");
        foreach (double x in new[] { button.ActualWidth / 2, 7, button.ActualWidth - 7 })
        {
            Point screen = button.PointToScreen(new Point(x, button.ActualHeight / 2));
            int sx = checked((short)Math.Round(screen.X)), sy = checked((short)Math.Round(screen.Y));
            int packed = unchecked((sy << 16) | (sx & 0xffff));
            long hit = SendMessage(handle, WM_NCHITTEST, IntPtr.Zero, new IntPtr(packed)).ToInt64();
            Console.WriteLine("Guard hit test ({0}, {1}) returned {2}", sx, sy, hit);
            Assert(hit == HTCLIENT, "Guard position acts like a title bar instead of a clickable control.");
        }
        Console.WriteLine("PASS center and both inner edges of Guard are HTCLIENT");
    }

    static void Assert(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }

    static void Pump()
    {
        Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
    }

    static void Click(Window window, string name)
    {
        var button = (Button)window.FindName(name);
        Assert(button.IsEnabled, name + " button disabled");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    static void Test()
    {
        var home = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "dropdown-" + Guid.NewGuid().ToString("N"), ".codex");
        Assert(!Directory.Exists(home), "Fixture directory must be new.");
        Directory.CreateDirectory(Path.Combine(home, "hooks"));
        var json = new JavaScriptSerializer();
        var fixture = new RalphConfig {
            enabled = false, mode = "hybrid", delaySeconds = 4, minTurnSeconds = 25, defaultPrompt = "初始值",
            threads = new Dictionary<string, ThreadConfig>(),
            presets = new List<PresetItem> {
                new PresetItem { name = "第一项", prompt = "内容一" },
                new PresetItem { name = "第二项 " + new string('长', 65), prompt = "内容二\r\n多行" },
                new PresetItem { name = "第三项", prompt = "内容三" }
            }
        };
        var config = Path.Combine(home, "ralph-loop-config.json");
        File.WriteAllText(config, json.Serialize(fixture), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(home, "ralph-language.txt"), "zh");
        var c = new Controller(home, false);
        c.SetRows(new List<ThreadRow> { new ThreadRow { id="fixture", name="测试", status="idle" } });
        Window w = c.Window;
        w.WindowStartupLocation = WindowStartupLocation.Manual;
        w.Left = SystemParameters.VirtualScreenLeft - w.Width - 5000;
        w.Top = SystemParameters.VirtualScreenTop - w.Height - 5000;
        w.ShowInTaskbar = false;
        w.ShowActivated = false;
        w.Show();
        w.UpdateLayout();
        Pump();
        var box = (ComboBox)w.FindName("Presets");
        box.ApplyTemplate();
        var popup = (Popup)box.Template.FindName("PART_Popup", box);
        Assert(box.Items.Count == 3 && popup != null, "Missing template choices or popup.");
        popup.Child.Opacity = 0;
        popup.Child.IsHitTestVisible = false;
        popup.PopupAnimation = PopupAnimation.None;
        box.IsDropDownOpen = true;
        popup.Child.UpdateLayout();
        Pump();
        Assert(popup.IsOpen, "Dropdown closed before rendering.");
        for (int i = 0; i < 3; i++)
        {
            var item = (ComboBoxItem)box.ItemContainerGenerator.ContainerFromIndex(i);
            Assert(item != null, "Missing item " + i);
            item.ApplyTemplate();
            item.UpdateLayout();
            Assert(item.ActualHeight > 0 && item.ActualWidth > 0, "Item was not rendered.");
        }
        Console.WriteLine("PASS dropdown opened and three template items rendered");
        box.SelectedIndex = 1;
        box.IsDropDownOpen = false;
        Pump();
        Click(w, "Apply");
        Assert(((TextBox)w.FindName("Prompt")).Text == fixture.presets[1].prompt, "Wrong chosen prompt.");
        Console.WriteLine("PASS second multiline preset applied");
        CheckHitTests(w);
        Click(w, "Guard");
        string note = ((TextBlock)w.FindName("Feedback")).Text;
        Assert(note.Contains("勾选"), "Missing selection warning: " + note);
        Assert(((Border)w.FindName("GuardNotice")).IsVisible &&
               ((Button)w.FindName("StartCurrent")).IsVisible, "Missing visible guard action.");
        Assert(!json.Deserialize<RalphConfig>(File.ReadAllText(config)).enabled &&
            !File.Exists(Path.Combine(home,"hooks","ralph-daemon.pid")) &&
            ((TextBlock)w.FindName("GuardText")).Text.Contains("启动"), "Guard was not paused.");
        w.Close();
        Console.WriteLine("PASS empty guard selection shows warning and stays paused");
    }

    [STAThread]
    public static int Main()
    {
        try
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Test();
            app.Shutdown();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL " + ex.GetBaseException().Message);
            return 1;
        }
    }
}
