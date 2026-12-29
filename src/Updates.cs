using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace CodexRalphController
{
    internal sealed class PilotPreferences
    {
        public PilotPreferences() { autoCheck = proxyRecovery = recoverMonitor = notifications = networkRecovery = true; }
        public bool networkRecovery { get; set; }
        public bool trayOnClose { get; set; }
        public bool recoverMonitor { get; set; }
        public bool notifications { get; set; }
        public bool autoCheck { get; set; }
        public bool proxyRecovery { get; set; }
        public long lastAttempt { get; set; }
        public long lastSuccess { get; set; }
        public long remindAfter { get; set; }
        public string offeredTag { get; set; }
        public string offeredNotes { get; set; }
        public const long Day = 24L * 60 * 60 * 1000;

        public bool Due(long now)
        {
            return autoCheck && (lastAttempt <= 0 || lastAttempt > now + Day || now - lastAttempt >= Day);
        }
        public bool Remind(long now)
        {
            return autoCheck && (now >= remindAfter || remindAfter - now > Day) &&
                Updates.IsNewer(offeredTag, Updates.Current);
        }
        public static PilotPreferences Load(string path)
        {
            if (!File.Exists(path)) return new PilotPreferences();
            var prefs = new JavaScriptSerializer().Deserialize<PilotPreferences>(File.ReadAllText(path));
            if (prefs == null) throw new InvalidDataException();
            return prefs;
        }
        public void Save(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, new JavaScriptSerializer().Serialize(this), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    internal sealed class ReleaseInfo
    {
        public string Tag, Notes, Digest;
        public long Size;
    }

    internal static class Updates
    {
        const string Repo = "HenryLabsHQ/Codex-Pilot";
        const string Feed = "https://api.github.com/repos/" + Repo + "/releases?per_page=30";
        const string Setup = "CodexPilot-Setup.exe";
        const int MaxSetup = 64 * 1024 * 1024;
        public static readonly string Current = "v" + ((AssemblyInformationalVersionAttribute)
            Attribute.GetCustomAttribute(typeof(Updates).Assembly, typeof(AssemblyInformationalVersionAttribute))).InformationalVersion;
        static readonly Regex TagPattern = new Regex(@"\Av(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})(?:-beta\.([1-9][0-9]{0,5}))?\z",
            RegexOptions.CultureInvariant);

        static Version Parse(string tag)
        {
            var m = TagPattern.Match(tag ?? "");
            if (!m.Success) return null;
            return new Version(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture),
                m.Groups[4].Success ? int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture) : int.MaxValue);
        }
        public static bool IsNewer(string candidate, string current)
        {
            Version a = Parse(candidate), b = Parse(current);
            return a != null && b != null && a > b;
        }
        public static string Display(string tag)
        {
            return (tag ?? "").TrimStart('v').Replace("-beta.", " Beta ");
        }
        static string DownloadUrl(string tag)
        {
            if (Parse(tag) == null) throw new InvalidDataException();
            return "https://github.com/" + Repo + "/releases/download/" + tag + "/" + Setup;
        }
        sealed class Asset
        {
            public string name { get; set; }
            public string state { get; set; }
            public string digest { get; set; }
            public string browser_download_url { get; set; }
            public long size { get; set; }
        }
        sealed class Release
        {
            public string tag_name { get; set; }
            public bool draft { get; set; }
            public bool prerelease { get; set; }
            public string body { get; set; }
            public Asset[] assets { get; set; }
        }
        public static ReleaseInfo Select(string json, string current)
        {
            var releases = new JavaScriptSerializer { MaxJsonLength = 2097152, RecursionLimit = 36 }
                .Deserialize<Release[]>(json);
            if (releases == null || !releases.Any(r => r != null && !r.draft && Parse(r.tag_name) != null))
                throw new InvalidDataException("Empty release feed.");
            // GitHub's /latest excludes pre-releases. Compare beta numbers numerically.
            var best = releases.Where(r => r != null && !r.draft && IsNewer(r.tag_name, current)
                    && (!r.prerelease || r.tag_name.Contains("-beta.")))
                .OrderByDescending(r => Parse(r.tag_name)).FirstOrDefault();
            if (best == null) return null;
            var files = (best.assets ?? new Asset[0]).Where(f => f != null && f.name == Setup).ToArray();
            if (files.Length != 1 || files[0].state != "uploaded" || files[0].size <= 0 ||
                files[0].size > MaxSetup || files[0].browser_download_url != DownloadUrl(best.tag_name) ||
                !Regex.IsMatch(files[0].digest ?? "", @"\Asha256:[a-f0-9]{64}\z"))
                throw new InvalidDataException("Missing or unverified release asset.");
            string notes = best.body ?? "";
            return new ReleaseInfo { Tag = best.tag_name, Notes = notes.Substring(0, Math.Min(16000, notes.Length)),
                Digest = files[0].digest.Substring(7), Size = files[0].size };
        }

        public static string Notes(string body, bool english)
        {
            // Display inert text only. No HTML, XAML, links or remote images are loaded.
            string source = (body ?? "").Replace("\r", "");
            var split = Regex.Match(source, @"(?m)^#{1,4}\s*(?:中文说明|中文更新|中文版|简体中文|本次更新)\s*$");
            if (split.Success) source = english ? source.Substring(0, split.Index) : source.Substring(split.Index + split.Length);
            var lines = new List<string>();
            foreach (string raw in source.Split('\n'))
            {
                string s = raw.Trim();
                if (s.Length == 0 || s.StartsWith("#") || s.Contains("](") || s.StartsWith("<!--")) continue;
                if (s.StartsWith("- ") || s.StartsWith("* ")) s = "•  " + s.Substring(2);
                s = Regex.Replace(s.Replace("**", "").Replace("\x60", ""), @"[\p{Cc}\p{Cf}]", "");
                if (s.Length > 0) lines.Add(s.Length > 600 ? s.Substring(0, 600) + "…" : s);
                if (lines.Count >= 12) break;
            }
            return lines.Count == 0 ? (english ? "See the release on GitHub for details." : "详情见 GitHub 发布说明。") :
                string.Join("\n", lines);
        }

        public static bool TrustedRedirect(Uri u)
        {
            return u != null && u.IsAbsoluteUri && u.Scheme == Uri.UriSchemeHttps && u.IsDefaultPort &&
                u.UserInfo.Length == 0 && u.Fragment.Length == 0 &&
                (u.Host == "release-assets.githubusercontent.com" || u.Host == "objects.githubusercontent.com" ||
                 u.Host == "github-releases.githubusercontent.com");
        }

        static void Fetch(string url, Stream output, long limit, bool download, Action<int> progress)
        {
            // The inbox C# compiler otherwise selects a legacy TLS default.
            // Request TLS 1.2 explicitly on legacy .NET Framework targets.
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            var uri = new Uri(url);
            for (int hops = 0; hops < 4; hops++)
            {
                var request = (HttpWebRequest)WebRequest.Create(uri);
                request.Method = "GET";
                request.UserAgent = "Codex-Pilot-Updater";
                request.Accept = download ? "application/octet-stream" : "application/vnd.github+json";
                request.AllowAutoRedirect = false;
                request.UseDefaultCredentials = false;
                request.Timeout = 15000;
                request.ReadWriteTimeout = 20000;
                request.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    int status = (int)response.StatusCode;
                    if (download && (status == 301 || status == 302 || status == 303 || status == 307 || status == 308))
                    {
                        Uri next;
                        if (!Uri.TryCreate(response.Headers["Location"], UriKind.Absolute, out next) ||
                            !TrustedRedirect(next)) throw new InvalidDataException("Unexpected download location.");
                        uri = next;
                        continue;
                    }
                    if (status != 200 || response.ContentLength > limit)
                        throw new InvalidDataException("Unexpected response.");
                    using (var input = response.GetResponseStream())
                    {
                        byte[] buffer = new byte[32768];
                        int n, previous = -1;
                        long total = 0;
                        while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            total += n;
                            if (total > limit) throw new InvalidDataException("Response too large.");
                            output.Write(buffer, 0, n);
                            int percent = (int)(100 * total / limit);
                            if (progress != null && previous != percent) { progress(percent); previous = percent; }
                        }
                        if (download && total != limit) throw new InvalidDataException("Incomplete download.");
                    }
                    return;
                }
            }
            throw new InvalidDataException("Too many redirects.");
        }

        public static ReleaseInfo Check()
        {
            using (var data = new MemoryStream())
            {
                Fetch(Feed, data, 2097152, false, null);
                return Select(new UTF8Encoding(false, true).GetString(data.ToArray()), Current);
            }
        }
        public static void Verify(Stream data, ReleaseInfo release)
        {
            if (data.Length != release.Size) throw new InvalidDataException("Unexpected size.");
            data.Position = 0;
            using (var sha = SHA256.Create())
            {
                var hash = BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
                if (hash != release.Digest) throw new InvalidDataException("SHA-256 mismatch.");
            }
        }
        public static string Folder
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "CodexPilot", "Updates"); }
        }
        public static void Cleanup()
        {
            try
            {
                if (!Directory.Exists(Folder) || (File.GetAttributes(Folder) & FileAttributes.ReparsePoint) != 0) return;
                foreach (string file in Directory.EnumerateFiles(Folder, "pilot-*.exe"))
                    if (Regex.IsMatch(Path.GetFileName(file), @"\Apilot-[0-9a-f]{32}\.exe\z") &&
                        File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddHours(-1))
                        try { File.Delete(file); } catch (IOException) { }
            }
            catch (Exception) { }
        }
        public static string Download(ReleaseInfo release, Action<int> progress)
        {
            if (!IsNewer(release.Tag, Current) || release.Size <= 0 || release.Size > MaxSetup)
                throw new InvalidDataException();
            Directory.CreateDirectory(Folder);
            string file = Path.Combine(Folder, "pilot-" + Guid.NewGuid().ToString("N") + ".exe");
            try
            {
                using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    Fetch(DownloadUrl(release.Tag), stream, release.Size, true, progress);
                    Verify(stream, release);
                }
                return file;
            }
            catch { try { File.Delete(file); } catch { } throw; }
        }
        public static void VerifyInstaller(string file, ReleaseInfo release)
        {
            var info = FileVersionInfo.GetVersionInfo(file);
            if (!IsNewer(release.Tag, Current) || info.ProductVersion != release.Tag.Substring(1) ||
                info.CompanyName != "HenryLabsHQ" || info.FileDescription != "Codex Pilot Setup")
                throw new InvalidDataException("Wrong product or version.");
        }
    }
}
