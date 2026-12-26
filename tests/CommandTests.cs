using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using CodexRalphController;

internal class CommandTests
{
    private static readonly string Self = Assembly.GetExecutingAssembly().Location;
    private static string PathFor(string root, string name)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, name));
        var exe = Path.Combine(dir.FullName, "codex.exe");
        File.WriteAllText(exe, "this is a fixture");
        return exe;
    }

    private static string Encode(string value)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    }

    private static void Assert(bool result, string message)
    {
        if (!result) throw new Exception("FAILED " + message);
        Console.WriteLine("PASS " + message);
    }

    private static string Find(string configured, string local, string path)
    {
        return (string)typeof(Commands).GetMethod("FindCodex", BindingFlags.Static | BindingFlags.NonPublic)
            .Invoke(null, new object[] {configured, local, path});
    }

    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length > 0)
        {
            switch (args[0])
            {
                case "echo":
                    Console.Write(string.Join(";", args.Skip(1).Select(Encode)));
                    return 0;
                case "full":
                    Console.Error.Write(new string('E', 512 * 1024));
                    Console.Out.Write(new string('O', 512 * 1024));
                    Console.Out.Write("尾行");
                    return 0;
                case "fail":
                    Console.Error.Write("private fixture stderr");
                    Console.Out.Write("private fixture stdout");
                    return 31;
                case "sleep": Thread.Sleep(3500); return 0;
                case "inherit":
                    using (var other = Process.Start(new ProcessStartInfo { FileName = Self, Arguments = "sleep",
                        CreateNoWindow = true, UseShellExecute = false })) { }
                    return 0;
            }
            return 99;
        }
        try
        {
            string[] data = { "", "a b", "多行\r\n模板\n中文🎨", "C:\\folder space\\", "abc\\\\", "\"", "\\\"",
                "\\\\\"123", "x\"y\"z", "%FOO% & < > $ ^ () ! | tab\tend", "--flag" };
            var result = Commands.RunAsync(Self, 5000, new string[] { "echo" }.Concat(data).ToArray()).Result;
            Assert(result.Ok && result.Output == string.Join(";", data.Select(Encode)), "argument round trip inc. CRLF, Unicode, quotes, trailing slash, shell symbols");
            result = Commands.RunAsync(Self, 5000, "full").Result;
            Assert(result.Ok && result.Output.Length == 512 * 1024 + 2 && result.Output.EndsWith("尾行"), "drain large stderr and stdout concurrently");
            result = Commands.RunAsync(Self, 5000, "fail").Result;
            Assert(!result.Ok && result.ExitCode == 31 && !result.Error.Contains("private") && result.Output == "", "failed process remains private");
            Assert(!Commands.RunAsync(Self + ".missing.exe", 5000).Result.Ok, "missing exe");
            Assert(!Commands.RunAsync(Self, 5000, "echo", "A\0B").Result.Ok, "embedded NUL rejected");
            Assert(!Commands.RunAsync(Self, 5000, "echo", new string('c', 33000)).Result.Ok, "oversized argument rejected");
            var clock = Stopwatch.StartNew();
            result = Commands.RunAsync(Self, 500, "sleep").Result;
            Assert(!result.Ok && clock.ElapsedMilliseconds < 2000, "bounded process timeout " + clock.ElapsedMilliseconds);
            clock.Restart();
            result = Commands.RunAsync(Self, 600, "inherit").Result;
            Assert(!result.Ok && clock.ElapsedMilliseconds < 2000, "bounded inherited-handle timeout " + clock.ElapsedMilliseconds + " " + result.Error);
            var root = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(Self), "fixture-" + Guid.NewGuid().ToString("N"))).FullName;
            var file = PathFor(root, "path with spaces");
            string path = "\""+Path.GetDirectoryName(file)+"\"";
            Assert(Find("", root, "") == "", "missing Codex returns empty");
            Assert(Find("", root, path) == file, "PATH fallback");
            var older = PathFor(root, @"OpenAI\Codex\bin\v1");
            var newer = PathFor(root, @"OpenAI\Codex\bin\v2");
            File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddDays(-2));
            Assert(Find("", root, path) == newer, "latest local executable selected");
            Assert(Commands.ResolveCodex("\"" + file + "\"") == file, "explicit configured executable");
            return 0;
        }
        catch (Exception ex) {Console.Error.WriteLine(ex); return 1;}
    }
}
