using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using CodexRalphController;

// Every feed, conversation and path in this suite is a local fixture.
internal static class UpdateTests
{
    static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }
    static void Invalid(Action fn)
    {
        try { fn(); }
        catch (InvalidDataException) { return; }
        throw new Exception("Expected verification failure");
    }
    static T Find<T>(Window w, string name) where T : class { return (T)w.FindName(name); }
    static void Click(Window w, string name)
    {
        var button = Find<ButtonBase>(w, name);
        Check(button.IsEnabled, "Disabled: " + name);
        button.GetType().GetMethod("OnClick", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(button, null);
    }
    static void Drain(Task task)
    {
        var frame = new DispatcherFrame();
        var dispatcher = Dispatcher.CurrentDispatcher;
        task.ContinueWith(t => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)));
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }
    static object Release(string tag, bool draft)
    {
        return new { tag_name = tag, draft = draft, prerelease = tag.Contains("-beta."), body = "### Changes\n- **Resume once**\n### 中文说明\n- 恢复一次",
            assets = new[] { new { name = "CodexPilot-Setup.exe", size = 3, state = "uploaded",
                browser_download_url = "https://github.com/HenryLabsHQ/Codex-Pilot/releases/download/" + tag + "/CodexPilot-Setup.exe",
                digest = "sha256:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad" } } };
    }
    static void Parser()
    {
        string feed = new JavaScriptSerializer().Serialize(new[] {
            Release("v2.1.0-beta.9",false), Release("v2.1.0-beta.10",false),
            Release("v2.1.0",true), Release("v2.0.0",false), Release("v8.0.0-beta.3/evil",false) });
        var result = Updates.Select(feed, "v2.1.0-beta.8");
        Check(result.Tag == "v2.1.0-beta.10", "Numeric ordering or draft handling");
        Check(Updates.Select(feed, result.Tag) == null, "Same version prompted again");
        Check(Updates.IsNewer("v2.1.0", result.Tag) && !Updates.IsNewer(result.Tag, "v2.1.0"), "Stable precedence");
        foreach (string tag in new[] { null, "v2.1.0-beta.03", "v300.0.0\n", "v9.0.0?x", "v99.x", "v3.0.0-beta.0", "v3.9.8-rc.2" })
            Check(!Updates.IsNewer(tag, Updates.Current), "Malformed tag accepted");
        Check(Updates.Notes(result.Notes,true) == "•  Resume once" && Updates.Notes(result.Notes,false) == "•  恢复一次",
              "Bilingual plain text");
        Invalid(() => Updates.Select(feed.Replace("github.com", "github.com.example.org"), "v1.0.0"));
        Invalid(() => Updates.Select(feed.Replace("sha256:", "md5:"), "v1.0.0"));
        Invalid(() => Updates.Select(feed.Replace("uploaded", "open"), "v1.0.0"));
        Invalid(() => Updates.Select(feed.Replace("\"size\":3", "\"size\":999999999"), "v1.0.0"));
        Invalid(() => Updates.Select("[]", "v1.0.0"));
        Check(Updates.TrustedRedirect(new Uri("https://release-assets.githubusercontent.com/example?data=x")), "Release redirect");
        foreach (string url in new[] { "http://release-assets.githubusercontent.com/file", "https://example.org/file",
                "https://release-assets.githubusercontent.com:8888/file", "https://bad" + "@objects.githubusercontent.com/file",
                "https://objects.githubusercontent.com.example.com/" })
            Check(!Updates.TrustedRedirect(new Uri(url)), "Untrusted redirect accepted");
        Updates.Verify(new MemoryStream(new byte[] {97,98,99}), result);
        Invalid(() => Updates.Verify(new MemoryStream(new byte[] {97,98,98}), result));
        Invalid(() => Updates.Verify(new MemoryStream(new byte[] {97,98}), result));
        Console.WriteLine("PASS release ordering, bilingual notes, invalid assets, redirects, truncation and SHA-256");
    }
    static void Settings(string home)
    {
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "ralph-language.txt"), "zh");
        string config = Path.Combine(home, "ralph-loop-config.json");
        string original = "{\"enabled\":false,\"delaySeconds\":4,\"minTurnSeconds\":25,\"defaultPrompt\":\"local\",\"presets\":[{\"name\":\"Demo\",\"prompt\":\"Keep me\"}]}";
        File.WriteAllText(config, original);
        string settings = Path.Combine(home,"pilot-settings.json");
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var prefs = new PilotPreferences { lastAttempt = now };
        Check(!prefs.Due(now+PilotPreferences.Day-1) && prefs.Due(now+PilotPreferences.Day), "Daily check boundary");
        var c = new Controller(home,false);
        var w = c.Window;
        var requests = 0;
        c.FetchRelease = () => { Interlocked.Increment(ref requests);
            return new ReleaseInfo { Tag="v9.1.0-beta.4", Notes="### Changes\n- English text\n### 中文说明\n- 中文内容" }; };
        Drain(c.CheckUpdates(false));
        Drain(c.CheckUpdates(false));
        Check(requests == 1 && Find<Border>(w,"UpdateNotice").Visibility == Visibility.Visible, "Daily offer");
        Click(w, "ViewUpdate");
        Check(Find<ScrollViewer>(w,"SettingsPage").Visibility==Visibility.Visible &&
              Find<Grid>(w, "EditorPage").Visibility==Visibility.Collapsed &&
              Find<TextBlock>(w,"ReleaseBody").Text.Contains("中文内容"), "Missing settings page");
        Click(w, "Lang");
        Check(Find<TextBlock>(w,"ReleaseBody").Text.Contains("English text"), "Wrong release language");
        Click(w, "LaterUpdate");
        prefs = PilotPreferences.Load(settings);
        Check(!prefs.Remind(now+120000) && prefs.Remind(now+PilotPreferences.Day+120000), "Deferral must expire");
        Click(w, "ConfigTab");
        Check(Find<ScrollViewer>(w,"SettingsPage").Visibility == Visibility.Collapsed &&
              Find<Border>(w,"UpdateNotice").Visibility == Visibility.Collapsed, "Deferred banner");
        Click(w, "SettingsTab");
        Click(w,"AutoCheck");
        Click(w,"ProxyRecovery");
        prefs = PilotPreferences.Load(settings);
        Check(!prefs.proxyRecovery && !prefs.autoCheck && !prefs.Due(now+5*PilotPreferences.Day), "Preferences not persistent");
        Drain(c.CheckUpdates(true));
        Check(requests == 2 && Find<Border>(w,"ReleasePanel").Visibility == Visibility.Visible, "Check while disabled");
        Find<TextBox>(w,"Prompt").Text = "Unsaved changes";
        Click(w, "InstallUpdate");
        Check(requests == 2 && Find<TextBlock>(w,"CheckStatus").Text.Contains("edits"), "Upgrade discarded a draft");
        c.FetchRelease = () => { throw new InvalidDataException(); };
        Drain(c.CheckUpdates(true));
        Check(Find<TextBlock>(w,"CheckStatus").Text.Contains("verification"), "Integrity errors hidden");
        c.FetchRelease = () => { throw new System.Net.WebException(); };
        Drain(c.CheckUpdates(true));
        Check(Find<TextBlock>(w,"CheckStatus").Text.Contains("GitHub"), "Offline case");
        c.FetchRelease = () => null;
        Drain(c.CheckUpdates(true));
        Check(Find<TextBlock>(w,"CheckStatus").Text.Contains("Up to date") && Find<Border>(w,"ReleasePanel").Visibility ==
              Visibility.Collapsed, "Obsolete version still available");
        w.Close();
        var later = new Controller(home,false);
        Check(Find<CheckBox>(later.Window,"AutoCheck").IsChecked==false && Find<CheckBox>(later.Window,"ProxyRecovery").IsChecked==false,
            "Settings changed on restart");
        later.Window.Close();
        Check(File.ReadAllText(config) == original, "Settings modified prompt config");
        File.WriteAllText(settings,"broken");
        var bad = new Controller(home,false);
        Check(!Find<CheckBox>(bad.Window,"AutoCheck").IsEnabled && File.ReadAllText(settings)=="broken", "Bad preferences overwritten");
        bad.Window.Close();
        Console.WriteLine("PASS daily scheduling, persisted opt-out and snooze, manual check, drafts, offline UI and unchanged presets");
    }
    [STAThread]
    public static int Main()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        string root = Path.Combine(Path.GetTempPath(),"pilot-update-test-"+Guid.NewGuid().ToString("N"));
        try
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            Parser();
            Settings(root);
            return 0;
        }
        catch(Exception e) { Console.Error.WriteLine(e); return 1; }
        finally
        {
            app.Shutdown();
            if (Directory.Exists(root)) Directory.Delete(root,true);
        }
    }
}
