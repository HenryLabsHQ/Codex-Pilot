using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;

[assembly: AssemblyTitle("Codex Pilot Setup")]
[assembly: AssemblyVersion("2.1.0.3")]
[assembly: AssemblyCompany("HenryLabsHQ")]
[assembly: AssemblyInformationalVersion("2.1.0-beta.3")]
[assembly: AssemblyDescription("Per-user installer for Codex Pilot")]

internal sealed class Setup
{
    const string AppName = "Codex永动控制台.exe";
    static readonly string[] Payload = { "app.exe", "pilot_deploy.py", "install_hooks.py",
        "ralph-helper.py", "ralph-daemon.mjs", "ralph-stop-hook.mjs", "ralph-queue-relay.mjs" };
    static readonly bool Zh = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh";
    static string T(string zh, string en) { return Zh ? zh : en; }
    static string InstallDir { get { return Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "Programs", "CodexPilot"); } }
    static bool Installed { get { return File.Exists(Path.Combine(InstallDir,"pilot-install.json")); } }
    static Stream Resource(string name)
    {
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        if (stream == null) throw new InvalidDataException("Missing resource: " + name);
        return stream;
    }

    // The extraction names are constants, never taken from a user's filesystem.
    internal static void Extract(string stage)
    {
        Directory.CreateDirectory(Path.Combine(stage, "hooks"));
        foreach (string item in Payload)
        {
            string path = Path.Combine(item.StartsWith("ralph-", StringComparison.Ordinal) ?
                Path.Combine(stage, "hooks") : stage, item == "app.exe" ? AppName : item);
            using (var input = Resource(item))
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                input.CopyTo(output);
        }
    }

    internal static void Shortcut(string stage, string target)
    {
        const BindingFlags call = BindingFlags.InvokeMethod;
        const BindingFlags set = BindingFlags.SetProperty;
        Type shellType = Type.GetTypeFromProgID("WScript.Shell", true);
        object shell = Activator.CreateInstance(shellType), link = null;
        try
        {
            link = shellType.InvokeMember("CreateShortcut", call, null, shell,
                new object[] { Path.Combine(stage,"Codex Pilot.lnk") });
            var type = link.GetType();
            type.InvokeMember("TargetPath", set, null, link, new object[] { Path.Combine(target, AppName) });
            type.InvokeMember("WorkingDirectory", set, null, link, new object[] { target });
            type.InvokeMember("Description", set, null, link, new object[] { "Codex Pilot" });
            type.InvokeMember("Save", call, null, link, null);
        }
        finally
        {
            if (link != null) Marshal.FinalReleaseComObject(link);
            Marshal.FinalReleaseComObject(shell);
        }
    }

    static string Find(string exe)
    {
        foreach (string item in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            try
            {
                string dir = Environment.ExpandEnvironmentVariables(item.Trim().Trim('"'));
                if (!Path.IsPathRooted(dir)) continue;
                string file = Path.Combine(dir, exe);
                if (!File.Exists(file)) continue;
                // Avoid opening the Microsoft Store when an app alias is unbound.
                if (exe == "python.exe" && dir.EndsWith(@"\Microsoft\WindowsApps", StringComparison.OrdinalIgnoreCase))
                    continue;
                return file;
            }
            catch (ArgumentException) { }
        }
        return "";
    }

    static string Run(string exe, string arguments, int timeout, string cwd)
    {
        var psi = new ProcessStartInfo(exe, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = cwd
        };
        psi.EnvironmentVariables["PILOT_LANG"] = Zh ? "zh" : "en";
        using (var p = Process.Start(psi))
        {
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeout))
            {
                // Never interrupt a file transaction midway; only terminate a version probe.
                if (timeout <= 5000) try { p.Kill(); } catch { }
                throw new TimeoutException(T("等待超时，请检查安装状态后重试。", "Timed out. Check installation status before retrying."));
            }
            if (!Task.WaitAll(new Task[] {output,error}, 3000)) throw new TimeoutException();
            if (p.ExitCode != 0) throw new InvalidOperationException(error.Result.Trim().Length > 0 ?
                error.Result.Trim() : T("命令失败，退出码 ", "Command failed. Exit code ") + p.ExitCode);
            return output.Result.Trim();
        }
    }

    static string Probe(bool python)
    {
        try
        {
            string path = Find(python ? "python.exe" : "node.exe");
            if (path.Length == 0) return "";
            string version = Run(path, python ? "-I -B -c \"import sqlite3,sys;print('.'.join(map(str,sys.version_info[:3])))\"" :
                "--version", 5000, Path.GetDirectoryName(path));
            var parts = Regex.Match(version, @"^v?(\d+)\.(\d+)\.(\d+)$");
            if (!parts.Success) return "";
            int major = int.Parse(parts.Groups[1].Value), minor = int.Parse(parts.Groups[2].Value);
            if (python ? (major != 3 || minor < 9) : major < 18) return "";
            return version.TrimStart('v');
        }
        catch { return ""; }
    }

    readonly Window window;
    bool busy, complete, removed;
    string py = "", node = "";
    TControl N<TControl>(string key) where TControl : class { return (TControl)window.FindName(key); }
    Button Primary { get { return N<Button>("Action"); } }
    Button Other { get { return N<Button>("Secondary"); } }
    Button Remove { get { return N<Button>("Remove"); } }
    TextBlock Text(string key) { return N<TextBlock>(key); }
    void Error(string value)
    {
        var box = N<TextBox>("Error");
        box.Text = value;
        box.Visibility = value.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
    void Busy(bool value)
    {
        busy = value;
        Primary.IsEnabled = Other.IsEnabled = !busy;
        Remove.IsEnabled = !busy && py.Length > 0;
    }
    Setup() : this(0, null) { }
    Setup(int parentId, string token)
    {
        using (var stream = Resource("setup.xaml")) window = (Window)XamlReader.Load(stream);
        window.Title = T("安装 Codex Pilot", "Codex Pilot Setup");
        window.Closing += (s,e) => { if (busy) e.Cancel = true; };
        Text("Subtitle").Text = T("Windows 版  ·  非官方本地工具", "For Windows  ·  Independent local utility");
        Text("Intro").Text = T("安装到当前用户目录，创建桌面快捷方式并登记 Stop 钩子。已有模板和对话设置会保留，守护默认关闭。",
            "Install for this user, add a desktop shortcut and register a Stop hook. Presets and conversation settings are kept. The guard starts paused.");
        Primary.Click += async (s,e) => {
            try
            {
                if (complete)
                {
                    if (!removed) Process.Start(new ProcessStartInfo(Path.Combine(InstallDir,AppName)) {
                        WorkingDirectory = InstallDir, UseShellExecute = false });
                    window.Close();
                }
                else if (py.Length == 0 || node.Length == 0) await Dependencies();
                else await Deploy(false);
            }
            catch (Exception ex) { Busy(false); Error(ex.GetBaseException().Message); }
        };
        Other.Click += async (s,e) => {
            if (!complete && (py.Length == 0 || node.Length == 0)) await Scan();
            else window.Close();
        };
        Remove.Click += async (s,e) => {
            if (Confirm(T("卸载 Codex Pilot？会保留对话、预设和设置。",
                "Remove Codex Pilot? Conversations, presets and settings will be kept."))) await Deploy(true);
        };
        window.Loaded += async (s,e) => {
            await Scan();
            if (parentId > 0) await ApplyUpdate(parentId, token);
        };
    }

    // The running app keeps its guard until this process has checked both
    // dependencies. A cancelled close, a busy installer or an expired request
    // cannot authorize an installation. No destination is accepted from CLI.
    internal static bool Handoff(Process parent, string token, int timeout)
    {
        string prefix = @"Local\CodexPilot-Update-" + token;
        using (var ready = EventWaitHandle.OpenExisting(prefix + "-ready"))
        using (var commit = EventWaitHandle.OpenExisting(prefix + "-commit"))
        {
            if (parent.HasExited || parent.SessionId != Process.GetCurrentProcess().SessionId) return false;
            ready.Set();
            return commit.WaitOne(timeout) && parent.WaitForExit(timeout);
        }
    }
    async Task ApplyUpdate(int parentId, string token)
    {
        if (py.Length == 0 || node.Length == 0) { window.Close(); return; }
        Busy(true);
        Text("Intro").Text = T("正在更新 Codex Pilot。将保留模板和对话配置。",
            "Updating Codex Pilot. Your templates and conversation settings will be kept.");
        Primary.Content = T("更新中…", "Updating…");
        Text("Details").Text = T("正在等待旧版退出…", "Waiting for the previous version to exit…");
        try
        {
            using (var parent = Process.GetProcessById(parentId))
            {
                var info = parent.MainModule.FileVersionInfo;
                if (info.FileDescription != "Codex Pilot" || info.CompanyName != "HenryLabsHQ" ||
                    !await Task.Run(() => Handoff(parent, token, 20000)))
                { Busy(false); window.Close(); return; }
            }
            Text("Details").Text = T("正在备份并安装新版本…", "Backing up files and installing the new version…");
            await Deploy(false);
            if (!complete)
            {
                Primary.Content = T("重试", "Retry");
                Text("Details").Text = T("更新未完成。请检查下方提示，修正后重试。",
                    "Update did not finish. Review the message below before retrying.");
                return;
            }
            Process.Start(new ProcessStartInfo(Path.Combine(InstallDir, AppName)) {
                WorkingDirectory = InstallDir, UseShellExecute = false });
            window.Close();
        }
        catch (Exception ex)
        {
            Busy(false);
            if (!complete) window.Close();
            else Error(T("已安装，请从桌面打开。", "Installed. Open Codex Pilot from your desktop. ") + ex.GetBaseException().Message);
        }
    }

    bool Confirm(string text)
    {
        return MessageBox.Show(window,text,"Codex Pilot",MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) == MessageBoxResult.Yes;
    }
    async Task Scan()
    {
        Busy(true); Error("");
        Primary.Content = T("检查中…","Checking…");
        Other.Content = T("重新检测","Check again");
        Remove.Visibility = Installed ? Visibility.Visible : Visibility.Collapsed;
        Remove.Content = T("卸载","Uninstall");
        py = await Task.Run(() => Probe(true));
        node = await Task.Run(() => Probe(false));
        Text("PyState").Text = py.Length > 0 ? py : T("需要安装或更新","Install or update");
        Text("NodeState").Text = node.Length > 0 ? node : T("需要安装或更新","Install or update");
        if (py.Length == 0 || node.Length == 0)
        {
            Primary.Content = T("安装缺少的组件","Get dependencies");
            Text("Details").Text = T("确认后可通过 WinGet 安装缺少的组件。已有其他版本时，请确保 PATH 中优先使用兼容版本。",
                "With your approval, WinGet can install missing tools. If multiple versions exist, put a supported version first on PATH.");
        }
        else
        {
            Primary.Content = Installed ? T("更新或修复","Update or repair") : T("安装","Install");
            Other.Content = T("取消","Cancel");
            Text("Details").Text = T("请先退出旧版控制台。需已登录的 Codex。安装不会自动信任钩子，运行任务会消耗 Codex 配额。",
                "Exit any running controller first. Sign in to Codex before use. Setup does not approve hook trust. Running tasks uses your Codex quota.");
        }
        Busy(false);
    }

    async Task Dependencies()
    {
        string winget = Find("winget.exe");
        string[] ids = { py.Length == 0 ? "Python.Python.3.12" : "", node.Length == 0 ? "OpenJS.NodeJS.LTS" : "" };
        string names = string.Join("  ", ids).Trim();
        if (winget.Length == 0)
        {
            if (Confirm(T("未找到 WinGet。要打开所需组件的官方下载页吗？\n","WinGet was not found. Open the official download pages?\n") + names))
            {
                if (py.Length == 0) Process.Start("https://www.python.org/downloads/windows/");
                if (node.Length == 0) Process.Start("https://nodejs.org/en/download/");
            }
            return;
        }
        if (!Confirm(T("通过 WinGet 下载并安装以下组件吗？请按安装窗口提示完成，可能需要管理员权限。\n",
            "Download and install these tools with WinGet? Follow the installer prompts. Administrator approval may be requested.\n") + names)) return;
        Busy(true);
        Primary.Content = T("等待安装…","Installing…");
        string error = "";
        try
        {
            foreach (string id in ids)
            {
                if (id.Length == 0) continue;
                var psi = new ProcessStartInfo(winget, "install --exact --source winget --id " + id + " --interactive") {
                    UseShellExecute = false, CreateNoWindow = false };
                using (var child = Process.Start(psi))
                {
                    await Task.Run(() => child.WaitForExit());
                    if (child.ExitCode != 0) throw new Exception(id + " (" + child.ExitCode + ")");
                }
            }
        }
        catch (Exception ex) { error = T("组件安装未完成。", "Dependency install did not complete. ") + ex.Message; }
        Environment.SetEnvironmentVariable("PATH", Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) +
            ";" + Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User));
        await Scan();
        if (error.Length > 0) Error(error);
        else if (py.Length == 0 || node.Length == 0)
            Error(T("请重新打开安装器，确认 python.exe 和 node.exe 已加入 PATH。", "Reopen Setup and check that python.exe and node.exe are on PATH."));
    }

    static void Cleanup(string stage)
    {
        try
        {
            foreach (string item in Payload)
            {
                string path = Path.Combine(item.StartsWith("ralph-", StringComparison.Ordinal) ?
                    Path.Combine(stage, "hooks") : stage, item == "app.exe" ? AppName : item);
                File.Delete(path);
            }
            File.Delete(Path.Combine(stage, "Codex Pilot.lnk"));
            Directory.Delete(Path.Combine(stage,"hooks"));
            Directory.Delete(stage);
        }
        catch { /* User temp cleanup can remove a locked staging directory later. */ }
    }
    async Task Deploy(bool remove)
    {
        string stage = Path.Combine(Path.GetTempPath(), "CodexPilot-" + Guid.NewGuid().ToString("N"));
        Busy(true); Error("");
        try
        {
            int session = Process.GetCurrentProcess().SessionId;
            foreach (string name in new[] {Path.GetFileNameWithoutExtension(AppName),"CodexPilot"})
                foreach (var proc in Process.GetProcessesByName(name))
                using (proc)
                    if (proc.SessionId == session && !proc.HasExited)
                        throw new InvalidOperationException(T("请先停止守护并退出已打开的控制台，再重试。", "Stop the guard and close the running controller before retrying."));
            Extract(stage);
            if (!remove) Shortcut(stage, InstallDir);
            string python = Find("python.exe");
            string command = "-I -B \"" + Path.Combine(stage,"pilot_deploy.py") + (remove ? "\" --remove" : "\" --install");
            await Task.Run(() => Run(python, command, 90000, stage));
            removed = remove; complete = true;
            Text("Intro").Text = remove ? T("卸载完成。对话、模板和设置均已保留。", "Removed. Your conversations, presets and settings were kept.") :
                T("安装完成。双击桌面的 Codex Pilot 即可打开，只有手动启动守护才会自动续跑。",
                  "Installed. Use the Codex Pilot desktop shortcut to open it. Automatic continuation requires starting the guard manually.");
            Text("Details").Text = remove ? "" : T("请重新打开 Codex，在 Hooks 设置中查看 Stop 命令并决定是否信任。", "Restart Codex. In Hooks settings, review the Stop command and decide whether to trust it.");
            Primary.Content = remove ? T("完成","Done") : T("打开控制台","Open Codex Pilot");
            Other.Content = T("关闭","Close");
            if (remove) Other.Visibility = Visibility.Collapsed;
            Remove.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) { Error(T("操作未完成。\n","Setup did not finish.\n") + ex.GetBaseException().Message); }
        finally { Cleanup(stage); Busy(false); }
    }

    [STAThread]
    static void Main(string[] args)
    {
        try
        {
            bool first;
            using (var mutex = new System.Threading.Mutex(true, @"Local\CodexPilot-Setup", out first))
            {
                if (!first) { MessageBox.Show(T("安装器已在运行。", "Setup is already running."), "Codex Pilot"); return; }
                var app = new Application();
                if (args.Length == 0) app.Run(new Setup().window);
                else
                {
                    int pid;
                    if (args.Length != 3 || args[0] != "--update" || !int.TryParse(args[1], out pid) ||
                        pid <= 0 || !Regex.IsMatch(args[2], @"\A[0-9a-f]{32}\z")) return;
                    app.Run(new Setup(pid, args[2]).window);
                }
            }
        }
        catch (Exception ex) { MessageBox.Show(ex.GetBaseException().Message, "Codex Pilot"); }
    }
}
