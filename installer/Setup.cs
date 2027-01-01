using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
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
[assembly: AssemblyVersion("2.1.0.9")]
[assembly: AssemblyCompany("HenryLabsHQ")]
[assembly: AssemblyInformationalVersion("2.1.0-beta.9")]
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
        ExtractRuntime(stage);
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

    // Only these files are installed. The two vendor ZIPs are pinned by digest at build time.
    internal static readonly string[] PythonFiles = (
        "python.exe pythonw.exe python314.dll python3.dll vcruntime140.dll vcruntime140_1.dll LICENSE.txt " +
        "pyexpat.pyd select.pyd unicodedata.pyd winsound.pyd _asyncio.pyd _bz2.pyd _ctypes.pyd " +
        "_decimal.pyd _elementtree.pyd _hashlib.pyd _lzma.pyd _multiprocessing.pyd _overlapped.pyd " +
        "_queue.pyd _remote_debugging.pyd _socket.pyd _sqlite3.pyd _ssl.pyd _uuid.pyd _wmi.pyd " +
        "_zoneinfo.pyd _zstd.pyd libcrypto-3.dll libffi-8.dll libssl-3.dll libtommath.dll sqlite3.dll " +
        "python314.zip python314._pth python.cat").Split(' ');

    static void Unpack(ZipArchive zip, string member, string dest)
    {
        var e = zip.GetEntry(member);
        if (e == null || e.Length <= 0 || e.Length > 160L * 1024 * 1024)
            throw new InvalidDataException("Missing runtime file: " + member);
        using (var input = e.Open())
        using (var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            input.CopyTo(output);
            if (output.Length != e.Length) throw new InvalidDataException("Incomplete runtime file.");
        }
    }
    internal static void ExtractRuntime(string stage)
    {
        string runtime = Path.Combine(stage, "runtime");
        Directory.CreateDirectory(runtime);
        using (var stream = Resource("python.zip"))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
            foreach (string name in PythonFiles) Unpack(zip, name, Path.Combine(runtime, name));
        using (var stream = Resource("node.zip"))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
        {
            const string root = "node-v24.24.0-win-x64/";
            Unpack(zip, root + "node.exe", Path.Combine(runtime, "node.exe"));
            Unpack(zip, root + "LICENSE", Path.Combine(runtime, "NODE-LICENSE.txt"));
        }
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
        psi.EnvironmentVariables.Remove("NODE_OPTIONS");
        psi.EnvironmentVariables.Remove("NODE_PATH");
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

    internal static void VerifyRuntime(string stage)
    {
        string dir = Path.Combine(stage, "runtime");
        string v = Run(Path.Combine(dir, "python.exe"),
            "-I -B -c \"import sys,sqlite3,ctypes,winreg,hashlib;print(sys.version.split()[0])\"", 10000, dir);
        string n = Run(Path.Combine(dir, "node.exe"), "--version", 10000, dir);
        if (v != "3.14.11" || n != "v24.24.0") throw new InvalidDataException(
            T("内置组件校验失败，请重新下载安装包。","Bundled runtime check failed. Download Setup again."));
    }

    readonly Window window;
    bool busy, complete, removed;
    string stage;
    bool prepared;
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
        Remove.IsEnabled = !busy && prepared;
    }
    Setup() : this(0, null) { }
    Setup(int parentId, string token)
    {
        using (var stream = Resource("setup.xaml")) window = (Window)XamlReader.Load(stream);
        window.Title = T("安装 Codex Pilot", "Codex Pilot Setup");
        window.Closing += (s,e) => { if (busy) e.Cancel = true; };
        window.Closed += (s,e) => { Cleanup(stage); };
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
                else if (!prepared) await Scan();
                else await Deploy(false);
            }
            catch (Exception ex) { Busy(false); Error(ex.GetBaseException().Message); }
        };
        Other.Click += (s,e) => {
            window.Close();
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
        if (!prepared) { window.Close(); return; }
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
        Busy(true); Error(""); prepared = false;
        Primary.Content = T("正在准备…", "Preparing…");
        Other.Content = T("取消","Cancel");
        Remove.Visibility = Installed ? Visibility.Visible : Visibility.Collapsed;
        Remove.Content = T("卸载","Uninstall");
        Text("PyState").Text = Text("NodeState").Text = T("校验中", "Checking");
        Text("Details").Text = T("正在验证安装包内的组件，不会下载或安装系统环境。",
            "Checking the included components offline. No system runtime will be installed.");
        try
        {
            Cleanup(stage);
            stage = Path.Combine(Path.GetTempPath(), "CodexPilot-" + Guid.NewGuid().ToString("N"));
            await Task.Run(() => { Extract(stage); VerifyRuntime(stage); });
            prepared = true;
            Text("PyState").Text = T("已内置  ·  3.14.11", "Included  ·  3.14.11");
            Text("NodeState").Text = T("已内置  ·  24.24.0", "Included  ·  24.24.0");
            Primary.Content = Installed ? T("更新或修复", "Update or repair") : T("安装", "Install");
            Text("Details").Text = T("无需另装 Python 或 Node.js，不改系统环境变量。请先退出旧版 Pilot。使用前需要登录 Codex。",
                "No separate Python or Node.js setup. System PATH stays unchanged. Exit Pilot first. Sign in to Codex before use.");
        }
        catch (Exception ex)
        {
            Primary.Content = T("重新检查", "Try again");
            Text("PyState").Text = Text("NodeState").Text = T("未就绪", "Not ready");
            Text("Details").Text = T("请检查磁盘空间，或重新下载完整安装包。", "Check available disk space or download Setup again.");
            Error(ex.GetBaseException().Message);
        }
        finally { Busy(false); }
    }

    static void Cleanup(string stage)
    {
        if (string.IsNullOrEmpty(stage)) return;
        try
        {
            string dir = Path.Combine(stage, "runtime");
            if (Directory.Exists(dir) && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0)
            {
                foreach (string name in PythonFiles) File.Delete(Path.Combine(dir, name));
                File.Delete(Path.Combine(dir, "node.exe"));
                File.Delete(Path.Combine(dir, "NODE-LICENSE.txt"));
                Directory.Delete(dir);
            }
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
        if (!prepared) return;
        Busy(true); Error("");
        try
        {
            int session = Process.GetCurrentProcess().SessionId;
            foreach (string name in new[] {Path.GetFileNameWithoutExtension(AppName),"CodexPilot"})
                foreach (var proc in Process.GetProcessesByName(name))
                using (proc)
                    if (proc.SessionId == session && !proc.HasExited)
                        throw new InvalidOperationException(T("请先停止守护并退出已打开的控制台，再重试。", "Stop the guard and close the running controller before retrying."));
            if (!remove) Shortcut(stage, InstallDir);
            string python = Path.Combine(stage, "runtime", "python.exe");
            string command = "-I -B \"" + Path.Combine(stage,"pilot_deploy.py") + (remove ? "\" --remove" : "\" --install");
            await Task.Run(() => Run(python, command, 180000, stage));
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
        finally { Busy(false); }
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
