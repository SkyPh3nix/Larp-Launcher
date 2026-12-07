// LarpLauncher - launcher with auto-update for LARP (gamingwithhomie/larp, via the GTA HUB Forgejo mirror).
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
    // ---------------------------------------------------------------- settings (launcher.ini next to the exe)
    class Settings
    {
        public string InstallDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CNF-Larp", "Larp");
        public string ApiUrl = "https://git.gtahub.st/api/v1/repos/github/gamingwithhomie--larp/releases?limit=30";
        public string Flavor = "auto";          // auto | nvidia | amd
        public bool IncludePrerelease = false;
        public bool AutoUpdate = true;
        public bool CloseOnPlay = true;
        public bool RequireHash = false;        // refuse an update whose SHA-256 is missing from the release notes
        public bool AutoClearCache = true;      // clear cache\shaders + cache\pipelines after an update the notes mark "Cache Impact: FULL"

        public string FilePath;

        public static Settings Load(string path)
        {
            var s = new Settings();
            s.FilePath = path;
            if (!File.Exists(path)) { s.Save(); return s; }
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
                    case "flavor": s.Flavor = v.ToLowerInvariant(); break;
                    case "include_prerelease": s.IncludePrerelease = Bool(v); break;
                    case "auto_update": s.AutoUpdate = Bool(v); break;
                    case "close_on_play": s.CloseOnPlay = Bool(v); break;
                    case "require_hash": s.RequireHash = Bool(v); break;
                    case "auto_clear_cache": s.AutoClearCache = Bool(v); break;
                }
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
            sb.AppendLine("; Forgejo/Gitea releases API of the mirror.");
            sb.AppendLine("api_url = " + ApiUrl);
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
            sb.AppendLine("auto_clear_cache = " + B(AutoClearCache));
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
            if (Suffix.Length == 0) return -1;
            if (o.Suffix.Length == 0) return 1;
            return CompareSuffix(Suffix, o.Suffix);
        }

        static int CompareSuffix(string a, string b)
        {
            var pa = a.Split('.'); var pb = b.Split('.');
            for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
            {
                if (i >= pa.Length) return -1;
                if (i >= pb.Length) return 1;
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

        // Same file configure.ps1 writes (Set-Content -Encoding utf8: UTF-8 with BOM, one line).
        public void WriteGameDir(string dir)
        {
            File.WriteAllText(GameDirFile, dir + "\r\n", new UTF8Encoding(true));
        }

        static WebClient Client()
        {
            var wc = new WebClient();
            wc.Headers[HttpRequestHeader.UserAgent] = "LarpLauncher/1.0";
            wc.Encoding = Encoding.UTF8;
            return wc;
        }

        public List<Release> FetchReleases()
        {
            string json;
            using (var wc = Client()) json = wc.DownloadString(S.ApiUrl);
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
            var eligible = all.Where(r => (S.IncludePrerelease || !r.Prerelease) && r.Find(flavor, true) != null)
                              .OrderByDescending(r => r.Version).ToList();
            if (eligible.Count == 0) return null;
            var latest = eligible[0];
            var plan = new Plan { Release = latest };

            Ver cur = inst != null ? inst.Version : null;
            if (!forceFull && cur != null && cur.CompareTo(latest.Version) >= 0) return plan; // Asset null = nothing to do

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
            if (forceFull) plan.Why = "réinstallation complète demandée";
            else if (inst == null) plan.Why = "première installation (" + (flavor == "amd" ? "AMD" : "NVIDIA") + ")";
            else if (cur == null) plan.Why = "version installée inconnue";
            else if (full) plan.Why = cur.Tag + " n'est pas la version juste avant " + latest.Version.Tag + " : archive complète";
            else plan.Why = cur.Tag + " -> " + latest.Version.Tag + " : archive de mise à jour";
            return plan;
        }

        public static bool LarpRunning()
        {
            return Process.GetProcessesByName("larp").Length > 0;
        }

        public void Apply(Plan plan)
        {
            if (LarpRunning()) throw new Exception("larp.exe est en cours d'exécution : ferme le jeu avant de mettre à jour.");
            Directory.CreateDirectory(Work);
            string zip = Path.Combine(Work, plan.Asset.Name);
            string staging = Path.Combine(Work, "staging");
            string backup = Path.Combine(Work, "backup");

            // 1. download
            Log("Téléchargement de " + plan.Asset.Name + " (" + (plan.Asset.Size / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " Mo)");
            Download(plan.Asset.Url, zip, plan.Asset.Size);
            long got = new FileInfo(zip).Length;
            if (plan.Asset.Size > 0 && got != plan.Asset.Size)
                throw new Exception("taille reçue " + got + " au lieu de " + plan.Asset.Size + " : téléchargement incomplet");

            // 2. verify
            Progress(-1, "Vérification SHA-256");
            string sha = Sha256(zip);
            if (plan.Hash != null)
            {
                if (sha != plan.Hash) { File.Delete(zip); throw new Exception("SHA-256 différent de celui des notes de version :\n attendu " + plan.Hash + "\n reçu    " + sha); }
                Log("SHA-256 conforme aux notes de version.");
            }
            else if (S.RequireHash) throw new Exception("pas de SHA-256 pour " + plan.Asset.Name + " dans les notes de version (require_hash = 1)");
            else Log("Attention : pas de SHA-256 dans les notes pour ce fichier, vérification sautée. Reçu " + sha);

            // 3. extract to staging, mapping the folder that holds bin/larp.exe onto the install
            Progress(-1, "Extraction");
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);
            var files = Extract(zip, staging);
            if (!File.Exists(Path.Combine(staging, "bin", "larp.exe"))) throw new Exception("l'archive ne contient pas bin\\larp.exe");

            // 4. back up what will be replaced, then copy over
            Progress(-1, "Installation");
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            Directory.CreateDirectory(backup);
            string inst = Path.GetFullPath(S.InstallDir);
            Directory.CreateDirectory(inst);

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
                Log("Échec pendant la copie (" + ex.Message + "), restauration de l'ancienne version...");
                Rollback(inst, backup, done, srMoved);
                throw;
            }

            if (plan.CacheFullAt != null)
            {
                if (S.AutoClearCache)
                {
                    Log("Les notes de " + plan.CacheFullAt + " disent « Shader Cache Impact: FULL » : l'ancien cache de shaders ne sert plus.");
                    ClearShaderCache();
                }
                else Log("Les notes de " + plan.CacheFullAt + " disent que l'ancien cache de shaders ne sert plus ; tu peux le vider (" + Gb(ShaderCacheSize()) + ").");
            }

            File.WriteAllText(Path.Combine(Work, "installed.txt"),
                plan.Release.Version.Tag + "\r\n" + plan.Asset.Name + "\r\n" + sha + "\r\n" + DateTime.Now.ToString("s") + "\r\n");
            try { Directory.Delete(staging, true); File.Delete(zip); } catch { }
            bool backedUp = Directory.EnumerateFileSystemEntries(backup).Any();
            if (!backedUp) Directory.Delete(backup, true);
            Log("Installé : " + plan.Release.Version.Tag + " (" + files.Count + " fichiers)."
                + (backedUp ? " Sauvegarde de l'ancienne version dans " + backup : ""));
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
            return bytes >= 1L << 30 ? (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + " Go"
                                     : (bytes / 1048576.0).ToString("0", CultureInfo.InvariantCulture) + " Mo";
        }

        // Moves the folders aside first (instant, and LARP then starts on an empty cache even if the delete is cut
        // short), then deletes them; a leftover is deleted at the next start (PurgeTrash).
        public void ClearShaderCache()
        {
            if (LarpRunning()) throw new Exception("larp.exe est en cours d'exécution : ferme le jeu avant de vider le cache.");
            long size = ShaderCacheSize();
            string trash = Path.Combine(Work, "trash-" + DateTime.Now.Ticks);
            Directory.CreateDirectory(trash);
            foreach (var part in ShaderCacheParts)
            {
                string d = Path.Combine(S.InstallDir, "cache", part);
                if (Directory.Exists(d)) Directory.Move(d, Path.Combine(trash, part));
            }
            Progress(-1, "Suppression de l'ancien cache (" + Gb(size) + ")…");
            PurgeTrash();
            Log("Cache de shaders vidé : " + Gb(size) + " libérés (cache\\shaders et cache\\pipelines). Le prochain lancement recompile.");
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
            if (LarpRunning()) throw new Exception("larp.exe est en cours d'exécution : ferme le jeu d'abord.");
            string backup = Path.Combine(Work, "backup");
            if (!Directory.Exists(backup) || !Directory.EnumerateFileSystemEntries(backup).Any()) throw new Exception("aucune sauvegarde à restaurer");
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
            Log("Ancienne version restaurée.");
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
                if (exe == null) throw new Exception("l'archive ne contient pas bin/larp.exe");
                string prefix = exe.Substring(0, exe.Length - "bin/larp.exe".Length);
                Log("Racine de l'archive : " + (prefix.Length == 0 ? "(aucune)" : prefix) + "  -> " + S.InstallDir);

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
                    if (!dst.StartsWith(stagingFull, StringComparison.OrdinalIgnoreCase)) throw new Exception("chemin dangereux dans l'archive : " + name);
                    Directory.CreateDirectory(Path.GetDirectoryName(dst));
                    e.ExtractToFile(dst, true);
                    files.Add(relWin);
                    if (i % 20 == 0) Progress(i * 100 / n, "Extraction " + i + "/" + n);
                }
            }
            return files;
        }

        void Download(string url, string dst, long expected)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "LarpLauncher/1.0";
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
                            string.Format(CultureInfo.InvariantCulture, "Téléchargement {0:0.0} / {1:0.0} Mo  ({2:0.0} Mo/s)", got / 1048576.0, total / 1048576.0, mbs));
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
        ProgressBar bar;
        Button btnX, btnS, btnCheck, btnFull, btnConfigure, btnFolder, btnRestore, btnNotes, btnCache;
        CheckBox chkAuto, chkClose, chkCache;
        TextBox txtLog;
        Release lastLatest;
        bool busy;

        static readonly Color Bg = Color.FromArgb(24, 24, 28), Panel2 = Color.FromArgb(36, 36, 42),
            Fg = Color.FromArgb(232, 232, 236), Dim = Color.FromArgb(150, 150, 160), Accent = Color.FromArgb(222, 70, 140);

        public MainForm(Settings s, string logPath)
        {
            S = s; logFile = logPath;
            U = new Updater(s);
            U.Log = msg => Ui(() => AddLog(msg));
            U.Progress = (p, t) => Ui(() => SetProgress(p, t));

            Text = "LARP Launcher";
            ClientSize = new Size(560, 480);
            FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Bg; ForeColor = Fg; Font = new Font("Segoe UI", 9.5f);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var title = new Label { Text = "LARP", Font = new Font("Segoe UI Semibold", 22f), ForeColor = Accent, AutoSize = true, Location = new Point(18, 10) };
            var sub = new Label { Text = "Community Enhanced Fork", ForeColor = Dim, AutoSize = true, Location = new Point(22, 52) };
            lblInstalled = new Label { AutoSize = true, Location = new Point(300, 18) };
            lblLatest = new Label { AutoSize = true, Location = new Point(300, 40), ForeColor = Dim };
            Controls.AddRange(new Control[] { title, sub, lblInstalled, lblLatest });

            btnX = Big("Jouer  ·  Series X", new Point(18, 84), 256);
            btnS = Big("Jouer  ·  Series S", new Point(286, 84), 256);
            btnX.Click += (o, e) => Play(false);
            btnS.Click += (o, e) => Play(true);

            bar = new ProgressBar { Location = new Point(18, 148), Size = new Size(524, 10), Style = ProgressBarStyle.Continuous };
            lblStatus = new Label { Location = new Point(18, 162), Size = new Size(524, 20), ForeColor = Dim };
            Controls.AddRange(new Control[] { bar, lblStatus });

            btnCheck = Small("Vérifier les mises à jour", new Point(18, 188), 170);
            btnFull = Small("Réinstaller (FULL)", new Point(196, 188), 130);
            btnRestore = Small("Revenir en arrière", new Point(334, 188), 130);
            btnNotes = Small("Notes", new Point(472, 188), 70);
            btnConfigure = Small("Dossier du jeu…", new Point(18, 224), 170);
            btnFolder = Small("Ouvrir le dossier LARP", new Point(196, 224), 170);
            btnCache = Small("Vider le cache shaders", new Point(374, 224), 168);
            btnCache.Click += (o, e) => AskClearCache();
            btnCheck.Click += (o, e) => CheckAndUpdate(false, true);
            btnFull.Click += (o, e) =>
            {
                if (MessageBox.Show(this, "Retélécharger l'archive complète (~130 Mo) et la réinstaller par-dessus ?\nTes réglages, ton cache et tes sauvegardes sont conservés.", Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
                    CheckAndUpdate(true, true);
            };
            btnRestore.Click += (o, e) =>
            {
                if (MessageBox.Show(this, "Remettre les fichiers d'avant la dernière mise à jour ?", Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) == DialogResult.OK)
                    Run(() => U.Restore(), RefreshInstalled);
            };
            btnNotes.Click += (o, e) => { if (lastLatest != null && lastLatest.HtmlUrl != null) Process.Start(lastLatest.HtmlUrl); };
            btnConfigure.Click += (o, e) => PickGameDir();
            btnFolder.Click += (o, e) => { if (Directory.Exists(S.InstallDir)) Process.Start("explorer.exe", "\"" + S.InstallDir + "\""); };

            chkAuto = Check("MàJ auto à l'ouverture", new Point(18, 262), S.AutoUpdate);
            chkClose = Check("Fermer en lançant le jeu", new Point(190, 262), S.CloseOnPlay);
            chkCache = Check("Vider le cache périmé", new Point(374, 262), S.AutoClearCache);
            chkAuto.CheckedChanged += (o, e) => { S.AutoUpdate = chkAuto.Checked; S.Save(); };
            chkClose.CheckedChanged += (o, e) => { S.CloseOnPlay = chkClose.Checked; S.Save(); };
            chkCache.CheckedChanged += (o, e) => { S.AutoClearCache = chkCache.Checked; S.Save(); };
            var tip = new ToolTip();
            tip.SetToolTip(chkCache, "Après une mise à jour que les notes de version marquent « Shader Cache Impact: FULL »,\nsupprime cache\\shaders et cache\\pipelines, qui ne servent plus (plusieurs Go).\ncache\\dstorage et cache\\images sont gardés.");
            tip.SetToolTip(btnCache, "Supprime cache\\shaders et cache\\pipelines. Le prochain lancement recompile les shaders.\nTes sauvegardes (data\\) et cache\\dstorage ne sont pas touchés.");

            txtLog = new TextBox
            {
                Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Location = new Point(18, 292), Size = new Size(524, 170),
                BackColor = Panel2, ForeColor = Fg, BorderStyle = BorderStyle.None, Font = new Font("Consolas", 9f)
            };
            Controls.Add(txtLog);

            Shown += (o, e) =>
            {
                RefreshInstalled();
                Task.Run(() => U.PurgeTrash());
                if (U.ReadInstalled() == null) { FirstInstall(); return; }
                CheckAndUpdate(false, S.AutoUpdate);
            };
        }

        // Nothing at install_dir: offer to install there or in a folder of the user's choice.
        void FirstInstall()
        {
            var r = MessageBox.Show(this,
                "LARP n'est pas encore installé.\n\nL'installer dans :\n" + S.InstallDir + " ?\n\n" +
                "Oui : installer ici (~130 Mo)\nNon : choisir un autre dossier (ou un LARP déjà installé)\nAnnuler : ne rien faire",
                Text, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (r == DialogResult.Cancel) { lblStatus.Text = "LARP n'est pas installé : clique sur « Installer LARP »."; return; }
            if (r == DialogResult.No)
            {
                using (var fb = new FolderBrowserDialog { Description = "Dossier où installer LARP, ou dossier d'un LARP existant (celui qui contient bin\\larp.exe)", ShowNewFolderButton = true })
                {
                    if (fb.ShowDialog(this) != DialogResult.OK) return;
                    string dir = fb.SelectedPath;
                    // An existing install is used as is; any other folder gets a Larp\ subfolder, as the zip has.
                    S.InstallDir = File.Exists(Path.Combine(dir, "bin", "larp.exe")) ? dir : Path.Combine(dir, "Larp");
                    S.Save();
                    AddLog("Dossier d'installation : " + S.InstallDir);
                    RefreshInstalled();
                }
            }
            CheckAndUpdate(false, true);
        }

        void AskClearCache()
        {
            if (busy) return;
            SetBusy(true);
            lblStatus.Text = "Calcul de la taille du cache…"; bar.Style = ProgressBarStyle.Marquee;
            Task.Run(() => U.ShaderCacheSize()).ContinueWith(t => Ui(() =>
            {
                SetBusy(false);
                lblStatus.Text = "";
                long size = t.Exception == null ? t.Result : 0;
                if (size == 0) { AddLog("Le cache de shaders est déjà vide."); return; }
                if (MessageBox.Show(this,
                        "Supprimer le cache de shaders (" + Updater.Gb(size) + ") ?\n\n" +
                        "cache\\shaders et cache\\pipelines seront supprimés ; le prochain lancement recompile les shaders (long).\n" +
                        "Tes sauvegardes (data\\), cache\\dstorage et tes réglages ne sont pas touchés.",
                        Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
                Run(() => U.ClearShaderCache(), () => { lblStatus.Text = "Cache vidé"; });
            }));
        }

        bool PickGameDir()
        {
            using (var od = new OpenFileDialog
            {
                Title = "Choisis game_scarlett_master.exe dans le dossier du jeu",
                Filter = "game_scarlett_master.exe|game_scarlett_master.exe|Programmes (*.exe)|*.exe",
                CheckFileExists = true
            })
            {
                try { if (File.Exists(U.GameDirFile)) od.InitialDirectory = File.ReadAllLines(U.GameDirFile)[0].Trim(); } catch { }
                if (od.ShowDialog(this) != DialogResult.OK) return false;
                if (!string.Equals(Path.GetFileName(od.FileName), "game_scarlett_master.exe", StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show(this, "Il faut choisir game_scarlett_master.exe.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return false;
                }
                U.WriteGameDir(Path.GetDirectoryName(od.FileName));
                AddLog("Dossier du jeu : " + Path.GetDirectoryName(od.FileName));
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
            btnCheck.Text = inst == null ? "Installer LARP" : "Vérifier les mises à jour";
            if (inst == null) { lblInstalled.Text = "Installé : rien pour l'instant"; btnX.Enabled = btnS.Enabled = false; return; }
            lblInstalled.Text = "Installé : " + (inst.Version != null ? inst.Version.Tag : "?") + "  (" + (inst.Flavor == "amd" ? "AMD" : "NVIDIA") + ")";
            if (!busy) btnX.Enabled = btnS.Enabled = true;
            string nested = Path.Combine(S.InstallDir, "Larp", "bin", "larp.exe");
            if (File.Exists(nested))
                AddLog("Note : un dossier Larp\\Larp existe (ancienne extraction au mauvais niveau). Il n'est pas utilisé ; tu peux le supprimer.");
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
                    AddLog("ERREUR : " + ex.Message);
                    lblStatus.Text = "Erreur : " + ex.Message.Split('\n')[0];
                    bar.Value = 0;
                }
                if (after != null) after();
            }));
        }

        void CheckAndUpdate(bool forceFull, bool install)
        {
            if (busy) return;
            SetBusy(true);
            lblStatus.Text = "Recherche de mises à jour…"; bar.Style = ProgressBarStyle.Marquee;
            Task.Run(() =>
            {
                var inst = U.ReadInstalled();
                var rels = U.FetchReleases();
                var plan = U.MakePlan(rels, inst, forceFull);
                Ui(() =>
                {
                    if (plan == null) { lblLatest.Text = "Dernière : aucune pour cette carte"; return; }
                    lastLatest = plan.Release;
                    lblLatest.Text = "Dernière : " + plan.Release.Version.Tag + "  (" + ShortDate(plan.Release.Published) + ")";
                });
                if (plan == null) { U.Log("Aucune release avec une archive pour cette carte."); return; }
                if (plan.Asset == null) { U.Progress(100, "À jour (" + plan.Release.Version.Tag + ")"); return; }
                U.Log("Mise à jour disponible : " + plan.Release.Version.Tag + " — " + plan.Why);
                if (!install) { U.Progress(0, "Mise à jour " + plan.Release.Version.Tag + " disponible : clique sur « Vérifier les mises à jour »"); return; }
                U.Apply(plan);
                U.Progress(100, "À jour (" + plan.Release.Version.Tag + ")");
                U.Log("Le premier lancement recompile les shaders (voir les notes de version) : il peut être long.");
            }).ContinueWith(t => Ui(() =>
            {
                SetBusy(false);
                if (t.Exception != null)
                {
                    var ex = t.Exception.GetBaseException();
                    AddLog("ERREUR : " + ex.Message);
                    lblStatus.Text = "Erreur : " + ex.Message.Split('\n')[0];
                    bar.Value = 0;
                }
                RefreshInstalled();
                if (t.Exception == null && U.ReadInstalled() != null && !File.Exists(U.GameDirFile))
                {
                    MessageBox.Show(this, "LARP est installé. Il reste à lui indiquer le jeu : choisis game_scarlett_master.exe dans le dossier de ta copie du jeu.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    PickGameDir();
                }
            }));
        }

        static string ShortDate(string iso)
        {
            DateTime d;
            return DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out d) ? d.ToLocalTime().ToString("dd/MM HH:mm") : "";
        }

        void Play(bool seriesS)
        {
            if (!File.Exists(U.GameDirFile) && !PickGameDir()) return;
            if (Updater.LarpRunning()) { MessageBox.Show(this, "Le jeu tourne déjà.", Text); return; }
            StartCmd(seriesS ? "series-s.cmd" : "series-x.cmd");
            AddLog("Lancement " + (seriesS ? "Series S" : "Series X"));
            if (S.CloseOnPlay) Close();
        }

        void StartCmd(string name)
        {
            string p = Path.Combine(S.InstallDir, name);
            if (!File.Exists(p)) { AddLog("Introuvable : " + p); return; }
            Process.Start(new ProcessStartInfo("cmd.exe", "/c \"\"" + p + "\"\"") { WorkingDirectory = S.InstallDir, UseShellExecute = true });
        }
    }

    // ---------------------------------------------------------------- entry
    static class Program
    {
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

        [STAThread]
        static int Main(string[] args)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288; // + TLS 1.3
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            var s = Settings.Load(Path.Combine(exeDir, "launcher.ini"));
            string logPath = Path.Combine(exeDir, "launcher.log");

            // Headless: LarpLauncher.exe --update [--full] | --check | --restore | --clear-cache   [--install-dir DIR]
            bool headless = false, full = false, checkOnly = false, restore = false, clearCache = false;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i].ToLowerInvariant())
                {
                    case "--update": headless = true; break;
                    case "--check": headless = true; checkOnly = true; break;
                    case "--full": full = true; break;
                    case "--restore": restore = true; headless = true; break;
                    case "--clear-cache": clearCache = true; break;
                    case "--install-dir": if (i + 1 < args.Length) s.InstallDir = args[++i]; break;
                }
            }
            if (clearCache)
            {
                AttachConsole(-1);
                var u = new Updater(s);
                u.Log = m => { Console.WriteLine(m); try { File.AppendAllText(logPath, DateTime.Now.ToString("s") + "  " + m + "\r\n"); } catch { } };
                try { u.ClearShaderCache(); return 0; } catch (Exception ex) { u.Log("ERREUR : " + ex.Message); return 1; }
            }
            if (restore)
            {
                AttachConsole(-1);
                var u = new Updater(s);
                u.Log = m => { Console.WriteLine(m); try { File.AppendAllText(logPath, DateTime.Now.ToString("s") + "  " + m + "\r\n"); } catch { } };
                try { u.Restore(); return 0; } catch (Exception ex) { u.Log("ERREUR : " + ex.Message); return 1; }
            }
            if (headless) return Headless(s, full, checkOnly, logPath);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(s, logPath));
            return 0;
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
                log("Installé : " + (inst == null ? "rien" : (inst.Version != null ? inst.Version.Tag : "?") + " " + inst.Flavor) + "  dans " + s.InstallDir);
                var plan = u.MakePlan(u.FetchReleases(), inst, full);
                if (plan == null) { log("Aucune release pour cette carte."); return 3; }
                log("Dernière : " + plan.Release.Version.Tag);
                if (plan.Asset == null) { log("À jour."); return 0; }
                log("À faire : " + plan.Asset.Name + " — " + plan.Why + (plan.Hash != null ? "  (SHA-256 attendu " + plan.Hash + ")" : ""));
                if (plan.CacheFullAt != null)
                    log("Cache : " + plan.CacheFullAt + " le rend inutilisable -> " + (s.AutoClearCache ? "sera vidé" : "à vider (auto_clear_cache = 0)") + " (" + Updater.Gb(u.ShaderCacheSize()) + ")");
                if (checkOnly) return 10;
                u.Apply(plan);
                return 0;
            }
            catch (Exception ex) { log("ERREUR : " + ex.Message); return 1; }
        }
    }
}
