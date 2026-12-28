// LarpLauncher - launcher with auto-update for LARP (larpcity/larp on git.larpcity.xyz, GTA HUB mirror as fallback).
//
// Updating LARP is "extract the zip over the install", but the zips carry a top folder (Larp\...) next to a
// loose INSTALL-UPDATE.txt, so extracting into the Larp folder itself yields Larp\Larp\. This launcher finds the
// folder inside the zip that holds bin\larp.exe and maps it onto the install, whatever the zip's layout.
//
// Steps of an update: query the releases API, pick the latest release of the right flavor (NVIDIA / AMD),
// download UPDATE.zip when the install is on the release just before it, FULL.zip otherwise, check size and the
// SHA-256 printed in the release notes, extract to a staging folder, back up the files about to be replaced,
// copy over. User files (options.ini, controls.ini, game-dir.txt) and cache\ data\ logs\ are never touched.
//
// Build: build.cmd (uses the C# compiler shipped with Windows, .NET Framework 4.x, C# 5).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace LarpLauncher
{
    // ---------------------------------------------------------------- language: French or English
    static class Lang
    {
        public static bool Fr;

        // "auto" follows the Windows display language: French for fr-*, English for everything else.
        public static void Set(string setting)
        {
            setting = (setting ?? "auto").ToLowerInvariant();
            Fr = setting == "fr" || (setting != "en" && CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "fr");
        }

        public static string T(string fr, string en) { return Fr ? fr : en; }
    }

    // ---------------------------------------------------------------- settings (launcher.ini next to the exe)
    class Settings
    {
        public string InstallDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CNF-Larp", "Larp");
        // LARP's own releases live on git.larpcity.xyz since December 2026. The old GitHub repository answers 451 (legal
        // takedown) and the GTA HUB mirror, which copied it, stopped at v1.3.1-rc.3: it is only the fallback.
        public const string LarpCityApi = "https://git.larpcity.xyz/api/v1/repos/larpcity/larp/releases?limit=30";
        public const string GitHubApi = "https://api.github.com/repos/larpcity/larp/releases?per_page=30";
        public const string MirrorApi = "https://git.gtahub.st/api/v1/repos/github/gamingwithhomie--larp/releases?limit=30";
        public string ApiUrl = LarpCityApi;
        public string FallbackApiUrl = MirrorApi;
        public string Flavor = "auto";          // auto | nvidia | amd
        public bool IncludePrerelease = false;
        public bool AutoUpdate = true;
        public bool CloseOnPlay = true;
        public bool RequireHash = false;        // refuse an update whose SHA-256 is missing from the release notes
        public bool AutoClearCache = true;      // clear cache\shaders + cache\pipelines after an update the notes mark "Cache Impact: FULL",
                                                // and the pipeline folders of drivers no longer installed
        public string Language = "auto";        // auto | en | fr
        public string CompileThreads = "auto";  // auto | 1..32 -> LARP_PRELOAD_THREADS
        public bool SelfUpdate = true;          // look for a newer launcher at start and offer it
        public bool NvidiaHeapCheck = true;     // check NVIDIA's shader heap at start, offer to raise it (0x887A0005 crashes)
        public int SavesToKeep = 10;            // save backups (data\ + ini files) kept in .larp-launcher\saves
        // Any LARP_* key written in launcher.ini, passed to the game as is (launch.ps1 itself wipes LARP_* from the shell).
        public List<KeyValuePair<string, string>> LarpEnv = new List<KeyValuePair<string, string>>();

        // Since v1.4-rc.2 LARP keeps 2 of its N compile places for what the game is waiting for (URGENT_RESERVE in
        // larp-gpu/src/pipeline/make.rs): with LARP_PRELOAD_THREADS=6 only 4 queued shaders compile at once.
        static readonly Ver ReserveSince = Ver.Parse("v1.4-rc.2");
        static int Reserve(Ver larp) { return larp != null && larp.CompareTo(ReserveSince) >= 0 ? 2 : 0; }

        // The LARP_PRELOAD_THREADS that really compiles `wanted` shaders at once, and how many a given value compiles.
        public static int WorkersToAsk(int wanted, Ver larp) { return wanted <= 1 ? 1 : Math.Min(32, wanted + Reserve(larp)); }
        public static int WorkersAtOnce(int asked, Ver larp) { return Math.Max(1, asked - Reserve(larp)); }

        // What the game gets on top of launch.ps1's own switches; `larp` is the installed version.
        public List<KeyValuePair<string, string>> GameEnv(Ver larp)
        {
            var env = LarpEnv.Where(kv => !string.Equals(kv.Key, "LARP_PRELOAD_THREADS", StringComparison.OrdinalIgnoreCase)).ToList();
            int n;
            if (int.TryParse(CompileThreads, out n) && n >= 1 && n <= 32)
                env.Insert(0, new KeyValuePair<string, string>("LARP_PRELOAD_THREADS", WorkersToAsk(n, larp).ToString(CultureInfo.InvariantCulture)));
            return env;
        }

        public string FilePath;

        public static Settings Load(string path)
        {
            var s = new Settings();
            s.FilePath = path;
            if (!File.Exists(path)) { s.Save(); return s; }
            bool sawFallback = false;
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = Regex.Replace(raw, "[;#].*$", "").Trim();
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                string v = line.Substring(eq + 1).Trim();
                switch (k)
                {
                    case "install_dir": if (v.Length > 0) s.InstallDir = Environment.ExpandEnvironmentVariables(v); break;
                    case "api_url": if (v.Length > 0) s.ApiUrl = v; break;
                    case "fallback_api_url": s.FallbackApiUrl = v; sawFallback = true; break;
                    case "flavor": s.Flavor = v.ToLowerInvariant(); break;
                    case "include_prerelease": s.IncludePrerelease = Bool(v); break;
                    case "auto_update": s.AutoUpdate = Bool(v); break;
                    case "close_on_play": s.CloseOnPlay = Bool(v); break;
                    case "require_hash": s.RequireHash = Bool(v); break;
                    case "auto_clear_cache": s.AutoClearCache = Bool(v); break;
                    case "language": s.Language = v.ToLowerInvariant(); break;
                    case "compile_threads": s.CompileThreads = v.ToLowerInvariant(); break;
                    case "self_update": s.SelfUpdate = Bool(v); break;
                    case "nvidia_heap_check": s.NvidiaHeapCheck = Bool(v); break;
                    case "saves_to_keep": { int n; if (int.TryParse(v, out n) && n >= 0) s.SavesToKeep = n; } break;
                    default:
                        if (Regex.IsMatch(k, "^larp_[a-z0-9_]+$") && v.Length > 0)
                            s.LarpEnv.Add(new KeyValuePair<string, string>(k.ToUpperInvariant(), v));
                        break;
                }
            }
            // An older launcher's default source: the mirror without a fallback (v1.0-v1.2), GitHub (v1.3-v1.6). Move it
            // to LARP's new home and write the file. An address the user chose is left alone.
            if ((!sawFallback && s.ApiUrl == MirrorApi) || s.ApiUrl == GitHubApi)
            {
                s.ApiUrl = LarpCityApi;
                if (!sawFallback) s.FallbackApiUrl = MirrorApi;
                s.Save();
            }
            return s;
        }

        static bool Bool(string v) { v = v.ToLowerInvariant(); return v == "1" || v == "true" || v == "yes" || v == "oui"; }
        static string B(bool b) { return b ? "1" : "0"; }

        public void Save()
        {
            var sb = new StringBuilder();
            sb.AppendLine("; LarpLauncher settings. ; starts a comment.");
            sb.AppendLine("; Folder of the LARP install (the one holding bin\\larp.exe and series-x.cmd).");
            sb.AppendLine("install_dir = " + InstallDir);
            sb.AppendLine("; Releases API to read first (GitHub or Forgejo/Gitea): LARP's own site by default.");
            sb.AppendLine("api_url = " + ApiUrl);
            sb.AppendLine("; Used when api_url fails or lists no release (taken down, outage). Empty = none.");
            sb.AppendLine("fallback_api_url = " + FallbackApiUrl);
            sb.AppendLine("; auto (read from BUILD.txt), nvidia or amd.");
            sb.AppendLine("flavor = " + Flavor);
            sb.AppendLine("; 1 = also take pre-releases (the -amd test builds).");
            sb.AppendLine("include_prerelease = " + B(IncludePrerelease));
            sb.AppendLine("; 1 = check and install updates when the launcher opens.");
            sb.AppendLine("auto_update = " + B(AutoUpdate));
            sb.AppendLine("; 1 = close the launcher once the game is started.");
            sb.AppendLine("close_on_play = " + B(CloseOnPlay));
            sb.AppendLine("; 1 = refuse an update whose SHA-256 is not in the release notes.");
            sb.AppendLine("require_hash = " + B(RequireHash));
            sb.AppendLine("; 1 = after an update whose release notes say \"Shader Cache Impact: FULL\", delete cache\\shaders and");
            sb.AppendLine(";     cache\\pipelines (no longer usable, several GB). cache\\dstorage and cache\\images are kept.");
            sb.AppendLine(";     Also deletes the pipelines compiled for a graphics driver that is no longer installed.");
            sb.AppendLine("auto_clear_cache = " + B(AutoClearCache));
            sb.AppendLine("; auto (follows the Windows language), en or fr.");
            sb.AppendLine("language = " + Language);
            sb.AppendLine("; Shaders compiled at once (LARP_PRELOAD_THREADS). auto = LARP's own choice, capped by RAM:");
            sb.AppendLine(";   4 up to 16 GB, 6 up to 24 GB, 12 up to 32 GB. A number (1-32) lifts the cap; each worker adds ~0.5 GB.");
            sb.AppendLine(";   Since v1.4 LARP keeps 2 of its workers for what the game waits for: auto really compiles 2 fewer at once,");
            sb.AppendLine(";   and for a number the launcher asks LARP for 2 more, so that many really compile.");
            sb.AppendLine("compile_threads = " + CompileThreads);
            sb.AppendLine("; 1 = look for a newer LarpLauncher.exe at start and offer to install it (SHA-256 checked).");
            sb.AppendLine("self_update = " + B(SelfUpdate));
            sb.AppendLine("; 1 = at start, check NVIDIA's shader heap (larp.exe nv-profile) and offer to raise it to 2048 MiB");
            sb.AppendLine(";     when it is below 1024 MiB: the cause of \"device removed\" crashes (0x887A0005, exit -2005270523).");
            sb.AppendLine("nvidia_heap_check = " + B(NvidiaHeapCheck));
            sb.AppendLine("; Before each update, data\\ (saves), options.ini and controls.ini are zipped to .larp-launcher\\saves.");
            sb.AppendLine("; How many zips to keep (0 = no save backup).");
            sb.AppendLine("saves_to_keep = " + SavesToKeep.ToString(CultureInfo.InvariantCulture));
            sb.AppendLine("; Any other LARP_* switch, one per line (e.g. LARP_HDR = 1), is passed to the game.");
            foreach (var kv in LarpEnv) sb.AppendLine(kv.Key + " = " + kv.Value);
            File.WriteAllText(FilePath, sb.ToString(), new UTF8Encoding(false));
        }
    }

    // ---------------------------------------------------------------- versions
    class Ver : IComparable<Ver>
    {
        public string Tag;          // as written: v1.2.1, v1.1.12-amd.2
        public int[] Nums;
        public string Suffix;       // "amd.2" or ""

        public static Ver Parse(string s)
        {
            if (s == null) return null;
            var m = Regex.Match(s, @"v?(\d+(?:\.\d+){1,3})(?:-([0-9A-Za-z][0-9A-Za-z.\-]*))?");
            if (!m.Success) return null;
            var v = new Ver();
            v.Tag = "v" + m.Groups[1].Value + (m.Groups[2].Success ? "-" + m.Groups[2].Value : "");
            v.Nums = m.Groups[1].Value.Split('.').Select(int.Parse).ToArray();
            v.Suffix = m.Groups[2].Success ? m.Groups[2].Value.TrimEnd('.', '-') : "";
            return v;
        }

        // Numbers first; for equal numbers a suffixed build (v1.1.12-amd.2) comes after the plain one, as this
        // project ships the -amd builds after the release they derive from.
        public int CompareTo(Ver o)
        {
            for (int i = 0; i < Math.Max(Nums.Length, o.Nums.Length); i++)
            {
                int a = i < Nums.Length ? Nums[i] : 0, b = i < o.Nums.Length ? o.Nums[i] : 0;
                if (a != b) return a.CompareTo(b);
            }
            if (Suffix == o.Suffix) return 0;
            // A release candidate or beta (v1.2.6-rc.2) comes before its final release; a build suffix (-amd.2) after.
            if (Suffix.Length == 0) return IsPre(o.Suffix) ? 1 : -1;
            if (o.Suffix.Length == 0) return IsPre(Suffix) ? -1 : 1;
            return CompareSuffix(Suffix, o.Suffix);
        }

        static bool IsPre(string suffix) { return Regex.IsMatch(suffix, @"^(rc|alpha|beta|pre|preview|dev|test)(\b|\d)", RegexOptions.IgnoreCase); }

        // A test build (v1.3.1-rc.3-test1): "Test build, not a release", usually one larp.exe over the previous rc.
        public bool IsTest { get { return Regex.IsMatch(Suffix, @"(^|[.\-])test\d*($|[.\-])", RegexOptions.IgnoreCase); } }

        // rc.2 < rc.3-test1 < rc.3: a trailing pre-release part (-test1, -rc.1) puts a suffix before the shorter one.
        static int CompareSuffix(string a, string b)
        {
            var pa = a.Split('.', '-'); var pb = b.Split('.', '-');
            for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
            {
                if (i >= pa.Length) return IsPre(pb[i]) ? 1 : -1;
                if (i >= pb.Length) return IsPre(pa[i]) ? -1 : 1;
                int na, nb;
                int c = (int.TryParse(pa[i], out na) && int.TryParse(pb[i], out nb)) ? na.CompareTo(nb) : string.CompareOrdinal(pa[i], pb[i]);
                if (c != 0) return c;
            }
            return 0;
        }

        public bool SameAs(Ver o) { return o != null && CompareTo(o) == 0; }
        public override string ToString() { return Tag; }
    }

    class Asset { public string Name; public long Size; public string Url; }

    class Release
    {
        public string Tag, Name, Body, HtmlUrl, Published;
        public bool Prerelease;
        public Ver Version;
        public List<Asset> Assets = new List<Asset>();

        public Asset Find(string flavor, bool full)
        {
            string kind = full ? "FULL" : "UPDATE";
            string re = flavor == "amd"
                ? @"^larp-.+-windows-amd-" + kind + @"\.zip$"
                : @"^larp-.+-windows(-nvidia)?-" + kind + @"\.zip$";
            return Assets.FirstOrDefault(a => Regex.IsMatch(a.Name, re, RegexOptions.IgnoreCase));
        }

        // "Shader Cache Impact vs `v1.1.12`: FULL", "Shader Cache Impact from `v1.1.7` ...: NONE", "Shader Cache
        // Impact: FULL once on first launch": FULL, PARTIAL, NONE, or null when the notes do not say.
        public string CacheImpact()
        {
            if (Body == null) return null;
            var m = Regex.Match(Body, @"Shader\s+Cache\s+Impact[^:\r\n]*:\s*\**\s*(FULL|PARTIAL|NONE)", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value.ToUpperInvariant() : null;
        }

        // The notes carry a "| `file.zip` | size | `SHA256` |" table: take the 64-hex value on the asset's line.
        public string HashOf(string assetName)
        {
            if (Body == null) return null;
            foreach (var line in Body.Split('\n'))
            {
                if (line.IndexOf(assetName, StringComparison.OrdinalIgnoreCase) < 0) continue;
                var m = Regex.Match(line, @"\b[0-9A-Fa-f]{64}\b");
                if (m.Success) return m.Value.ToUpperInvariant();
            }
            return null;
        }
    }

    class Installed
    {
        public Ver Version;
        public string Flavor;   // nvidia | amd
        public string BuildText;
    }

    class Plan
    {
        public Release Release;
        public Asset Asset;
        public bool Full;
        public string Hash;
        public string Why;
        public bool SourceBehind;   // the source's newest release is older than the install: a mirror that stopped
        public string CacheFullAt;  // first release between installed and latest whose notes say the cache is FULLY invalid
    }

    // ---------------------------------------------------------------- the update engine (no UI)
    class Updater
    {
        public Settings S;
        public Action<string> Log = delegate { };
        public Action<int, string> Progress = delegate { };

        static readonly string[] KeepIfPresent = { "options.ini", "controls.ini", "game-dir.txt" };
        static readonly string[] NeverTouch = { "cache/", "data/", "logs/" };

        public Updater(Settings s) { S = s; }
        static string L(string fr, string en) { return Lang.T(fr, en); }

        public string Root { get { return Path.GetDirectoryName(Path.GetFullPath(S.InstallDir).TrimEnd('\\')); } }
        public string Work { get { return Path.Combine(Root, ".larp-launcher"); } }

        public Installed ReadInstalled()
        {
            var inst = new Installed();
            string build = Path.Combine(S.InstallDir, "BUILD.txt");
            if (!File.Exists(Path.Combine(S.InstallDir, "bin", "larp.exe"))) return null;
            if (File.Exists(build))
            {
                inst.BuildText = File.ReadAllText(build);
                inst.Version = Ver.Parse(inst.BuildText);
                inst.Flavor = Regex.IsMatch(inst.BuildText, @"\bAMD\b|amd-test", RegexOptions.IgnoreCase) ? "amd" : "nvidia";
            }
            else inst.Flavor = "nvidia";
            if (S.Flavor == "nvidia" || S.Flavor == "amd") inst.Flavor = S.Flavor;
            return inst;
        }

        // Flavor when nothing is installed yet: the setting, else the graphics card (NVIDIA wins when both).
        public string FreshFlavor()
        {
            if (S.Flavor == "nvidia" || S.Flavor == "amd") return S.Flavor;
            try
            {
                var names = new List<string>();
                using (var q = new System.Management.ManagementObjectSearcher("SELECT Name FROM Win32_VideoController"))
                    foreach (System.Management.ManagementObject o in q.Get()) names.Add(Convert.ToString(o["Name"]));
                if (names.Any(n => n.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0)) return "nvidia";
                if (names.Any(n => Regex.IsMatch(n, @"\bAMD\b|Radeon", RegexOptions.IgnoreCase))) return "amd";
            }
            catch { }
            return "nvidia";
        }

        public string GameDirFile { get { return Path.Combine(S.InstallDir, "game-dir.txt"); } }

        const string EnvBegin = "# >>> LarpLauncher: switches from launcher.ini, rewritten at each launch and update. Edit launcher.ini, not this.";
        const string EnvEnd = "# <<< LarpLauncher";

        public List<KeyValuePair<string, string>> GameEnv()
        {
            var inst = ReadInstalled();
            return S.GameEnv(inst != null ? inst.Version : null);
        }

        // bin\launch.ps1 starts by deleting every LARP_* variable it inherits, and each LARP update replaces the file, so
        // the launcher's switches are written as a block right after that wipe, and the block is rewritten at each
        // launch and after each update (also covering series-x.cmd / series-s.cmd started by hand). Returns false when
        // launch.ps1 no longer has the wipe line to anchor on.
        public bool ApplyGameEnv()
        {
            string ps1 = Path.Combine(S.InstallDir, "bin", "launch.ps1");
            if (!File.Exists(ps1)) return false;
            byte[] raw = File.ReadAllBytes(ps1);
            bool bom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
            string text = new UTF8Encoding(false).GetString(raw, bom ? 3 : 0, raw.Length - (bom ? 3 : 0));
            string nl = text.Contains("\r\n") ? "\r\n" : "\n";

            var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None).ToList();
            int b = lines.FindIndex(l => l == EnvBegin);
            if (b >= 0)
            {
                int e = lines.FindIndex(b, l => l == EnvEnd);
                lines.RemoveRange(b, (e >= 0 ? e : b) - b + 1);
            }
            var env = GameEnv();
            int anchor = lines.FindIndex(l => Regex.IsMatch(l, @"Get-ChildItem\s+env:LARP_\*.*Remove-Item", RegexOptions.IgnoreCase));
            if (anchor < 0)
            {
                if (env.Count > 0) Log(L("Attention : bin\\launch.ps1 a changé de forme, les réglages LARP_* du launcher ne sont pas appliqués.",
                                         "Warning: bin\\launch.ps1 changed shape, the launcher's LARP_* switches are not applied."));
                return false;
            }
            if (env.Count > 0)
            {
                var block = new List<string> { EnvBegin };
                foreach (var kv in env) block.Add("$env:" + kv.Key + " = '" + kv.Value.Replace("'", "''") + "'");
                block.Add(EnvEnd);
                lines.InsertRange(anchor + 1, block);
            }
            string result = string.Join(nl, lines);
            if (result != text)
            {
                var bytes = new List<byte>();
                if (bom) bytes.AddRange(new byte[] { 0xEF, 0xBB, 0xBF });
                bytes.AddRange(new UTF8Encoding(false).GetBytes(result));
                File.WriteAllBytes(ps1, bytes.ToArray());
            }
            return true;
        }

        // Same file configure.ps1 writes (Set-Content -Encoding utf8: UTF-8 with BOM, one line).
        public void WriteGameDir(string dir)
        {
            File.WriteAllText(GameDirFile, dir + "\r\n", new UTF8Encoding(true));
        }

        public string LastSource;  // where the last FetchReleases got its list: "GitHub", "miroir GTA HUB"...

        public static string SourceName(string url)
        {
            string host;
            try { host = new Uri(url).Host.ToLowerInvariant(); } catch { return url; }
            if (host == "api.github.com" || host == "github.com") return "GitHub";
            if (host == "git.larpcity.xyz") return "LarpCity";
            if (host.EndsWith("gtahub.st")) return L("miroir GTA HUB", "GTA HUB mirror");
            return host;
        }

        // No ETag cache: GitHub's release lists carry download counters, so their ETag changes all the time, and an
        // anonymous 304 counts against the 60 requests/hour limit anyway (tested). The mirror fallback covers the limit.
        static string GetString(string url)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "LarpLauncher/" + Program.Version;
            req.Timeout = 15000; req.ReadWriteTimeout = 30000;
            if (req.RequestUri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)) req.Accept = "application/vnd.github+json";
            try
            {
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    return sr.ReadToEnd();
            }
            catch (WebException ex)
            {
                var r = ex.Response as HttpWebResponse;
                // 403 from GitHub is usually its 60 requests/hour limit for anonymous clients; 451 a legal takedown.
                if (r != null) throw new Exception("HTTP " + (int)r.StatusCode + (r.StatusCode == HttpStatusCode.Forbidden && r.Headers["X-RateLimit-Remaining"] == "0" ? L(" (limite de requêtes GitHub atteinte)", " (GitHub request limit reached)") : ""));
                throw new Exception(ex.Message);
            }
        }

        // api_url (the project's own releases) first; fallback_api_url when it fails or lists nothing (repository taken
        // down, outage, request limit).
        public List<Release> FetchReleases()
        {
            var urls = new List<string> { ListUrl(S.ApiUrl) };
            if (!string.IsNullOrEmpty(S.FallbackApiUrl) && S.FallbackApiUrl != S.ApiUrl) urls.Add(ListUrl(S.FallbackApiUrl));
            string source;
            var list = FetchFrom(urls, out source);
            LastSource = source;
            return list;
        }

        // LARP publishes several pre-releases per version (rc, -amd, -arc, -linux): 13 of the mirror's newest 30 were
        // pre-releases ahead of v1.3.0, and the stable release just before the latest is needed to pick UPDATE.zip.
        // So ask for the longest page (GitHub 100, Forgejo 50) and, without include_prerelease, let Forgejo leave the
        // pre-releases out (GitHub has no such filter).
        string ListUrl(string url)
        {
            url = Regex.Replace(url, @"([?&]per_page=)\d+", "${1}100");
            url = Regex.Replace(url, @"([?&]limit=)\d+", "${1}50");
            if (!S.IncludePrerelease && url.IndexOf("/api/v1/", StringComparison.OrdinalIgnoreCase) >= 0 && url.IndexOf("pre-release=", StringComparison.OrdinalIgnoreCase) < 0)
                url += (url.Contains("?") ? "&" : "?") + "pre-release=false";
            return url;
        }

        List<Release> FetchFrom(List<string> urls, out string source)
        {
            Exception last = null;
            for (int i = 0; i < urls.Count; i++)
            {
                bool empty = false;
                try
                {
                    var list = ParseReleases(GetString(urls[i]));
                    if (list.Count == 0) { empty = true; throw new Exception(L("aucune release", "no releases")); }
                    source = SourceName(urls[i]);
                    return list;
                }
                catch (Exception ex)
                {
                    last = ex;
                    if (i + 1 < urls.Count)
                        Log(SourceName(urls[i]) + (empty ? L(" ne liste aucune release (retirées du dépôt ?)", " lists no release (removed from the repository?)")
                                                         : L(" ne répond pas (", " is not answering (") + ex.Message + ")")
                            + L(" : on passe par le ", ": using the ") + SourceName(urls[i + 1]) + ".");
                }
            }
            throw new Exception(L("impossible de lire les releases : ", "cannot read the releases: ") + (last != null ? last.Message : "?"));
        }

        // Since v1.2.5 LARP attaches its hashes as a sha256.txt asset ("<sha256>  <file name>" per line) instead of
        // printing them in the notes. Used when the notes have none for this zip.
        string HashFromSumsFile(Release rel, string assetName)
        {
            var sums = rel.Assets.FirstOrDefault(a => a.Url != null && Regex.IsMatch(a.Name ?? "", @"^(sha256(sums)?(\.txt)?|.*\.sha256)$", RegexOptions.IgnoreCase));
            if (sums == null) return null;
            try
            {
                foreach (var line in GetString(sums.Url).Split('\n'))
                {
                    var m = Regex.Match(line.Trim(), @"^([0-9A-Fa-f]{64})\s+\*?(.+)$");
                    if (m.Success && string.Equals(m.Groups[2].Value.Trim(), assetName, StringComparison.OrdinalIgnoreCase))
                    {
                        Log(L("SHA-256 lu dans ", "SHA-256 read from ") + sums.Name + ".");
                        return m.Groups[1].Value.ToUpperInvariant();
                    }
                }
            }
            catch (Exception ex) { Log(sums.Name + L(" illisible : ", " unreadable: ") + ex.Message); }
            return null;
        }

        // ------------------------------------------------ the launcher's own updates
        const string SelfGitHubApi = "https://api.github.com/repos/SkyPh3nix/Larp-Launcher/releases?per_page=10";
        const string SelfMirrorApi = "https://git.gtahub.st/api/v1/repos/Sky_Ph3nix/Larp-Launcher/releases?limit=10";
        const string SelfAsset = "LarpLauncher.exe";

        public class SelfRelease { public Release Release; public Asset Asset; public string Hash; }

        // The newest launcher release above this one, or null. Pre-releases are never offered.
        public SelfRelease CheckSelf()
        {
            string source;
            var list = FetchFrom(new List<string> { SelfGitHubApi, SelfMirrorApi }, out source);
            var me = Ver.Parse(Program.Version);
            var best = list.Where(r => !r.Prerelease && r.Assets.Any(a => string.Equals(a.Name, SelfAsset, StringComparison.OrdinalIgnoreCase)))
                           .OrderByDescending(r => r.Version).FirstOrDefault();
            if (best == null || best.Version.CompareTo(me) <= 0) return null;
            return new SelfRelease
            {
                Release = best,
                Asset = best.Assets.First(a => string.Equals(a.Name, SelfAsset, StringComparison.OrdinalIgnoreCase)),
                Hash = best.HashOf(SelfAsset) ?? HashFromSumsFile(best, SelfAsset)
            };
        }

        public static string SelfPath { get { return System.Reflection.Assembly.GetEntryAssembly().Location; } }

        // Downloads the new exe next to this one, checks its size and the SHA-256 printed in that release's notes,
        // then swaps the files: Windows lets a running exe be renamed, so this one becomes LarpLauncher.exe.old and
        // the new one takes its name. The .old file is deleted by the next start (CleanupSelf). Returns the new path.
        public string InstallSelf(SelfRelease su)
        {
            if (su.Hash == null) throw new Exception(L("pas de SHA-256 pour LarpLauncher.exe dans les notes de ", "no SHA-256 for LarpLauncher.exe in the notes of ") + su.Release.Version.Tag + L(" : mise à jour du launcher refusée", ": launcher update refused"));
            string exe = SelfPath, fresh = exe + ".new", old = exe + ".old";
            Log(L("Téléchargement du launcher ", "Downloading launcher ") + su.Release.Version.Tag);
            Download(su.Asset.Url, fresh, su.Asset.Size);
            long got = new FileInfo(fresh).Length;
            string sha = Sha256(fresh);
            if ((su.Asset.Size > 0 && got != su.Asset.Size) || sha != su.Hash)
            {
                File.Delete(fresh);
                throw new Exception(L("le launcher téléchargé ne correspond pas aux notes de version (SHA-256 ", "the downloaded launcher does not match its release notes (SHA-256 ") + sha + L(", attendu ", ", expected ") + su.Hash + L(") : rien n'a été remplacé", "): nothing was replaced"));
            }
            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);
            try { File.Move(fresh, exe); }
            catch { File.Move(old, exe); throw; }
            Log(L("Launcher mis à jour : ", "Launcher updated: ") + Program.Version + " -> " + su.Release.Version.Tag.TrimStart('v') + L(" (SHA-256 conforme).", " (SHA-256 matches)."));
            return exe;
        }

        // The previous exe can still be exiting when the new one starts: try for a few seconds.
        public static void CleanupSelf()
        {
            string old = SelfPath + ".old";
            for (int i = 0; i < 20 && File.Exists(old); i++)
            {
                try { File.Delete(old); } catch { System.Threading.Thread.Sleep(500); }
            }
        }

        // ------------------------------------------------ saves
        // Zips data\ (saves), options.ini, controls.ini and game-dir.txt to .larp-launcher\saves before an update, and
        // keeps the newest SavesToKeep. Updates never write there, but a new LARP version could damage a save when it
        // loads it. Returns the zip, or null when there was nothing to keep.
        public string BackupSaves(string label)
        {
            if (S.SavesToKeep <= 0) return null;
            string inst = Path.GetFullPath(S.InstallDir), data = Path.Combine(inst, "data");
            var loose = new[] { "options.ini", "controls.ini", "game-dir.txt" }.Select(n => Path.Combine(inst, n)).Where(File.Exists).ToList();
            bool hasData = Directory.Exists(data) && Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories).Any();
            if (!hasData && loose.Count == 0) return null;
            string dir = Path.Combine(Work, "saves");
            Directory.CreateDirectory(dir);
            string zip = Path.Combine(dir, DateTime.Now.ToString("yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture) + "_" + Regex.Replace(label, @"[^0-9A-Za-z.\-]", "") + ".zip");
            string part = zip + ".part";
            if (File.Exists(part)) File.Delete(part);
            using (var z = ZipFile.Open(part, ZipArchiveMode.Create))
            {
                if (hasData)
                    foreach (var f in Directory.GetFiles(data, "*", SearchOption.AllDirectories))
                        z.CreateEntryFromFile(f, "data/" + f.Substring(data.Length + 1).Replace('\\', '/'));
                foreach (var f in loose) z.CreateEntryFromFile(f, Path.GetFileName(f));
            }
            File.Move(part, zip);
            foreach (var oldZip in new DirectoryInfo(dir).GetFiles("*.zip").OrderByDescending(f => f.Name).Skip(S.SavesToKeep))
                try { oldZip.Delete(); } catch { }
            return zip;
        }

        // ------------------------------------------------ larp.exe changed by another tool
        // Patchers and translations (LARP-Patcher, larp-ru...) rewrite bin\larp.exe; an update puts the official one back
        // and their change is gone. The launcher keeps the SHA-256 of the larp.exe it installed to notice that first.
        string ExeRecord { get { return Path.Combine(Work, "larp-exe.sha256"); } }

        void RecordLarpExe()
        {
            try { Directory.CreateDirectory(Work); File.WriteAllText(ExeRecord, Sha256(Path.Combine(S.InstallDir, "bin", "larp.exe"))); } catch { }
        }

        // SHA-256 of bin\larp.exe when it is not the one the launcher installed, else null.
        public string ModifiedLarpExe()
        {
            string exe = Path.Combine(S.InstallDir, "bin", "larp.exe");
            if (!File.Exists(exe)) return null;
            if (!File.Exists(ExeRecord))
            {
                // Installed by a launcher before 1.5: larp.exe is still the launcher's copy if nothing wrote it since.
                // It then carries the zip's timestamp: whole even seconds (zip times have a 2-second step), and that
                // time comes from the build machine's clock, so it can even be later than the install. A tool that
                // rewrote the file leaves the time of the write, with its fraction of a second.
                string it = Path.Combine(Work, "installed.txt");
                var written = File.GetLastWriteTimeUtc(exe);
                bool zipStamped = written.Ticks % TimeSpan.FromSeconds(2).Ticks == 0;
                if (File.Exists(it) && (zipStamped || written <= File.GetLastWriteTimeUtc(it))) RecordLarpExe();
                return null;
            }
            string cur = Sha256(exe);
            return string.Equals(cur, File.ReadAllText(ExeRecord).Trim(), StringComparison.OrdinalIgnoreCase) ? null : cur;
        }

        // Asked before an update replaces a modified larp.exe; false cancels the update. The window shows a dialog.
        public Func<bool> ConfirmReplaceModified = () => true;

        List<Release> ParseReleases(string json)
        {
            var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var arr = js.DeserializeObject(json) as object[];
            if (arr == null) throw new Exception("unexpected API answer (not a list of releases)");
            var list = new List<Release>();
            foreach (Dictionary<string, object> o in arr)
            {
                if (Get<bool>(o, "draft")) continue;
                var r = new Release
                {
                    Tag = Get<string>(o, "tag_name"),
                    Name = Get<string>(o, "name"),
                    Body = Get<string>(o, "body"),
                    HtmlUrl = Get<string>(o, "html_url"),
                    Published = Get<string>(o, "published_at"),
                    Prerelease = Get<bool>(o, "prerelease"),
                };
                r.Version = Ver.Parse(r.Tag);
                if (r.Version == null) continue;
                var assets = o.ContainsKey("assets") ? o["assets"] as object[] : null;
                if (assets != null)
                    foreach (Dictionary<string, object> a in assets)
                        r.Assets.Add(new Asset { Name = Get<string>(a, "name"), Size = a.ContainsKey("size") && a["size"] != null ? Convert.ToInt64(a["size"]) : 0, Url = Get<string>(a, "browser_download_url") });
                list.Add(r);
            }
            return list;
        }

        static T Get<T>(Dictionary<string, object> o, string k)
        {
            object v;
            if (o.TryGetValue(k, out v) && v is T) return (T)v;
            return default(T);
        }

        // Latest release with a zip for this flavor; UPDATE when the install is on the eligible release just
        // before it (what the release notes say UPDATE is for), FULL otherwise or when forced.
        public Plan MakePlan(List<Release> all, Installed inst, bool forceFull)
        {
            string flavor = inst != null ? inst.Flavor : FreshFlavor();
            // Test builds are never offered, even with include_prerelease: each one is a single larp.exe meant for
            // one earlier rc (v1.3.1-rc.3-test1 over rc.2), and the next rc carries what it tested.
            var eligible = all.Where(r => (S.IncludePrerelease || !r.Prerelease) && !r.Version.IsTest && r.Find(flavor, true) != null)
                              .OrderByDescending(r => r.Version).ToList();
            if (eligible.Count == 0) return null;
            var latest = eligible[0];
            var plan = new Plan { Release = latest };

            Ver cur = inst != null ? inst.Version : null;
            if (!forceFull && cur != null && cur.CompareTo(latest.Version) >= 0)
            {
                // Older than the install: this source is behind (a mirror that stopped), so it cannot say "up to date".
                plan.SourceBehind = cur.CompareTo(latest.Version) > 0 && cur.Suffix.Length == 0;
                return plan; // Asset null = nothing to do
            }

            bool full = forceFull || cur == null || eligible.Count < 2 || !cur.SameAs(eligible[1].Version)
                        || latest.Find(flavor, false) == null;
            plan.Full = full;
            plan.Asset = latest.Find(flavor, full);
            plan.Hash = latest.HashOf(plan.Asset.Name);
            // Every release skipped over counts: one FULL among them and the cache is from a dead translation.
            if (cur != null)
            {
                var full1 = eligible.Where(r => r.Version.CompareTo(cur) > 0 && r.CacheImpact() == "FULL")
                                    .OrderBy(r => r.Version).FirstOrDefault();
                if (full1 != null) plan.CacheFullAt = full1.Version.Tag;
            }
            if (forceFull) plan.Why = L("réinstallation complète demandée", "full reinstall requested");
            else if (inst == null) plan.Why = L("première installation (", "first install (") + (flavor == "amd" ? "AMD" : "NVIDIA") + ")";
            else if (cur == null) plan.Why = L("version installée inconnue", "installed version unknown");
            else if (full) plan.Why = cur.Tag + L(" n'est pas la version juste avant ", " is not the release just before ") + latest.Version.Tag + L(" : archive complète", ": full archive");
            else plan.Why = cur.Tag + " -> " + latest.Version.Tag + L(" : archive de mise à jour", ": update archive");
            return plan;
        }

        // Is this install's larp.exe running? A larp.exe whose path cannot be read counts as this one, to stay safe.
        public bool LarpRunning()
        {
            string mine = LongPath(Path.Combine(S.InstallDir, "bin", "larp.exe"));
            foreach (var p in Process.GetProcessesByName("larp"))
            {
                lock (OwnPids) if (OwnPids.Contains(p.Id)) continue; // our own `larp.exe nv-profile`, not the game
                try
                {
                    if (string.Equals(LongPath(p.MainModule.FileName), mine, StringComparison.OrdinalIgnoreCase)) return true;
                }
                catch { return true; }
            }
            return false;
        }

        static readonly HashSet<int> OwnPids = new HashSet<int>();

        // ------------------------------------------------ NVIDIA shader heap
        // LARP needs NVIDIA's shader heap (driver setting 0x001ABC0F) above the driver's 512 MiB, or the game dies with
        // "device removed" (0x887A0005, exit code -2005270523). `larp.exe nv-profile` reads it (no rights needed) and
        // `larp.exe nv-profile --mb 2048` writes a driver profile for larp.exe (Administrator). Builds before v1.3 have
        // no such command: then this returns null, as it does without an NVIDIA driver.
        public class HeapStatus { public int Mb; public bool Set; public string Text; }

        public const int HeapWanted = 2048, HeapEnough = 1024;

        public HeapStatus NvHeap()
        {
            string exe = Path.Combine(S.InstallDir, "bin", "larp.exe");
            if (!File.Exists(exe)) return null;
            string output;
            try
            {
                var psi = new ProcessStartInfo(exe, "nv-profile --lang en")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(exe)
                };
                using (var p = new Process { StartInfo = psi })
                {
                    p.Start();
                    lock (OwnPids) OwnPids.Add(p.Id);
                    try
                    {
                        var err = p.StandardError.ReadToEndAsync();
                        output = p.StandardOutput.ReadToEnd() + "\n" + err.Result;
                        if (!p.WaitForExit(20000)) { try { p.Kill(); } catch { } return null; }
                        if (p.ExitCode != 0) return null;
                    }
                    finally { lock (OwnPids) OwnPids.Remove(p.Id); }
                }
            }
            catch { return null; }
            return ParseHeap(output);
        }

        // v1.3: "larp.exe: in no profile, shader heap not set (the driver's 512 MiB)", or "..., shader heap 2048 MiB (0x80000000)".
        // v1.4 goes on with ", dxcache dir not set (driver default), ...", so only the words right after "shader heap" count.
        public static HeapStatus ParseHeap(string output)
        {
            HeapStatus found = null;
            foreach (var line in output.Split('\n').Select(l => l.Trim()))
                foreach (Match m in Regex.Matches(line, @"shader heap\s+(?:(\d+)\s*MiB|(not set))", RegexOptions.IgnoreCase))
                {
                    bool set = m.Groups[1].Success;
                    int mb = set ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 512;
                    if (found == null || mb < found.Mb) found = new HeapStatus { Mb = mb, Set = set, Text = line };
                }
            return found;
        }

        // Runs `larp.exe nv-profile --mb 2048` elevated: Windows asks for Administrator rights once. False when the
        // user said no to that prompt or the heap is still too small afterwards.
        public bool FixNvHeap()
        {
            string exe = Path.Combine(S.InstallDir, "bin", "larp.exe");
            var psi = new ProcessStartInfo(exe, "nv-profile --mb " + HeapWanted.ToString(CultureInfo.InvariantCulture))
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Path.GetDirectoryName(exe)
            };
            try
            {
                using (var p = Process.Start(psi))
                {
                    lock (OwnPids) OwnPids.Add(p.Id);
                    try { p.WaitForExit(60000); } finally { lock (OwnPids) OwnPids.Remove(p.Id); }
                }
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                if (ex.NativeErrorCode != 1223) throw; // 1223: the user said no to the Administrator prompt
                Log(L("Tas de shaders NVIDIA : droits administrateur refusés, rien n'a été changé.", "NVIDIA shader heap: Administrator rights declined, nothing was changed."));
                return false;
            }
            var st = NvHeap();
            bool ok = st != null && st.Mb >= HeapEnough;
            Log(ok ? L("Tas de shaders NVIDIA réglé à ", "NVIDIA shader heap set to ") + st.Mb + L(" Mio (profil « Larp (shader heap) » du pilote). Les plantages 0x887A0005 qui en venaient sont réglés.", " MiB (driver profile \"Larp (shader heap)\"). The 0x887A0005 crashes it caused are gone.")
                   : L("Tas de shaders NVIDIA : toujours trop petit après la commande (", "NVIDIA shader heap: still too small after the command (") + (st != null ? st.Text : "?") + L("). Lance-la à la main dans un PowerShell administrateur : ", "). Run it by hand from an Administrator PowerShell: ") + "\"" + exe + "\" nv-profile --mb " + HeapWanted);
            return ok;
        }

        // ------------------------------------------------ the last run's crash
        // launch.ps1 writes the game's output to logs\play.log (anew at each start) and does not keep the exit code, but
        // a fatal stop ends with a "larp: ..." line. Each play.log is looked at once (its time is noted in the work
        // folder). Returns the advice to show, or null.
        public string LastCrashAdvice(HeapStatus heap)
        {
            string log = Path.Combine(S.InstallDir, "logs", "play.log");
            if (!File.Exists(log)) return null;
            string stamp = File.GetLastWriteTimeUtc(log).Ticks.ToString(CultureInfo.InvariantCulture);
            string seen = Path.Combine(Work, "play-log-seen.txt");
            try
            {
                if (File.Exists(seen) && File.ReadAllText(seen).Trim() == stamp) return null;
                Directory.CreateDirectory(Work);
                File.WriteAllText(seen, stamp);
            }
            catch { }
            string tail;
            try
            {
                using (var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    fs.Seek(Math.Max(0, fs.Length - 65536), SeekOrigin.Begin);
                    tail = new StreamReader(fs, Encoding.UTF8).ReadToEnd();
                }
            }
            catch { return null; }
            tail = Regex.Replace(tail, @"\x1b\[[0-9;]*m", "");
            var lines = tail.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            string fatal = lines.LastOrDefault(l => l.StartsWith("larp: ", StringComparison.Ordinal)
                                                    && Regex.IsMatch(l, @"fail|error|panic|crash|fault|removed|hung|exception|0x[0-9A-Fa-f]{8}", RegexOptions.IgnoreCase));
            string when = File.GetLastWriteTime(log).ToString(Lang.Fr ? "dd/MM HH:mm" : "MMM d, HH:mm", Lang.Fr ? CultureInfo.GetCultureInfo("fr-FR") : CultureInfo.GetCultureInfo("en-US"));
            var gpu = Regex.Match(fatal ?? "", @"0x887A000([5-7])", RegexOptions.IgnoreCase);
            if (gpu.Success || (fatal != null && fatal.IndexOf("device removed", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                string code = gpu.Success ? "0x887A000" + gpu.Groups[1].Value : "0x887A0005";
                string exitCode = code.EndsWith("5") ? "-2005270523" : code.EndsWith("6") ? "-2005270522" : "-2005270521";
                string s = L("Le jeu a planté le ", "The game crashed on ") + when + L(" : carte graphique « device removed » (", ": graphics card \"device removed\" (") + code + L(", code de sortie ", ", exit code ") + exitCode + ").";
                if (heap != null && heap.Mb < HeapEnough)
                    s += L("\nCause connue : le tas de shaders NVIDIA est à ", "\nKnown cause: the NVIDIA shader heap is at ") + heap.Mb + L(" Mio. Le launcher propose de le passer à ", " MiB. The launcher offers to raise it to ") + HeapWanted + L(" Mio.", " MiB.");
                else
                    s += (heap != null ? L("\nLe tas de shaders NVIDIA est déjà à ", "\nThe NVIDIA shader heap is already at ") + heap.Mb + L(" Mio. ", " MiB. ") : "\n")
                         + L("Autres causes : un profil NVIDIA Profile Inspector fait main qui vise larp.exe (le supprimer), un pilote ou un overclock instable, ou la mémoire vidéo pleine (essaie Series S). Pour un rapport de bug, ajoute LARP_D3D12_DRED = 1 dans launcher.ini : LARP notera la commande fautive.",
                              "Other causes: a hand-made NVIDIA Profile Inspector profile naming larp.exe (delete it), an unstable driver or overclock, or full video memory (try Series S). For a bug report, add LARP_D3D12_DRED = 1 to launcher.ini: LARP then records the failing command.");
                return s;
            }
            if (fatal != null)
                return L("Le jeu s'est arrêté sur une erreur le ", "The game stopped on an error on ") + when + " :\n" + (fatal.Length > 300 ? fatal.Substring(0, 300) + "…" : fatal)
                       + L("\nDétails : logs\\play.log dans le dossier LARP (à joindre à un rapport de bug sur le dépôt LARP).", "\nDetails: logs\\play.log in the LARP folder (attach it to a bug report on the LARP repository).");
            return null;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint size);

        // C:\Users\SKY_PH~1\... and C:\Users\Sky_Ph3nix\... name the same file: compare the expanded form.
        static string LongPath(string path)
        {
            string full = Path.GetFullPath(path);
            var sb = new StringBuilder(1024);
            uint n = GetLongPathName(full, sb, (uint)sb.Capacity);
            return n > 0 && n < sb.Capacity ? sb.ToString() : full;
        }

        // Returns false when the update was called off (a modified larp.exe the user wants to keep).
        public bool Apply(Plan plan)
        {
            if (LarpRunning()) throw new Exception(L("larp.exe est en cours d'exécution : ferme le jeu avant de mettre à jour.", "larp.exe is running: close the game before updating."));
            Directory.CreateDirectory(Work);
            var before = ReadInstalled();
            string modified = ModifiedLarpExe();
            if (modified != null)
            {
                Log(L("bin\\larp.exe a été modifié depuis son installation (patch, traduction… ?). La mise à jour le remplace par celui de LARP : il faudra réappliquer ta modification.",
                      "bin\\larp.exe was changed since it was installed (a patch, a translation...?). The update replaces it with LARP's own: you will have to apply your change again."));
                if (!ConfirmReplaceModified())
                {
                    Log(L("Mise à jour annulée : ton larp.exe modifié est gardé.", "Update called off: your modified larp.exe is kept."));
                    return false;
                }
            }
            string zip = Path.Combine(Work, plan.Asset.Name);
            string staging = Path.Combine(Work, "staging");
            string backup = Path.Combine(Work, "backup");

            // 1. download
            Log(L("Téléchargement de ", "Downloading ") + plan.Asset.Name + " (" + (plan.Asset.Size / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + L(" Mo)", " MB)"));
            Download(plan.Asset.Url, zip, plan.Asset.Size);
            long got = new FileInfo(zip).Length;
            if (plan.Asset.Size > 0 && got != plan.Asset.Size)
                throw new Exception(L("taille reçue ", "received size ") + got + L(" au lieu de ", " instead of ") + plan.Asset.Size + L(" : téléchargement incomplet", ": incomplete download"));

            // 2. verify
            Progress(-1, L("Vérification SHA-256", "Checking SHA-256"));
            if (plan.Hash == null) plan.Hash = HashFromSumsFile(plan.Release, plan.Asset.Name);
            string sha = Sha256(zip);
            if (plan.Hash != null)
            {
                if (sha != plan.Hash) { File.Delete(zip); throw new Exception(L("SHA-256 différent de celui des notes de version :\n attendu ", "SHA-256 differs from the release notes:\n expected ") + plan.Hash + L("\n reçu    ", "\n got      ") + sha); }
                Log(L("SHA-256 conforme aux notes de version.", "SHA-256 matches the release notes."));
            }
            else if (S.RequireHash) throw new Exception(L("pas de SHA-256 pour ", "no SHA-256 for ") + plan.Asset.Name + L(" dans les notes de version (require_hash = 1)", " in the release notes (require_hash = 1)"));
            else Log(L("Attention : pas de SHA-256 dans les notes pour ce fichier, vérification sautée. Reçu ", "Warning: no SHA-256 for this file in the release notes, check skipped. Got ") + sha);

            // 3. extract to staging, mapping the folder that holds bin/larp.exe onto the install
            Progress(-1, L("Extraction", "Extracting"));
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);
            var files = Extract(zip, staging);
            if (!File.Exists(Path.Combine(staging, "bin", "larp.exe"))) throw new Exception(L("l'archive ne contient pas bin\\larp.exe", "the archive has no bin\\larp.exe"));

            // 4. zip the saves, back up what will be replaced, then copy over
            if (before != null)
            {
                Progress(-1, L("Sauvegarde de data\\", "Backing up data\\"));
                try
                {
                    string saves = BackupSaves(before.Version != null ? before.Version.Tag : "unknown");
                    if (saves != null) Log(L("Saves et réglages sauvegardés : ", "Saves and settings backed up: ") + saves);
                }
                catch (Exception ex) { Log(L("Attention : sauvegarde de data\\ impossible (", "Warning: could not back up data\\ (") + ex.Message + L("). Les mises à jour ne touchent pas data\\ ; on continue.", "). Updates never touch data\\; going on.")); }
            }
            Progress(-1, L("Installation", "Installing"));
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            Directory.CreateDirectory(backup);
            string inst = Path.GetFullPath(S.InstallDir);
            Directory.CreateDirectory(inst);
            // Revert update puts the previous larp.exe back: keep what the launcher knew of it for that moment.
            string backupRecord = Path.Combine(Work, "backup-larp-exe.sha256");
            if (File.Exists(ExeRecord)) File.Copy(ExeRecord, backupRecord, true); else if (File.Exists(backupRecord)) File.Delete(backupRecord);
            if (modified != null)
                try { File.Copy(Path.Combine(inst, "bin", "larp.exe"), Path.Combine(Work, "larp-modified.exe"), true); } catch { }

            // bin\shader-replace is shipped whole by every zip: replace the folder so that no override from an
            // older version stays behind.
            string sr = Path.Combine(inst, "bin", "shader-replace");
            bool srShipped = Directory.Exists(Path.Combine(staging, "bin", "shader-replace"));
            var done = new List<string>();
            bool srMoved = false;
            try
            {
                if (srShipped && Directory.Exists(sr))
                {
                    Directory.CreateDirectory(Path.Combine(backup, "bin"));
                    Directory.Move(sr, Path.Combine(backup, "bin", "shader-replace"));
                    srMoved = true;
                }
                foreach (var rel in files)
                {
                    string dst = Path.Combine(inst, rel);
                    if (File.Exists(dst) && !rel.StartsWith("bin\\shader-replace\\", StringComparison.OrdinalIgnoreCase))
                    {
                        string b = Path.Combine(backup, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(b));
                        File.Copy(dst, b, true);
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(dst));
                    File.Copy(Path.Combine(staging, rel), dst, true);
                    done.Add(rel);
                }
            }
            catch (Exception ex)
            {
                Log(L("Échec pendant la copie (", "Copy failed (") + ex.Message + L("), restauration de l'ancienne version...", "), restoring the previous version..."));
                Rollback(inst, backup, done, srMoved);
                throw;
            }

            if (plan.CacheFullAt != null && ShaderCacheSize() > 0)
            {
                if (S.AutoClearCache)
                {
                    Log(L("Les notes de ", "The release notes of ") + plan.CacheFullAt + L(" disent « Shader Cache Impact: FULL » : l'ancien cache de shaders ne sert plus.", " say \"Shader Cache Impact: FULL\": the old shader cache can no longer be used."));
                    ClearShaderCache();
                }
                else Log(L("Les notes de ", "The release notes of ") + plan.CacheFullAt + L(" disent que l'ancien cache de shaders ne sert plus ; tu peux le vider (", " say the old shader cache can no longer be used; you can clear it (") + Gb(ShaderCacheSize()) + ").");
            }

            File.WriteAllText(Path.Combine(Work, "installed.txt"),
                plan.Release.Version.Tag + "\r\n" + plan.Asset.Name + "\r\n" + sha + "\r\n" + DateTime.Now.ToString("s") + "\r\n");
            RecordLarpExe();
            if (modified != null) Log(L("Ton larp.exe modifié est gardé dans ", "Your modified larp.exe is kept in ") + Path.Combine(Work, "larp-modified.exe") + ".");
            try { Directory.Delete(staging, true); File.Delete(zip); } catch { }
            bool backedUp = Directory.EnumerateFileSystemEntries(backup).Any();
            if (!backedUp) Directory.Delete(backup, true);
            try { ApplyGameEnv(); } catch (Exception ex) { Log("launch.ps1: " + ex.Message); }
            Log(L("Installé : ", "Installed: ") + plan.Release.Version.Tag + " (" + files.Count + L(" fichiers).", " files).")
                + (backedUp ? L(" Sauvegarde de l'ancienne version dans ", " Backup of the previous version in ") + backup : ""));
            return true;
        }

        void Rollback(string inst, string backup, List<string> done, bool srMoved)
        {
            foreach (var rel in done)
            {
                string b = Path.Combine(backup, rel), dst = Path.Combine(inst, rel);
                try { if (File.Exists(b)) File.Copy(b, dst, true); else if (!rel.StartsWith("bin\\shader-replace\\", StringComparison.OrdinalIgnoreCase)) File.Delete(dst); } catch { }
            }
            if (srMoved)
            {
                string sr = Path.Combine(inst, "bin", "shader-replace");
                try { if (Directory.Exists(sr)) Directory.Delete(sr, true); Directory.Move(Path.Combine(backup, "bin", "shader-replace"), sr); } catch { }
            }
        }

        // cache\shaders (translations) and cache\pipelines (D3D12 PSO blobs) depend on the LARP version; cache\dstorage
        // (decompressed game data) and cache\images (translated game modules) do not, and are never cleared here.
        static readonly string[] ShaderCacheParts = { "shaders", "pipelines" };

        public long ShaderCacheSize()
        {
            long n = 0;
            foreach (var part in ShaderCacheParts)
            {
                string d = Path.Combine(S.InstallDir, "cache", part);
                if (!Directory.Exists(d)) continue;
                try { foreach (var f in new DirectoryInfo(d).EnumerateFiles("*", SearchOption.AllDirectories)) n += f.Length; } catch { }
            }
            return n;
        }

        public static string Gb(long bytes)
        {
            return bytes >= 1L << 30 ? (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + L(" Go", " GB")
                                     : (bytes / 1048576.0).ToString("0", CultureInfo.InvariantCulture) + L(" Mo", " MB");
        }

        // Moves the folders aside first (instant, and LARP then starts on an empty cache even if the delete is cut
        // short), then deletes them; a leftover is deleted at the next start (PurgeTrash).
        public void ClearShaderCache()
        {
            if (LarpRunning()) throw new Exception(L("larp.exe est en cours d'exécution : ferme le jeu avant de vider le cache.", "larp.exe is running: close the game before clearing the cache."));
            long size = ShaderCacheSize();
            string trash = Path.Combine(Work, "trash-" + DateTime.Now.Ticks);
            Directory.CreateDirectory(trash);
            foreach (var part in ShaderCacheParts)
            {
                string d = Path.Combine(S.InstallDir, "cache", part);
                if (Directory.Exists(d)) Directory.Move(d, Path.Combine(trash, part));
            }
            Progress(-1, L("Suppression de l'ancien cache (", "Deleting the old cache (") + Gb(size) + ")…");
            PurgeTrash();
            Log(L("Cache de shaders vidé : ", "Shader cache cleared: ") + Gb(size) + L(" libérés (cache\\shaders et cache\\pipelines). Le prochain lancement recompile.", " freed (cache\\shaders and cache\\pipelines). The next launch recompiles."));
        }

        // LARP names each folder of D3D12 pipeline blobs after the graphics driver that compiled them:
        // cache\pipelines\blobs-windows-v1-<hash>-<driver version, 4 hex digits per part>-<mode>, e.g. driver
        // 32.0.16.2147 -> ...-0020000000100863-plain. A driver update makes LARP start a new folder and recompile every
        // pipeline; the old folder (GBs) is never read again.
        static readonly Regex BlobDir = new Regex(@"^blobs-.+-([0-9a-f]{16})-[a-z0-9]+$", RegexOptions.IgnoreCase);

        static string DriverKey(string version)
        {
            var parts = (version ?? "").Trim().Split('.');
            if (parts.Length != 4) return null;
            var sb = new StringBuilder();
            foreach (var p in parts)
            {
                ushort n;
                if (!ushort.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out n)) return null;
                sb.Append(n.ToString("x4"));
            }
            return sb.ToString();
        }

        static string KeyVersion(string key)
        {
            return string.Join(".", Enumerable.Range(0, 4).Select(i => Convert.ToInt32(key.Substring(i * 4, 4), 16).ToString(CultureInfo.InvariantCulture)).ToArray());
        }

        static HashSet<string> DriverKeys()
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var q = new System.Management.ManagementObjectSearcher("SELECT DriverVersion FROM Win32_VideoController"))
                    foreach (System.Management.ManagementObject o in q.Get())
                    {
                        string k = DriverKey(Convert.ToString(o["DriverVersion"]));
                        if (k != null) keys.Add(k);
                    }
            }
            catch { }
            return keys;
        }

        // Deletes the pipeline folders of drivers that are no longer installed. Only once a folder for an installed
        // driver exists: that proves the naming above still holds, so the cache in use can never be taken for an old
        // one. Right after a driver update, the old folder therefore stays until the game has run once on the new one.
        public void CleanStalePipelines()
        {
            string dir = Path.Combine(S.InstallDir, "cache", "pipelines");
            if (!Directory.Exists(dir) || LarpRunning()) return;
            var keys = DriverKeys();
            if (keys.Count == 0) return;
            var blobs = new DirectoryInfo(dir).GetDirectories("blobs-*").Select(d => new { Dir = d, M = BlobDir.Match(d.Name) }).Where(x => x.M.Success).ToList();
            if (blobs.Count == 0) return;
            var current = blobs.Where(x => keys.Contains(x.M.Groups[1].Value)).ToList();
            var stale = blobs.Where(x => !keys.Contains(x.M.Groups[1].Value)).ToList();
            if (current.Count == 0)
            {
                Log(L("Le pilote graphique a changé (", "The graphics driver changed (") + string.Join(", ", stale.Select(x => KeyVersion(x.M.Groups[1].Value)).Distinct().ToArray())
                    + " -> " + string.Join(", ", keys.Select(KeyVersion).ToArray()) + L(") : le prochain lancement recompile toutes les pipelines (long). L'ancien cache sera supprimé ensuite.",
                    "): the next launch recompiles every pipeline (slow). The old cache is deleted afterwards."));
                return;
            }
            if (stale.Count == 0) return;
            long size = 0;
            foreach (var x in stale)
                try { foreach (var f in x.Dir.EnumerateFiles("*", SearchOption.AllDirectories)) size += f.Length; } catch { }
            string trash = Path.Combine(Work, "trash-" + DateTime.Now.Ticks);
            Directory.CreateDirectory(trash);
            foreach (var x in stale) Directory.Move(x.Dir.FullName, Path.Combine(trash, x.Dir.Name));
            Progress(-1, L("Suppression du cache de l'ancien pilote (", "Deleting the old driver's cache (") + Gb(size) + ")…");
            PurgeTrash();
            Log(L("Cache de pipelines d'un ancien pilote graphique supprimé (", "Pipeline cache of an old graphics driver deleted (")
                + string.Join(", ", stale.Select(x => KeyVersion(x.M.Groups[1].Value)).Distinct().ToArray()) + ", " + Gb(size)
                + L(") : ce pilote n'est plus installé, LARP ne s'en servait plus.", "): that driver is no longer installed, LARP could not use it anymore."));
        }

        public void PurgeTrash()
        {
            if (!Directory.Exists(Work)) return;
            foreach (var t in Directory.GetDirectories(Work, "trash-*"))
                try { Directory.Delete(t, true); } catch { }
        }

        // Restores the backup of the last update (undo).
        public void Restore()
        {
            if (LarpRunning()) throw new Exception(L("larp.exe est en cours d'exécution : ferme le jeu d'abord.", "larp.exe is running: close the game first."));
            string backup = Path.Combine(Work, "backup");
            if (!Directory.Exists(backup) || !Directory.EnumerateFileSystemEntries(backup).Any()) throw new Exception(L("aucune sauvegarde à restaurer", "no backup to restore"));
            string inst = Path.GetFullPath(S.InstallDir);
            string bsr = Path.Combine(backup, "bin", "shader-replace");
            if (Directory.Exists(bsr))
            {
                string sr = Path.Combine(inst, "bin", "shader-replace");
                if (Directory.Exists(sr)) Directory.Delete(sr, true);
                Directory.Move(bsr, sr);
            }
            foreach (var f in Directory.GetFiles(backup, "*", SearchOption.AllDirectories))
            {
                string rel = f.Substring(backup.Length + 1);
                string dst = Path.Combine(inst, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                File.Copy(f, dst, true);
            }
            Directory.Delete(backup, true);
            string backupRecord = Path.Combine(Work, "backup-larp-exe.sha256");
            if (File.Exists(backupRecord)) File.Copy(backupRecord, ExeRecord, true); else if (File.Exists(ExeRecord)) File.Delete(ExeRecord);
            Log(L("Ancienne version restaurée.", "Previous version restored."));
        }

        List<string> Extract(string zip, string staging)
        {
            var files = new List<string>();
            string stagingFull = Path.GetFullPath(staging).TrimEnd('\\') + "\\";
            using (var z = ZipFile.OpenRead(zip))
            {
                // Prefix = path of the folder holding bin/larp.exe ("Larp/" today, "" if a zip ever has none).
                var exe = z.Entries.Select(e => e.FullName.Replace('\\', '/'))
                           .Where(x => x.EndsWith("bin/larp.exe", StringComparison.OrdinalIgnoreCase))
                           .OrderBy(x => x.Length).FirstOrDefault();
                if (exe == null) throw new Exception(L("l'archive ne contient pas bin/larp.exe", "the archive has no bin/larp.exe"));
                string prefix = exe.Substring(0, exe.Length - "bin/larp.exe".Length);
                Log(L("Racine de l'archive : ", "Archive root: ") + (prefix.Length == 0 ? L("(aucune)", "(none)") : prefix) + "  -> " + S.InstallDir);

                int i = 0, n = z.Entries.Count;
                foreach (var e in z.Entries)
                {
                    i++;
                    string name = e.FullName.Replace('\\', '/');
                    if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue; // INSTALL-UPDATE.txt etc.
                    string rel = name.Substring(prefix.Length);
                    if (rel.Length == 0 || rel.EndsWith("/")) continue;
                    if (NeverTouch.Any(p => rel.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
                    if (KeepIfPresent.Any(k => string.Equals(rel, k, StringComparison.OrdinalIgnoreCase))
                        && File.Exists(Path.Combine(S.InstallDir, rel))) continue;
                    string relWin = rel.Replace('/', '\\');
                    string dst = Path.GetFullPath(Path.Combine(staging, relWin));
                    if (!dst.StartsWith(stagingFull, StringComparison.OrdinalIgnoreCase)) throw new Exception(L("chemin dangereux dans l'archive : ", "unsafe path in the archive: ") + name);
                    Directory.CreateDirectory(Path.GetDirectoryName(dst));
                    e.ExtractToFile(dst, true);
                    files.Add(relWin);
                    if (i % 20 == 0) Progress(i * 100 / n, L("Extraction ", "Extracting ") + i + "/" + n);
                }
            }
            return files;
        }

        void Download(string url, string dst, long expected)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "LarpLauncher/" + Program.Version;
            req.AllowAutoRedirect = true;
            req.Timeout = 30000; req.ReadWriteTimeout = 60000;
            string part = dst + ".part";
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var src = resp.GetResponseStream())
            using (var fs = File.Create(part))
            {
                long total = resp.ContentLength > 0 ? resp.ContentLength : expected, got = 0;
                var buf = new byte[1 << 16];
                var sw = Stopwatch.StartNew();
                long lastTick = 0;
                int r;
                while ((r = src.Read(buf, 0, buf.Length)) > 0)
                {
                    fs.Write(buf, 0, r);
                    got += r;
                    if (sw.ElapsedMilliseconds - lastTick > 150 || got == total)
                    {
                        lastTick = sw.ElapsedMilliseconds;
                        double mbs = got / 1048576.0 / Math.Max(0.001, sw.Elapsed.TotalSeconds);
                        Progress(total > 0 ? (int)(got * 100 / total) : -1,
                            string.Format(CultureInfo.InvariantCulture, L("Téléchargement {0:0.0} / {1:0.0} Mo  ({2:0.0} Mo/s)", "Downloading {0:0.0} / {1:0.0} MB  ({2:0.0} MB/s)"), got / 1048576.0, total / 1048576.0, mbs));
                    }
                }
            }
            if (File.Exists(dst)) File.Delete(dst);
            File.Move(part, dst);
        }

        static string Sha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
        }
    }

    // ---------------------------------------------------------------- window
    class MainForm : Form
    {
        readonly Settings S;
        readonly Updater U;
        readonly string logFile;

        Label lblInstalled, lblLatest, lblStatus;
        LinkLabel lnkSelf;
        Updater.SelfRelease selfRelease;
        ProgressBar bar;
        Button btnX, btnS, btnCheck, btnFull, btnConfigure, btnFolder, btnRestore, btnNotes, btnCache;
        CheckBox chkAuto, chkClose, chkCache;
        ComboBox cmbThreads;

        // What is left of LARP's default (AutoThreads) for the queue once LARP's own reserve is taken (Settings.WorkersAtOnce).
        int AutoAtOnce()
        {
            var inst = U.ReadInstalled();
            return Settings.WorkersAtOnce(AutoThreads(), inst != null ? inst.Version : null);
        }

        // LARP's default (docs/environment-variables.md, LARP_PRELOAD_THREADS): 75% of logical processors (2-24),
        // capped by installed memory: 4 up to 16 GB, 6 up to 24 GB, 12 up to 32 GB, 16 up to 64 GB, 24 above.
        static int AutoThreads()
        {
            int cpu = Math.Max(2, Math.Min(24, Environment.ProcessorCount * 3 / 4));
            double gb = 16;
            try
            {
                using (var q = new System.Management.ManagementObjectSearcher("SELECT TotalPhysicalMemory FROM Win32_ComputerSystem"))
                    foreach (System.Management.ManagementObject o in q.Get()) gb = Convert.ToDouble(o["TotalPhysicalMemory"]) / (1L << 30);
            }
            catch { }
            int cap = gb <= 16.5 ? 4 : gb <= 24.5 ? 6 : gb <= 32.5 ? 12 : gb <= 64.5 ? 16 : 24;
            return Math.Min(cpu, cap);
        }
        TextBox txtLog;
        Release lastLatest;
        bool busy;

        static readonly Color Bg = Color.FromArgb(24, 24, 28), Panel2 = Color.FromArgb(36, 36, 42),
            Fg = Color.FromArgb(232, 232, 236), Dim = Color.FromArgb(150, 150, 160), Accent = Color.FromArgb(222, 70, 140);

        static string L(string fr, string en) { return Lang.T(fr, en); }

        public MainForm(Settings s, string logPath)
        {
            S = s; logFile = logPath;
            U = new Updater(s);
            U.Log = msg => Ui(() => AddLog(msg));
            U.Progress = (p, t) => Ui(() => SetProgress(p, t));
            U.ConfirmReplaceModified = () =>
            {
                bool yes = false;
                Invoke((Action)(() => yes = MessageBox.Show(this,
                    L("bin\\larp.exe a été modifié depuis son installation (un patch, une traduction… ?).\n\nLa mise à jour le remplace par le larp.exe officiel : ta modification sera perdue et il faudra la réappliquer. Une copie de ton larp.exe modifié est gardée.\n\nOui : mettre à jour quand même\nNon : garder ma version modifiée pour l'instant",
                      "bin\\larp.exe was changed since it was installed (a patch, a translation...?).\n\nThe update replaces it with the official larp.exe: your change is lost and you will have to apply it again. A copy of your modified larp.exe is kept.\n\nYes: update anyway\nNo: keep my modified version for now"),
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes));
                return yes;
            };

            Text = "LARP Launcher " + Program.Version;
            ClientSize = new Size(560, 504);
            FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Bg; ForeColor = Fg; Font = new Font("Segoe UI", 9.5f);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var title = new Label { Text = "LARP", Font = new Font("Segoe UI Semibold", 22f), ForeColor = Accent, AutoSize = true, Location = new Point(18, 10) };
            // Credit the source: LARP is gamingwithhomie's Community Enhanced Fork; the zips come from GTA HUB's mirror of it.
            var sub = new LinkLabel
            {
                Text = L("Fork communautaire par gamingwithhomie", "Community fork by gamingwithhomie"), AutoSize = true, Location = new Point(22, 52),
                ForeColor = Dim, BackColor = Bg, LinkColor = Fg, ActiveLinkColor = Accent, VisitedLinkColor = Fg, LinkBehavior = LinkBehavior.HoverUnderline
            };
            sub.Links.Clear();
            sub.Links.Add(sub.Text.IndexOf("gamingwithhomie", StringComparison.Ordinal), "gamingwithhomie".Length, "https://git.larpcity.xyz/larpcity/larp");
            sub.LinkClicked += (o, e) => { try { Process.Start((string)e.Link.LinkData); } catch { } };
            var subTip = new ToolTip();
            subTip.SetToolTip(sub, L("LARP est le fork communautaire de gamingwithhomie (git.larpcity.xyz/larpcity/larp).\nLes releases sont téléchargées depuis ce site, ou depuis le miroir GTA HUB\n(git.gtahub.st/github/gamingwithhomie--larp) s'il ne répond pas.",
                                     "LARP is gamingwithhomie's Community Enhanced Fork (git.larpcity.xyz/larpcity/larp).\nReleases are downloaded from that site, or from the GTA HUB mirror\n(git.gtahub.st/github/gamingwithhomie--larp) when it does not answer."));
            lblInstalled = new Label { AutoSize = true, Location = new Point(300, 18) };
            lblLatest = new Label { AutoSize = true, Location = new Point(300, 40), ForeColor = Dim };
            lnkSelf = new LinkLabel
            {
                AutoSize = true, Location = new Point(300, 61), Visible = false, BackColor = Bg,
                LinkColor = Accent, ActiveLinkColor = Fg, VisitedLinkColor = Accent, LinkBehavior = LinkBehavior.HoverUnderline
            };
            lnkSelf.LinkClicked += (o, e) => InstallSelf();
            Controls.AddRange(new Control[] { title, sub, lblInstalled, lblLatest, lnkSelf });

            btnX = Big(L("Jouer  ·  Series X", "Play  ·  Series X"), new Point(18, 84), 256);
            btnS = Big(L("Jouer  ·  Series S", "Play  ·  Series S"), new Point(286, 84), 256);
            btnX.Click += (o, e) => Play(false);
            btnS.Click += (o, e) => Play(true);

            bar = new ProgressBar { Location = new Point(18, 148), Size = new Size(524, 10), Style = ProgressBarStyle.Continuous };
            lblStatus = new Label { Location = new Point(18, 162), Size = new Size(524, 20), ForeColor = Dim };
            Controls.AddRange(new Control[] { bar, lblStatus });

            btnCheck = Small(L("Vérifier les mises à jour", "Check for updates"), new Point(18, 188), 170);
            btnFull = Small(L("Réinstaller (FULL)", "Reinstall (FULL)"), new Point(196, 188), 130);
            btnRestore = Small(L("Revenir en arrière", "Revert update"), new Point(334, 188), 130);
            btnNotes = Small("Notes", new Point(472, 188), 70);
            btnConfigure = Small(L("Dossier du jeu…", "Game folder…"), new Point(18, 224), 170);
            btnFolder = Small(L("Ouvrir le dossier LARP", "Open LARP folder"), new Point(196, 224), 170);
            btnCache = Small(L("Vider le cache shaders", "Clear shader cache"), new Point(374, 224), 168);
            btnCache.Click += (o, e) => AskClearCache();
            btnCheck.Click += (o, e) => CheckAndUpdate(false, true);
            btnFull.Click += (o, e) =>
            {
                if (MessageBox.Show(this, L("Retélécharger l'archive complète (~130 Mo) et la réinstaller par-dessus ?\nTes réglages, ton cache et tes sauvegardes sont conservés.", "Download the full archive again (~130 MB) and reinstall it over your files?\nYour settings, cache and saves are kept."), Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
                    CheckAndUpdate(true, true);
            };
            btnRestore.Click += (o, e) =>
            {
                if (MessageBox.Show(this, L("Remettre les fichiers d'avant la dernière mise à jour ?", "Put back the files from before the last update?"), Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
                    Run(() => U.Restore(), RefreshInstalled);
            };
            btnNotes.Click += (o, e) => { if (lastLatest != null && lastLatest.HtmlUrl != null) Process.Start(lastLatest.HtmlUrl); };
            btnConfigure.Click += (o, e) => PickGameDir();
            btnFolder.Click += (o, e) => { if (Directory.Exists(S.InstallDir)) Process.Start("explorer.exe", "\"" + S.InstallDir + "\""); };

            chkAuto = Check(L("MàJ auto à l'ouverture", "Auto-update on start"), new Point(18, 262), S.AutoUpdate);
            chkClose = Check(L("Fermer en lançant le jeu", "Close on launch"), new Point(190, 262), S.CloseOnPlay);
            chkCache = Check(L("Vider le cache périmé", "Clear stale cache"), new Point(374, 262), S.AutoClearCache);
            chkAuto.CheckedChanged += (o, e) => { S.AutoUpdate = chkAuto.Checked; S.Save(); };
            chkClose.CheckedChanged += (o, e) => { S.CloseOnPlay = chkClose.Checked; S.Save(); };
            chkCache.CheckedChanged += (o, e) => { S.AutoClearCache = chkCache.Checked; S.Save(); };
            var tip = new ToolTip();
            tip.SetToolTip(chkCache, L("Après une mise à jour que les notes de version marquent « Shader Cache Impact: FULL »,\nsupprime cache\\shaders et cache\\pipelines, qui ne servent plus (plusieurs Go).\nSupprime aussi les pipelines compilées pour un pilote graphique qui n'est plus installé.\ncache\\dstorage et cache\\images sont gardés.", "After an update that the release notes mark \"Shader Cache Impact: FULL\",\ndeletes cache\\shaders and cache\\pipelines, which can no longer be used (several GB).\nAlso deletes the pipelines compiled for a graphics driver that is no longer installed.\ncache\\dstorage and cache\\images are kept."));
            tip.SetToolTip(btnCache, L("Supprime cache\\shaders et cache\\pipelines. Le prochain lancement recompile les shaders.\nTes sauvegardes (data\\) et cache\\dstorage ne sont pas touchés.", "Deletes cache\\shaders and cache\\pipelines. The next launch recompiles the shaders.\nYour saves (data\\) and cache\\dstorage are not touched."));

            var lblThreads = new Label { Text = L("Compilation des shaders :", "Shader compiling:"), AutoSize = true, Location = new Point(18, 297), ForeColor = Dim };
            Controls.Add(lblThreads);
            cmbThreads = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(lblThreads.Right + 8, 293), Width = 110, FlatStyle = FlatStyle.Flat, BackColor = Panel2, ForeColor = Fg };
            cmbThreads.Items.Add("Auto (" + AutoAtOnce() + ")");
            foreach (var n in new[] { 2, 4, 6, 8, 10, 12, 16 }) cmbThreads.Items.Add(n.ToString(CultureInfo.InvariantCulture));
            int cur;
            int idx = int.TryParse(S.CompileThreads, out cur) ? cmbThreads.Items.IndexOf(cur.ToString(CultureInfo.InvariantCulture)) : 0;
            if (idx < 0) { cmbThreads.Items.Add(cur.ToString(CultureInfo.InvariantCulture)); idx = cmbThreads.Items.Count - 1; }
            cmbThreads.SelectedIndex = idx;
            cmbThreads.SelectedIndexChanged += (o, e) =>
            {
                S.CompileThreads = cmbThreads.SelectedIndex == 0 ? "auto" : (string)cmbThreads.SelectedItem;
                S.Save();
                try { U.ApplyGameEnv(); } catch (Exception ex) { AddLog("launch.ps1: " + ex.Message); }
                AddLog(L("Threads de compilation : ", "Compile threads: ") + (S.CompileThreads == "auto" ? AutoAtOnce() + " (auto)" : S.CompileThreads)
                       + L(" — pris en compte au prochain lancement du jeu.", " — used from the next game launch."));
            };
            Controls.Add(cmbThreads);
            var lblRam = new Label { Text = L("threads  ·  ≈ +0,5 Go de RAM chacun", "threads  ·  ≈ +0.5 GB RAM each"), AutoSize = true, Location = new Point(cmbThreads.Right + 10, 297), ForeColor = Dim };
            Controls.Add(lblRam);
            tip.SetToolTip(cmbThreads, L("Nombre de shaders compilés en même temps (LARP_PRELOAD_THREADS).\nAuto : choix de LARP, limité par la RAM (4 jusqu'à 16 Go, 6 jusqu'à 24 Go, 12 jusqu'à 32 Go).\nDepuis LARP 1.4, 2 threads sont réservés à ce que le jeu attend : Auto en compile donc 2 de moins,\net pour un nombre choisi ici le launcher en demande 2 de plus à LARP.\nPlus de threads = compilation plus rapide, mais chaque thread prend ~0,5 Go de RAM en plus.",
                                         "How many shaders compile at once (LARP_PRELOAD_THREADS).\nAuto: LARP's choice, capped by RAM (4 up to 16 GB, 6 up to 24 GB, 12 up to 32 GB).\nSince LARP 1.4, 2 threads are kept for what the game waits for: Auto compiles 2 fewer,\nand for a number chosen here the launcher asks LARP for 2 more.\nMore threads = faster compiling, but each thread takes ~0.5 GB more RAM."));

            txtLog = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Location = new Point(18, 326), Size = new Size(524, 160),
                BackColor = Panel2, ForeColor = Fg, BorderStyle = BorderStyle.None, Font = new Font("Consolas", 9f)
            };
            Controls.Add(txtLog);

            Shown += (o, e) =>
            {
                RefreshInstalled();
                Task.Run(() => { U.PurgeTrash(); Updater.CleanupSelf(); });
                if (S.SelfUpdate) CheckSelf();
                if (U.ReadInstalled() == null) { FirstInstall(); return; }
                CheckAndUpdate(false, S.AutoUpdate, HealthChecks);
            };
        }

        // In the background, next to the LARP check: a newer launcher shows a link under the versions.
        void CheckSelf()
        {
            Task.Run(() => U.CheckSelf()).ContinueWith(t => Ui(() =>
            {
                if (t.Exception != null) { AddLog(L("Mise à jour du launcher : vérification impossible (", "Launcher update: could not check (") + t.Exception.GetBaseException().Message + ")"); return; }
                selfRelease = t.Result;
                if (selfRelease == null) return;
                string v = selfRelease.Release.Version.Tag;
                lnkSelf.Text = L("Launcher " + v + " disponible : installer", "Launcher " + v + " available: install");
                lnkSelf.Visible = true;
                AddLog(L("Nouvelle version du launcher : ", "New launcher version: ") + v + L(" (tu as ", " (you have ") + Program.Version + L("). Clique sur le lien en haut pour l'installer.", "). Click the link at the top to install it."));
            }));
        }

        void InstallSelf()
        {
            if (busy || selfRelease == null) return;
            var su = selfRelease;
            if (MessageBox.Show(this, L("Installer le launcher ", "Install launcher ") + su.Release.Version.Tag + L(" ?\n\nIl est téléchargé, vérifié (SHA-256 des notes de version), puis le launcher redémarre.\nTes réglages (launcher.ini) sont gardés.",
                                                                      "?\n\nIt is downloaded, checked (SHA-256 from the release notes), then the launcher restarts.\nYour settings (launcher.ini) are kept."),
                    Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            string exe = null;
            Run(() => { exe = U.InstallSelf(su); }, () =>
            {
                if (exe == null) return;
                try { Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe) }); Close(); }
                catch (Exception ex) { AddLog(L("Redémarre le launcher à la main (", "Restart the launcher by hand (") + ex.Message + ")."); }
            });
        }

        // Nothing at install_dir: offer to install there or in a folder of the user's choice.
        void FirstInstall()
        {
            var r = MessageBox.Show(this,
                L("LARP n'est pas encore installé.\n\nL'installer dans :\n", "LARP is not installed yet.\n\nInstall it in:\n") + S.InstallDir + L(" ?\n\n", "?\n\n") +
                L("Oui : installer ici (~130 Mo)\nNon : choisir un autre dossier (ou un LARP déjà installé)\nAnnuler : ne rien faire", "Yes: install here (~130 MB)\nNo: choose another folder (or an existing LARP install)\nCancel: do nothing"),
                Text, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (r == DialogResult.Cancel) { lblStatus.Text = L("LARP n'est pas installé : clique sur « Installer LARP ».", "LARP is not installed: click \"Install LARP\"."); return; }
            if (r == DialogResult.No)
            {
                using (var fb = new FolderBrowserDialog { Description = L("Dossier où installer LARP, ou dossier d'un LARP existant (celui qui contient bin\\larp.exe)", "Folder to install LARP in, or the folder of an existing LARP (the one holding bin\\larp.exe)"), ShowNewFolderButton = true })
                {
                    if (fb.ShowDialog(this) != DialogResult.OK) return;
                    string dir = fb.SelectedPath;
                    // An existing install is used as is; any other folder gets a Larp\ subfolder, as the zip has.
                    S.InstallDir = File.Exists(Path.Combine(dir, "bin", "larp.exe")) ? dir : Path.Combine(dir, "Larp");
                    S.Save();
                    AddLog(L("Dossier d'installation : ", "Install folder: ") + S.InstallDir);
                    RefreshInstalled();
                }
            }
            CheckAndUpdate(false, true);
        }

        void AskClearCache()
        {
            if (busy) return;
            SetBusy(true);
            lblStatus.Text = L("Calcul de la taille du cache…", "Measuring the cache…"); bar.Style = ProgressBarStyle.Marquee;
            Task.Run(() => U.ShaderCacheSize()).ContinueWith(t => Ui(() =>
            {
                SetBusy(false);
                lblStatus.Text = "";
                long size = t.Exception == null ? t.Result : 0;
                if (size == 0) { AddLog(L("Le cache de shaders est déjà vide.", "The shader cache is already empty.")); return; }
                if (MessageBox.Show(this,
                        L("Supprimer le cache de shaders (", "Delete the shader cache (") + Updater.Gb(size) + L(") ?\n\n", ")?\n\n") +
                        L("cache\\shaders et cache\\pipelines seront supprimés ; le prochain lancement recompile les shaders (long).\n", "cache\\shaders and cache\\pipelines will be deleted; the next launch recompiles the shaders (slow).\n") +
                        L("Tes sauvegardes (data\\), cache\\dstorage et tes réglages ne sont pas touchés.", "Your saves (data\\), cache\\dstorage and your settings are not touched."),
                        Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                Run(() => U.ClearShaderCache(), () => { lblStatus.Text = L("Cache vidé", "Cache cleared"); });
            }));
        }

        bool PickGameDir()
        {
            using (var od = new OpenFileDialog
            {
                Title = L("Choisis game_scarlett_master.exe dans le dossier du jeu", "Select game_scarlett_master.exe in the game folder"),
                Filter = "game_scarlett_master.exe|game_scarlett_master.exe|" + L("Programmes (*.exe)|*.exe", "Programs (*.exe)|*.exe"),
                CheckFileExists = true
            })
            {
                try { if (File.Exists(U.GameDirFile)) od.InitialDirectory = File.ReadAllLines(U.GameDirFile)[0].Trim(); } catch { }
                if (od.ShowDialog(this) != DialogResult.OK) return false;
                if (!string.Equals(Path.GetFileName(od.FileName), "game_scarlett_master.exe", StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show(this, L("Il faut choisir game_scarlett_master.exe.", "Please select game_scarlett_master.exe."), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return false;
                }
                U.WriteGameDir(Path.GetDirectoryName(od.FileName));
                AddLog(L("Dossier du jeu : ", "Game folder: ") + Path.GetDirectoryName(od.FileName));
                return true;
            }
        }

        Button Big(string t, Point p, int w)
        {
            var b = new Button { Text = t, Location = p, Size = new Size(w, 52), FlatStyle = FlatStyle.Flat, BackColor = Accent, ForeColor = Color.White, Font = new Font("Segoe UI Semibold", 12f), Cursor = Cursors.Hand };
            b.FlatAppearance.BorderSize = 0;
            Controls.Add(b);
            return b;
        }

        Button Small(string t, Point p, int w)
        {
            var b = new Button { Text = t, Location = p, Size = new Size(w, 30), FlatStyle = FlatStyle.Flat, BackColor = Panel2, ForeColor = Fg, Cursor = Cursors.Hand };
            b.FlatAppearance.BorderColor = Color.FromArgb(60, 60, 70);
            Controls.Add(b);
            return b;
        }

        CheckBox Check(string t, Point p, bool v)
        {
            var c = new CheckBox { Text = t, Location = p, Checked = v, AutoSize = true, ForeColor = Dim };
            Controls.Add(c);
            return c;
        }

        void Ui(Action a) { if (IsDisposed) return; if (InvokeRequired) BeginInvoke(a); else a(); }

        void AddLog(string msg)
        {
            string line = DateTime.Now.ToString("HH:mm:ss") + "  " + msg;
            txtLog.AppendText(line.Replace("\n", "\r\n") + "\r\n");
            try { File.AppendAllText(logFile, DateTime.Now.ToString("s") + "  " + msg + "\r\n"); } catch { }
        }

        void SetProgress(int p, string t)
        {
            if (p < 0) { bar.Style = ProgressBarStyle.Marquee; }
            else { bar.Style = ProgressBarStyle.Continuous; bar.Value = Math.Max(0, Math.Min(100, p)); }
            lblStatus.Text = t;
        }

        void SetBusy(bool b)
        {
            busy = b;
            foreach (var c in new Control[] { btnX, btnS, btnCheck, btnFull, btnRestore, btnConfigure, btnCache }) c.Enabled = !b;
            if (!b) { bar.Style = ProgressBarStyle.Continuous; }
        }

        void RefreshInstalled()
        {
            var inst = U.ReadInstalled();
            btnCheck.Text = inst == null ? L("Installer LARP", "Install LARP") : L("Vérifier les mises à jour", "Check for updates");
            if (inst == null) { lblInstalled.Text = L("Installé : rien pour l'instant", "Installed: nothing yet"); btnX.Enabled = btnS.Enabled = false; return; }
            lblInstalled.Text = L("Installé : ", "Installed: ") + (inst.Version != null ? inst.Version.Tag : "?") + "  (" + (inst.Flavor == "amd" ? "AMD" : "NVIDIA") + ")";
            if (!busy) btnX.Enabled = btnS.Enabled = true;
            string nested = Path.Combine(S.InstallDir, "Larp", "bin", "larp.exe");
            if (File.Exists(nested))
                AddLog(L("Note : un dossier Larp\\Larp existe (ancienne extraction au mauvais niveau). Il n'est pas utilisé ; tu peux le supprimer.", "Note: a Larp\\Larp folder exists (an old extraction at the wrong level). It is not used; you can delete it."));
        }

        void Run(Action work, Action after)
        {
            SetBusy(true);
            Task.Run(work).ContinueWith(t => Ui(() =>
            {
                SetBusy(false);
                if (t.Exception != null)
                {
                    var ex = t.Exception.GetBaseException();
                    AddLog(L("ERREUR : ", "ERROR: ") + ex.Message);
                    lblStatus.Text = L("Erreur : ", "Error: ") + ex.Message.Split('\n')[0];
                    bar.Value = 0;
                }
                if (after != null) after();
            }));
        }

        void CheckAndUpdate(bool forceFull, bool install, Action then = null)
        {
            if (busy) return;
            SetBusy(true);
            lblStatus.Text = L("Recherche de mises à jour…", "Checking for updates…"); bar.Style = ProgressBarStyle.Marquee;
            Task.Run(() =>
            {
                if (S.AutoClearCache) try { U.CleanStalePipelines(); } catch (Exception ex) { U.Log(L("Cache de l'ancien pilote : ", "Old driver's cache: ") + ex.Message); }
                var inst = U.ReadInstalled();
                var rels = U.FetchReleases();
                var plan = U.MakePlan(rels, inst, forceFull);
                Ui(() =>
                {
                    if (plan == null) { lblLatest.Text = L("Dernière : aucune pour cette carte", "Latest: none for this graphics card"); return; }
                    lastLatest = plan.Release;
                    lblLatest.Text = L("Dernière : ", "Latest: ") + plan.Release.Version.Tag + "  (" + ShortDate(plan.Release.Published) + ")  · " + (U.LastSource == L("miroir GTA HUB", "GTA HUB mirror") ? L("miroir", "mirror") : U.LastSource);
                });
                if (plan == null) { U.Log(L("Aucune release avec une archive pour cette carte.", "No release has an archive for this graphics card.")); return; }
                if (plan.SourceBehind) { string behind = Program.BehindText(U.LastSource, plan.Release.Version.Tag); U.Log(behind); U.Progress(100, behind); return; }
                if (plan.Asset == null) { U.Progress(100, L("À jour (", "Up to date (") + plan.Release.Version.Tag + ")"); return; }
                U.Log(L("Mise à jour disponible : ", "Update available: ") + plan.Release.Version.Tag + " — " + plan.Why);
                if (!install) { U.Progress(0, L("Mise à jour ", "Update ") + plan.Release.Version.Tag + L(" disponible : clique sur « Vérifier les mises à jour »", " available: click \"Check for updates\"")); return; }
                if (!U.Apply(plan)) { U.Progress(0, L("Mise à jour ", "Update ") + plan.Release.Version.Tag + L(" annulée : larp.exe modifié gardé", " called off: modified larp.exe kept")); return; }
                U.Progress(100, L("À jour (", "Up to date (") + plan.Release.Version.Tag + ")");
                U.Log(L("Le premier lancement recompile les shaders (voir les notes de version) : il peut être long.", "The first launch recompiles the shaders (see the release notes): it can take a while."));
            }).ContinueWith(t => Ui(() =>
            {
                SetBusy(false);
                if (t.Exception != null)
                {
                    var ex = t.Exception.GetBaseException();
                    AddLog(L("ERREUR : ", "ERROR: ") + ex.Message);
                    lblStatus.Text = L("Erreur : ", "Error: ") + ex.Message.Split('\n')[0];
                    bar.Value = 0;
                }
                RefreshInstalled();
                if (t.Exception == null && U.ReadInstalled() != null && !File.Exists(U.GameDirFile))
                {
                    MessageBox.Show(this, L("LARP est installé. Il reste à lui indiquer le jeu : choisis game_scarlett_master.exe dans le dossier de ta copie du jeu.", "LARP is installed. One step left: select game_scarlett_master.exe in the folder of your copy of the game."), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    PickGameDir();
                }
                if (then != null) then();
            }));
        }

        // After the update check (larp.exe must not be replaced while `larp.exe nv-profile` runs): what stopped the
        // last run, and NVIDIA's shader heap.
        void HealthChecks()
        {
            var inst = U.ReadInstalled();
            if (inst == null || busy) return;
            bool nv = S.NvidiaHeapCheck && inst.Flavor == "nvidia";
            SetBusy(true);
            Task.Run(() =>
            {
                var heap = nv ? U.NvHeap() : null;
                return Tuple.Create(heap, U.LastCrashAdvice(heap));
            }).ContinueWith(t => Ui(() =>
            {
                SetBusy(false);
                if (t.Exception != null) return;
                var heap = t.Result.Item1;
                string advice = t.Result.Item2;
                if (advice != null)
                {
                    AddLog(advice);
                    lblStatus.Text = advice.Split('\n')[0];
                }
                if (heap != null && heap.Mb < Updater.HeapEnough) AskFixHeap(heap);
            }));
        }

        void AskFixHeap(Updater.HeapStatus heap)
        {
            AddLog(L("Tas de shaders NVIDIA : ", "NVIDIA shader heap: ") + heap.Mb + L(" Mio", " MiB") + (heap.Set ? "" : L(" (valeur par défaut du pilote)", " (the driver's default)"))
                   + L(" — trop petit pour LARP : cause des plantages « device removed » (0x887A0005).", " — too small for LARP: it causes \"device removed\" crashes (0x887A0005)."));
            var r = MessageBox.Show(this,
                L("Le tas de shaders NVIDIA est à ", "NVIDIA's shader heap is at ") + heap.Mb + L(" Mio", " MiB") + (heap.Set ? "" : L(" (la valeur par défaut du pilote)", " (the driver's default)")) + ".\n" +
                L("Avec LARP, c'est la cause connue des plantages « device removed » (0x887A0005, code de sortie -2005270523).\n\n", "With LARP, that is the known cause of \"device removed\" crashes (0x887A0005, exit code -2005270523).\n\n") +
                L("Le régler à 2048 Mio maintenant ?\nWindows va demander les droits administrateur, une seule fois : le launcher lance la commande que LARP recommande,\n", "Raise it to 2048 MiB now?\nWindows asks for Administrator rights, once: the launcher runs the command LARP recommends,\n") +
                "larp.exe nv-profile --mb 2048\n\n" +
                L("Le réglage reste dans le pilote : pas besoin de le refaire à chaque mise à jour de LARP.", "The setting stays in the driver: no need to do it again after each LARP update."),
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (r != DialogResult.Yes)
            {
                AddLog(L("Pas changé. Le launcher reposera la question à la prochaine ouverture (nvidia_heap_check = 0 dans launcher.ini pour ne plus vérifier).", "Not changed. The launcher asks again next time (nvidia_heap_check = 0 in launcher.ini to stop checking)."));
                return;
            }
            Run(() => U.FixNvHeap(), null);
        }

        static string ShortDate(string iso)
        {
            DateTime d;
            return DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out d) ? d.ToLocalTime().ToString(Lang.Fr ? "dd/MM HH:mm" : "MMM d, HH:mm", Lang.Fr ? CultureInfo.GetCultureInfo("fr-FR") : CultureInfo.GetCultureInfo("en-US")) : "";
        }

        void Play(bool seriesS)
        {
            if (!File.Exists(U.GameDirFile) && !PickGameDir()) return;
            if (U.LarpRunning()) { MessageBox.Show(this, L("Le jeu tourne déjà.", "The game is already running."), Text); return; }
            try { U.ApplyGameEnv(); } catch (Exception ex) { AddLog("launch.ps1: " + ex.Message); }
            StartCmd(seriesS ? "series-s.cmd" : "series-x.cmd");
            AddLog(L("Lancement ", "Starting ") + (seriesS ? "Series S" : "Series X"));
            if (S.CloseOnPlay) Close();
        }

        void StartCmd(string name)
        {
            string p = Path.Combine(S.InstallDir, name);
            if (!File.Exists(p)) { AddLog(L("Introuvable : ", "Not found: ") + p); return; }
            Process.Start(new ProcessStartInfo("cmd.exe", "/c \"\"" + p + "\"\"") { WorkingDirectory = S.InstallDir, UseShellExecute = true });
        }
    }

    // ---------------------------------------------------------------- entry
    static class Program
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
        static string L(string fr, string en) { return Lang.T(fr, en); }

        // This launcher's version, compared with the tags of its own releases for self-update.
        public const string Version = "1.7.1";

        [STAThread]
        static int Main(string[] args)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288; // + TLS 1.3
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            var s = Settings.Load(Path.Combine(exeDir, "launcher.ini"));
            Lang.Set(s.Language);
            string logPath = Path.Combine(exeDir, "launcher.log");

            // Headless: LarpLauncher.exe --update [--full] | --check | --restore | --clear-cache   [--install-dir DIR]
            bool headless = false, full = false, checkOnly = false, restore = false, clearCache = false, applyEnv = false, selfUpdate = false, fixHeap = false;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "--update": headless = true; break;
                    case "--check": headless = true; checkOnly = true; break;
                    case "--full": full = true; break;
                    case "--restore": restore = true; headless = true; break;
                    case "--clear-cache": clearCache = true; break;
                    case "--apply-env": applyEnv = true; break;
                    case "--self-update": selfUpdate = true; break;
                    case "--fix-nv-heap": fixHeap = true; break;
                    case "--install-dir": if (i + 1 < args.Length) s.InstallDir = args[++i]; break;
                }
            }
            if (fixHeap)
            {
                AttachConsole(-1);
                var u = new Updater(s);
                u.Log = m => { Console.WriteLine(m); try { File.AppendAllText(logPath, DateTime.Now.ToString("s") + "  " + m + "\r\n"); } catch { } };
                try
                {
                    var st = u.NvHeap();
                    if (st == null) { u.Log(L("Tas de shaders NVIDIA : illisible (pas de carte NVIDIA, ou un larp.exe sans la commande nv-profile).", "NVIDIA shader heap: cannot be read (no NVIDIA card, or a larp.exe without the nv-profile command).")); return 1; }
                    if (st.Mb >= Updater.HeapEnough) { u.Log(L("Tas de shaders NVIDIA déjà à ", "NVIDIA shader heap already at ") + st.Mb + L(" Mio.", " MiB.")); return 0; }
                    return u.FixNvHeap() ? 0 : 1;
                }
                catch (Exception ex) { u.Log(L("ERREUR : ", "ERROR: ") + ex.Message); return 1; }
            }
            if (selfUpdate)
            {
                AttachConsole(-1);
                var u = new Updater(s);
                u.Log = m => { Console.WriteLine(m); try { File.AppendAllText(logPath, DateTime.Now.ToString("s") + "  " + m + "\r\n"); } catch { } };
                try
                {
                    Updater.CleanupSelf();
                    var su = u.CheckSelf();
                    if (su == null) { u.Log(L("Launcher à jour (", "Launcher up to date (") + Version + ")."); return 0; }
                    u.InstallSelf(su);
                    return 0;
                }
                catch (Exception ex) { u.Log(L("ERREUR : ", "ERROR: ") + ex.Message); return 1; }
            }
            if (applyEnv)
            {
                AttachConsole(-1);
                var u = new Updater(s);
                u.Log = m => { Console.WriteLine(m); try { File.AppendAllText(logPath, DateTime.Now.ToString("s") + "  " + m + "\r\n"); } catch { } };
                bool ok = u.ApplyGameEnv();
                u.Log("launch.ps1: " + (ok ? string.Join(", ", u.GameEnv().Select(kv => kv.Key + "=" + kv.Value).ToArray()) : "?"));
                return ok ? 0 : 1;
            }
            if (clearCache)
            {
                AttachConsole(-1);
                var u = new Updater(s);
                u.Log = m => { Console.WriteLine(m); try { File.AppendAllText(logPath, DateTime.Now.ToString("s") + "  " + m + "\r\n"); } catch { } };
                try { u.ClearShaderCache(); return 0; } catch (Exception ex) { u.Log(L("ERREUR : ", "ERROR: ") + ex.Message); return 1; }
            }
            if (restore)
            {
                AttachConsole(-1);
                var u = new Updater(s);
                u.Log = m => { Console.WriteLine(m); try { File.AppendAllText(logPath, DateTime.Now.ToString("s") + "  " + m + "\r\n"); } catch { } };
                try { u.Restore(); return 0; } catch (Exception ex) { u.Log(L("ERREUR : ", "ERROR: ") + ex.Message); return 1; }
            }
            if (headless) return Headless(s, full, checkOnly, logPath);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(s, logPath));
            return 0;
        }

        public static string BehindText(string source, string tag)
        {
            return L("Impossible de savoir si LARP est à jour : ", "Cannot tell whether LARP is up to date: ") + source + L(" s'arrête à ", " stops at ") + tag + L(", plus ancien que ta version.", ", older than your version.");
        }

        static int Headless(Settings s, bool full, bool checkOnly, string logPath)
        {
            AttachConsole(-1);
            var u = new Updater(s);
            Action<string> log = m => { Console.WriteLine(m); try { File.AppendAllText(logPath, DateTime.Now.ToString("s") + "  " + m + "\r\n"); } catch { } };
            u.Log = log;
            int lastPct = -10;
            u.Progress = (p, t) => { if (p < 0 || p >= lastPct + 10 || p == 100) { lastPct = p; Console.WriteLine("  " + t); } };
            try
            {
                var inst = u.ReadInstalled();
                log(L("Installé : ", "Installed: ") + (inst == null ? L("rien", "nothing") : (inst.Version != null ? inst.Version.Tag : "?") + " " + inst.Flavor) + L("  dans ", "  in ") + s.InstallDir);
                if (inst != null && u.ModifiedLarpExe() != null)
                    log(L("Note : bin\\larp.exe a été modifié depuis son installation (patch ?). Une mise à jour le remplace par l'officiel.", "Note: bin\\larp.exe was changed since it was installed (a patch?). An update replaces it with the official one."));
                if (!checkOnly && s.AutoClearCache) try { u.CleanStalePipelines(); } catch (Exception ex) { log(L("Cache de l'ancien pilote : ", "Old driver's cache: ") + ex.Message); }
                var plan = u.MakePlan(u.FetchReleases(), inst, full);
                if (plan == null) { log(L("Aucune release pour cette carte.", "No release for this graphics card.")); return 3; }
                log(L("Dernière : ", "Latest: ") + plan.Release.Version.Tag + "  (" + u.LastSource + ")");
                if (plan.SourceBehind) { log(BehindText(u.LastSource, plan.Release.Version.Tag)); return 0; }
                if (plan.Asset == null) { log(L("À jour.", "Up to date.")); return 0; }
                log(L("À faire : ", "To do: ") + plan.Asset.Name + " — " + plan.Why + (plan.Hash != null ? L("  (SHA-256 attendu ", "  (expected SHA-256 ") + plan.Hash + ")" : ""));
                if (plan.CacheFullAt != null)
                    log(L("Cache : ", "Cache: ") + plan.CacheFullAt + L(" le rend inutilisable -> ", " makes it unusable -> ") + (s.AutoClearCache ? L("sera vidé", "will be cleared") : L("à vider (auto_clear_cache = 0)", "clear it by hand (auto_clear_cache = 0)")) + " (" + Updater.Gb(u.ShaderCacheSize()) + ")");
                if (checkOnly) return 10;
                return u.Apply(plan) ? 0 : 2;
            }
            catch (Exception ex) { log(L("ERREUR : ", "ERROR: ") + ex.Message); return 1; }
        }
    }
}
