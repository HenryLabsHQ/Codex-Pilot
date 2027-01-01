using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Web.Script.Serialization;
using System.Windows;

namespace CodexRalphController
{
    // Windows holds a lock on running binaries. Perform the same interactive
    // removal as Setup from a disposable copy of the private Python runtime.
    internal static class Removal
    {
        internal static void CopyRuntime(string dir, string stage, List<string> written)
        {
            var doc = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 }
                .Deserialize<Dictionary<string,object>>(File.ReadAllText(Path.Combine(dir, "pilot-install.json")));
            if ((string)doc["product"] != "Codex Pilot") throw new InvalidDataException();
            var files = (Dictionary<string,object>)doc["files"];
            string runtime = Path.Combine(dir, "runtime");
            if ((File.GetAttributes(runtime) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
            foreach (var file in Directory.EnumerateFiles(runtime))
            {
                string name = Path.GetFileName(file);
                object digest;
                if (name == "node.exe" || name == "NODE-LICENSE.txt" ||
                    !files.TryGetValue("runtime/" + name, out digest)) continue;
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
                string copy = Path.Combine(stage, name);
                File.Copy(file, copy, false);
                written.Add(copy);
                using (var sha = SHA256.Create())
                using (var input = File.OpenRead(copy))
                    if (!string.Equals(BitConverter.ToString(sha.ComputeHash(input)).Replace("-", ""),
                        (string)digest, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            }
            if (!written.Contains(Path.Combine(stage, "python.exe"))) throw new InvalidDataException();
        }

        internal static int Run(string[] args)
        {
            try
            {
                string exe = Assembly.GetExecutingAssembly().Location;
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Programs", "CodexPilot");
                if (args.Length == 1 && args[0] == "--uninstall")
                {
                    if (!string.Equals(Path.Combine(dir, "Codex永动控制台.exe"), exe, StringComparison.OrdinalIgnoreCase)) return 2;
                    string copy = Path.Combine(Path.GetTempPath(), "CodexPilot-Remove-" + Guid.NewGuid().ToString("N") + ".exe");
                    File.Copy(exe, copy, false);
                    using (var p = Process.Start(new ProcessStartInfo(copy, "--remove-copy " + Process.GetCurrentProcess().Id)
                        { UseShellExecute = false, WorkingDirectory = Path.GetTempPath() })) { }
                    return 0;
                }
                int parent;
                if (args.Length != 2 || args[0] != "--remove-copy" || !int.TryParse(args[1], out parent) ||
                    parent <= 0 || !string.Equals(Path.GetDirectoryName(exe), Path.GetTempPath().TrimEnd('\\'),
                        StringComparison.OrdinalIgnoreCase) || !System.Text.RegularExpressions.Regex.IsMatch(
                        Path.GetFileName(exe), @"\ACodexPilot-Remove-[0-9a-f]{32}\.exe\z")) return 2;
                try
                {
                    using (var process = Process.GetProcessById(parent))
                        if (!process.WaitForExit(10000)) return 3;
                }
                catch (ArgumentException) { }
                string stage = Path.Combine(Path.GetTempPath(), "CodexPilot-Private-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stage);
                var written = new List<string>();
                try
                {
                    CopyRuntime(dir, stage, written);
                    var info = new ProcessStartInfo(Path.Combine(stage, "python.exe"), "-I -B \"" +
                        Path.Combine(dir, "pilot_deploy.py") + "\" --uninstall")
                        { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = stage };
                    Commands.CleanEnvironment(info);
                    using (var process = Process.Start(info))
                    {
                        process.WaitForExit();
                        return process.ExitCode;
                    }
                }
                finally
                {
                    foreach (string path in written) try { File.Delete(path); } catch (IOException) { }
                    try { Directory.Delete(stage); } catch (IOException) { }
                }
            }
            catch
            {
                MessageBox.Show("请重新运行 CodexPilot-Setup.exe 修复或卸载。\nRun CodexPilot-Setup.exe to repair or uninstall.",
                    "Codex Pilot", MessageBoxButton.OK, MessageBoxImage.Warning);
                return 1;
            }
        }
    }
}
