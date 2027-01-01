using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace CodexRalphController
{
    internal sealed class CommandResult
    {
        public bool Ok;
        public string Output;
        public string Error;
        public int ExitCode;
    }

    internal static class Commands
    {
        // Installed builds use their own runtime even if PATH contains a Store alias,
        // an unrelated executable or no development tools at all.
        internal static string Tool(string name)
        {
            if (name != "python.exe" && name != "node.exe") throw new ArgumentException("Unexpected runtime.");
            string dir = Path.GetDirectoryName(typeof(Commands).Assembly.Location);
            string local = Path.Combine(dir, "runtime", name);
            return File.Exists(Path.Combine(dir, "pilot-install.json")) || Directory.Exists(Path.Combine(dir, "runtime")) ||
                string.Equals(dir, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", "CodexPilot"), StringComparison.OrdinalIgnoreCase) ? local : name;
        }
        internal static void CleanEnvironment(ProcessStartInfo info)
        {
            info.EnvironmentVariables.Remove("NODE_OPTIONS");
            info.EnvironmentVariables.Remove("NODE_PATH");
            info.EnvironmentVariables.Remove("PYTHONHOME");
            info.EnvironmentVariables.Remove("PYTHONPATH");
        }

        private static CommandResult Failure(string reason, int code = -1)
        {
            return new CommandResult { Ok = false, Output = "", Error = reason, ExitCode = code };
        }

        // ProcessStartInfo.ArgumentList isn't available on .NET Framework.
        // Quote each argument using the Windows CRT rules, keeping CR/LF intact.
        private static string Arguments(string[] args)
        {
            var line = new StringBuilder();
            foreach (string arg in args)
            {
                if (arg == null || arg.IndexOf('\0') >= 0)
                    throw new ArgumentException();
                if (line.Length != 0) line.Append(' ');
                line.Append('"');
                int pending = 0;
                foreach (char ch in arg)
                {
                    if (ch == '\\') { pending++; continue; }
                    line.Append('\\', ch == '"' ? pending * 2 + 1 : pending);
                    line.Append(ch);
                    pending = 0;
                }
                line.Append('\\', pending * 2).Append('"');
            }
            return line.ToString();
        }

        // A descendant may inherit a pipe even after the original process exits.
        // Cancel pending reads on our own pipes without terminating descendants.
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(SafeFileHandle file, IntPtr overlapped);

        private static void CancelRead(StreamReader reader)
        {
            try
            {
                var file = reader == null ? null : reader.BaseStream as FileStream;
                if (file != null) CancelIoEx(file.SafeFileHandle, IntPtr.Zero);
            }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
        }

        private static async Task<string> DrainAsync(StreamReader reader, int limit)
        {
            using (reader)
            {
                var buffer = new char[4096];
                var output = new StringBuilder();
                bool oversized = false;
                int count;
                while ((count = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                {
                    if (count > limit - output.Length) oversized = true;
                    if (!oversized) output.Append(buffer, 0, count);
                }
                return oversized ? null : output.ToString();
            }
        }

        private static int Remaining(Stopwatch watch, int timeoutMs)
        {
            return (int)Math.Max(0L, timeoutMs - watch.ElapsedMilliseconds);
        }

        public static Task<CommandResult> RunAsync(string exe, int timeoutMs, params string[] args)
        {
            if (string.IsNullOrWhiteSpace(exe) || timeoutMs <= 0 || args == null)
                return Task.FromResult(Failure(Language.Pick("请检查可执行文件和超时时间。", "Check the executable and timeout.")));
            var commandArgs = (string[])args.Clone();
            return Task.Run(() => Run(exe, timeoutMs, commandArgs));
        }

        private static CommandResult Run(string exe, int timeoutMs, string[] args)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                string extension = Path.GetExtension(exe);
                if (extension.Length != 0 && !extension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                    return Failure(Language.Pick("请选择 .exe 可执行文件。", "Choose an .exe file."));
                string line = Arguments(args);
                if ((long)exe.Length + line.Length + 4 > 32767)
                    return Failure(Language.Pick("指令超出 Windows 命令行长度限制，请缩短后重试。", "The prompt exceeds the Windows command line limit. Shorten it and retry."));
                var info = new ProcessStartInfo
                {
                    FileName = exe, Arguments = line, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                };
                if (exe == Tool("python.exe") || exe == Tool("node.exe")) CleanEnvironment(info);
                using (var process = Process.Start(info))
                {
                    if (process == null) return Failure(Language.Pick("进程未能启动。", "The process could not start."));
                    var stdout = process.StandardOutput;
                    var stderr = process.StandardError;
                    var output = DrainAsync(stdout, 16 * 1024 * 1024);
                    var error = DrainAsync(stderr, 128 * 1024);
                    var reads = Task.WhenAll(output, error);
                    // A timed-out read may finish with an exception after we return.
                    reads.ContinueWith(t => { var observed = t.Exception; },
                        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
                        TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    bool exited = process.WaitForExit(Remaining(watch, timeoutMs));
                    if (!exited || !reads.Wait(Remaining(watch, timeoutMs)))
                    {
                        if (!exited)
                        {
                            try { if (!process.HasExited) process.Kill(); }
                            catch (InvalidOperationException) { }
                            catch (System.ComponentModel.Win32Exception) { }
                        }
                        CancelRead(stdout);
                        CancelRead(stderr);
                        return Failure(exited ? Language.Pick("读取命令输出超时。", "Reading command output timed out.") : Language.Pick("命令执行超时，请先检查实际状态。", "The command timed out. Check its status before retrying."));
                    }
                    int code = process.ExitCode;
                    if (code != 0)
                        return Failure(Language.Pick("命令执行失败，退出码 ", "Command failed with exit code ") + code.ToString(CultureInfo.InvariantCulture) + Language.Pick("。", "."), code);
                    if (output.Result == null) return Failure(Language.Pick("命令输出过长，请减少一次读取的内容。", "Output is too long. Request fewer items at a time."));
                    return new CommandResult { Ok = true, Output = output.Result, Error = "", ExitCode = 0 };
                }
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                return Failure(Language.Pick("启动或执行命令失败，系统错误 ", "Command failed with system error ") + ex.NativeErrorCode.ToString(CultureInfo.InvariantCulture) + Language.Pick("。", "."));
            }
            catch (ArgumentException) { return Failure(Language.Pick("命令参数无效。", "Invalid command parameters.")); }
            catch (AggregateException) { return Failure(Language.Pick("读取命令输出失败。", "Could not read command output.")); }
            catch (Exception) { return Failure(Language.Pick("执行命令失败，请检查运行环境。", "Command failed. Check your environment.")); }
        }

        private static string ExistingExe(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return "";
                path = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
                if (!Path.IsPathRooted(path) || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    return "";
                path = Path.GetFullPath(path);
                return File.Exists(path) ? path : "";
            }
            catch (Exception) { return ""; }
        }

        public static string ResolveCodex(string configured)
        {
            return FindCodex(configured, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetEnvironmentVariable("PATH") ?? "");
        }

        private static string FindCodex(string configured, string local, string pathEntries)
        {
            string found = ExistingExe(configured);
            if (found.Length != 0) return found;
            if (!string.IsNullOrEmpty(local))
            {
                string root = Path.Combine(local, "OpenAI", "Codex", "bin");
                DateTime newest = DateTime.MinValue;
                try
                {
                    foreach (string dir in Directory.EnumerateDirectories(root))
                    {
                        string candidate = ExistingExe(Path.Combine(dir, "codex.exe"));
                        if (candidate.Length == 0) continue;
                        DateTime modified = File.GetLastWriteTimeUtc(candidate);
                        if (found.Length == 0 || modified > newest)
                        {
                            found = candidate;
                            newest = modified;
                        }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                if (found.Length != 0) return found;
            }
            foreach (string entry in pathEntries.Split(';'))
            {
                string folder = entry.Trim().Trim('"');
                if (folder.Length == 0) continue;
                try { found = ExistingExe(Path.Combine(folder, "codex.exe")); }
                catch (ArgumentException) { continue; }
                if (found.Length != 0) return found;
            }
            return "";
        }
    }
}
