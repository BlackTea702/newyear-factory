using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NewYearLauncher.Core;

public sealed record GameHandle(Process Process, string LogPath);

public static class LauncherCore
{
    public const string Version = "1.1.0";
    public const string NeoVersion = "neoforge-21.1.269";
    public const string Vanilla = "1.21.1";
    public const string AssetIndex = "17";
    public const string WorldName = "New Year 2027";

    public static string Root { get; } = ResolveRoot();
    public static string GameDir => Path.Combine(Root, "game");
    public static string RuntimeDir => Path.Combine(Root, "runtime");
    public static string McDir => Path.Combine(RuntimeDir, "minecraft");
    public static string JreDir => Path.Combine(RuntimeDir, "jre");
    public static string LogsDir => Path.Combine(GameDir, "logs");

    private static string ResolveRoot()
    {
        var env = Environment.GetEnvironmentVariable("NEWYEAR_ROOT");
        if (!string.IsNullOrEmpty(env)) return env;
        var starts = new[] { AppContext.BaseDirectory, Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory };
        foreach (var start in starts)
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "game")) &&
                    Directory.Exists(Path.Combine(dir.FullName, "runtime")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
    }

    // ------------------------------------------------------------------ java
    public static string? FindJava()
    {
        if (Directory.Exists(JreDir))
        {
            foreach (var f in Directory.EnumerateFiles(JreDir, "java.exe", SearchOption.AllDirectories)
                                        .OrderBy(p => p.Length))
            {
                if (JavaMajor(f) >= 21) return f;
            }
            // fall back to bundled even if we could not parse
            var any = Directory.EnumerateFiles(JreDir, "java.exe", SearchOption.AllDirectories)
                               .OrderBy(p => p.Length).FirstOrDefault();
            if (any != null) return any;
        }
        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrEmpty(javaHome))
        {
            var cand = Path.Combine(javaHome, "bin", "java.exe");
            if (File.Exists(cand) && JavaMajor(cand) >= 21) return cand;
        }
        return null;
    }

    private static int JavaMajor(string java)
    {
        try
        {
            var psi = new ProcessStartInfo(java, "-version")
            {
                RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return 0;
            string text = p.StandardError.ReadToEnd() + p.StandardOutput.ReadToEnd();
            p.WaitForExit(8000);
            var m = Regex.Match(text, "version \"(\\d+)");
            return m.Success ? int.Parse(m.Groups[1].Value) : 0;
        }
        catch { return 0; }
    }

    // ------------------------------------------------------------------ json helpers
    private static bool Get(JsonElement el, string name, out JsonElement value)
    {
        if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out value)) return true;
        value = default;
        return false;
    }

    private static bool Allowed(JsonElement? rules, Dictionary<string, bool> features)
    {
        if (rules == null || rules.Value.ValueKind != JsonValueKind.Array) return true;
        bool allow = false;
        foreach (var rule in rules.Value.EnumerateArray())
        {
            if (RuleMatches(rule, features))
                allow = Get(rule, "action", out var act) && act.GetString() == "allow";
        }
        return allow;
    }

    private static bool RuleMatches(JsonElement rule, Dictionary<string, bool> features)
    {
        if (Get(rule, "os", out var osEl) && osEl.ValueKind == JsonValueKind.Object)
        {
            if (Get(osEl, "name", out var n) && n.GetString() is string name && name != "windows") return false;
            if (Get(osEl, "arch", out var a) && a.GetString() is string arch)
            {
                bool x64 = Environment.Is64BitProcess;
                if (arch == "x86" && x64) return false;
                if (arch == "x64" && !x64) return false;
            }
        }
        if (Get(rule, "features", out var feat) && feat.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in feat.EnumerateObject())
            {
                bool required = prop.Value.ValueKind == JsonValueKind.True;
                bool actual = features.TryGetValue(prop.Name, out var v) && v;
                if (required != actual) return false;
            }
        }
        return true;
    }

    private static string Expand(string s, Dictionary<string, string> vars)
    {
        foreach (var kv in vars) s = s.Replace("${" + kv.Key + "}", kv.Value);
        return s;
    }

    private static string MavenPath(string name)
    {
        var parts = name.Split(':');
        string group = parts[0], artifact = parts[1], version = parts[2];
        string classifier = parts.Length > 3 ? parts[3] : "";
        string fname = $"{artifact}-{version}{(classifier.Length > 0 ? "-" + classifier : "")}.jar";
        return string.Join('/', group.Split('.')) + $"/{artifact}/{version}/{fname}";
    }

    // ------------------------------------------------------------------ build command
    public static List<string> BuildCommand(string nickname, int ramMb, string? quickPlayKind = null, string? quickPlayValue = null, string? gc = "zgc")
    {
        string java = FindJava() ?? throw new InvalidOperationException("Java 21 не найдена: проверь пакет runtime/jre");
        string vdir = Path.Combine(McDir, "versions");
        string vanillaPath = Path.Combine(vdir, Vanilla, Vanilla + ".json");
        string neoPath = Path.Combine(vdir, NeoVersion, NeoVersion + ".json");
        if (!File.Exists(vanillaPath) || !File.Exists(neoPath))
            throw new InvalidOperationException("Не найдены файлы версии NeoForge в runtime/minecraft/versions");
        using var vanillaDoc = JsonDocument.Parse(File.ReadAllText(vanillaPath));
        using var neoDoc = JsonDocument.Parse(File.ReadAllText(neoPath));
        var features = new Dictionary<string, bool> { ["has_custom_resolution"] = false, ["has_quick_plays_support"] = false };

        // libraries
        var jars = new List<string>();
        var nativeJars = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string libsRoot = Path.Combine(McDir, "libraries");
        foreach (var doc in new[] { vanillaDoc, neoDoc })
        {
            if (!Get(doc.RootElement, "libraries", out var libs) || libs.ValueKind != JsonValueKind.Array) continue;
            foreach (var lib in libs.EnumerateArray())
            {
                if (Get(lib, "rules", out var r2) && r2.ValueKind == JsonValueKind.Array && !Allowed(r2, features)) continue;
                string name = Get(lib, "name", out var nm) ? nm.GetString() ?? "" : "";
                string artPath = "";
                if (Get(lib, "downloads", out var dl) && dl.ValueKind == JsonValueKind.Object &&
                    Get(dl, "artifact", out var art) && art.ValueKind == JsonValueKind.Object &&
                    Get(art, "path", out var ap))
                    artPath = ap.GetString() ?? "";
                if (artPath.Length == 0) artPath = MavenPath(name);

                if (Get(lib, "natives", out var natives) && natives.ValueKind == JsonValueKind.Object &&
                    Get(natives, "windows", out var winCls) && winCls.GetString() is string clsName &&
                    Get(lib, "downloads", out var dl2) && Get(dl2, "classifiers", out var classifiers) &&
                    Get(classifiers, clsName, out var cls) && Get(cls, "path", out var cp))
                {
                    string np = Path.Combine(libsRoot, cp.GetString() ?? "");
                    if (File.Exists(np)) nativeJars.Add(np);
                }

                bool isNative = artPath.Contains("natives-windows", StringComparison.OrdinalIgnoreCase);
                if (isNative && (artPath.Contains("arm64", StringComparison.OrdinalIgnoreCase) ||
                                 artPath.Contains("-x86", StringComparison.OrdinalIgnoreCase)))
                    continue;
                string full = Path.Combine(libsRoot, artPath);
                if (isNative)
                {
                    if (File.Exists(full)) nativeJars.Add(full);
                }
                else if (File.Exists(full))
                {
                    if (seen.Add(full)) jars.Add(full);
                }
            }
        }
        // patched client jar (not listed in the version JSON)
        string neoDir = Path.Combine(libsRoot, "net", "neoforged", "neoforge", NeoVersion.Split('-').Last());
        string clientJar = Path.Combine(neoDir, NeoVersion + "-client.jar");
        if (File.Exists(clientJar) && seen.Add(clientJar)) jars.Add(clientJar);
        if (jars.Count == 0) throw new InvalidOperationException("Не найдены libraries NeoForge — рантайм повреждён");

        string nativesDir = PrepareNatives(nativeJars);
        string classpath = string.Join(';', jars);
        var vars = new Dictionary<string, string>
        {
            ["natives_directory"] = nativesDir,
            ["launcher_name"] = "NewYearLauncher",
            ["launcher_version"] = Version,
            ["classpath"] = classpath,
            ["classpath_separator"] = ";",
            ["library_directory"] = libsRoot,
            ["version_name"] = NeoVersion,
        };

        var jvm = new List<string>
        {
            java,
            $"-Xms{Math.Min(2048, Math.Max(512, ramMb / 4))}M",
            $"-Xmx{ramMb}M",
        };
        if (string.Equals(gc, "g1", StringComparison.OrdinalIgnoreCase))
        {
            jvm.AddRange(new[]
            {
                "-XX:+UseG1GC", "-XX:+ParallelRefProcEnabled", "-XX:MaxGCPauseMillis=200",
                "-XX:G1HeapRegionSize=8M", "-XX:G1ReservePercent=20", "-XX:InitiatingHeapOccupancyPercent=15",
            });
        }
        else
        {
            // Distant Horizons recommends a concurrent collector (ZGC on Java 21+) to avoid FPS stuttering
            jvm.AddRange(new[] { "-XX:+UseZGC", "-XX:+ZGenerational" });
        }
        foreach (var doc in new[] { vanillaDoc, neoDoc })
        {
            if (!Get(doc.RootElement, "arguments", out var argsEl) || !Get(argsEl, "jvm", out var jvmEl)) continue;
            foreach (var entry in jvmEl.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.String)
                {
                    jvm.Add(Expand(entry.GetString() ?? "", vars));
                }
                else if (entry.ValueKind == JsonValueKind.Object && Get(entry, "rules", out var rules) && Allowed(rules, features))
                {
                    if (!Get(entry, "value", out var val)) continue;
                    if (val.ValueKind == JsonValueKind.String) jvm.Add(Expand(val.GetString() ?? "", vars));
                    else if (val.ValueKind == JsonValueKind.Array)
                        foreach (var x in val.EnumerateArray()) jvm.Add(Expand(x.GetString() ?? "", vars));
                }
            }
        }
        // ignore the real client-jar name (NeoForge's JSON names ${version_name}.jar, which does not exist)
        for (int i = 0; i < jvm.Count; i++)
            if (jvm[i].StartsWith("-DignoreList=", StringComparison.Ordinal))
                jvm[i] += "," + NeoVersion + "-client.jar";

        // game args
        vars["auth_player_name"] = nickname;
        vars["auth_uuid"] = OfflineUuid(nickname);
        vars["auth_access_token"] = "0";
        vars["auth_xuid"] = "";
        vars["clientid"] = "";
        vars["user_type"] = "legacy";
        vars["version_type"] = "release";
        vars["game_directory"] = GameDir;
        vars["assets_root"] = Path.Combine(McDir, "assets");
        vars["assets_index_name"] = AssetIndex;
        vars["resolution_width"] = "854";
        vars["resolution_height"] = "480";
        var gameArgs = new List<string>();
        foreach (var doc in new[] { vanillaDoc, neoDoc })
        {
            if (!Get(doc.RootElement, "arguments", out var argsEl) || !Get(argsEl, "game", out var gameEl)) continue;
            foreach (var entry in gameEl.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.String)
                {
                    gameArgs.Add(Expand(entry.GetString() ?? "", vars));
                }
                else if (entry.ValueKind == JsonValueKind.Object && Get(entry, "rules", out var rules) && Allowed(rules, features))
                {
                    if (!Get(entry, "value", out var val)) continue;
                    if (val.ValueKind == JsonValueKind.String) gameArgs.Add(Expand(val.GetString() ?? "", vars));
                    else if (val.ValueKind == JsonValueKind.Array)
                        foreach (var x in val.EnumerateArray()) gameArgs.Add(Expand(x.GetString() ?? "", vars));
                }
            }
        }
        if (!string.IsNullOrEmpty(quickPlayKind) && !string.IsNullOrEmpty(quickPlayValue))
        {
            if (quickPlayKind == "multiplayer") { gameArgs.Add("--quickPlayMultiplayer"); gameArgs.Add(quickPlayValue); }
            else if (quickPlayKind == "singleplayer") { gameArgs.Add("--quickPlaySingleplayer"); gameArgs.Add(quickPlayValue); }
        }
        string mainClass = Get(neoDoc.RootElement, "mainClass", out var mcEl) ? mcEl.GetString() ?? "" : "";
        if (mainClass.Length == 0) mainClass = "cpw.mods.bootstraplauncher.BootstrapLauncher";
        var result = new List<string>(jvm) { mainClass };
        result.AddRange(gameArgs);
        return result;
    }

    private static string PrepareNatives(List<string> nativeJars)
    {
        string outDir = Path.Combine(McDir, "natives", NeoVersion);
        Directory.CreateDirectory(outDir);
        foreach (var old in Directory.EnumerateFiles(outDir, "*.dll")) { try { File.Delete(old); } catch { } }
        foreach (var jar in nativeJars)
        {
            if (!File.Exists(jar)) continue;
            try
            {
                using var zip = ZipFile.OpenRead(jar);
                foreach (var e in zip.Entries)
                {
                    if (e.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || e.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    {
                        string target = Path.Combine(outDir, Path.GetFileName(e.FullName));
                        e.ExtractToFile(target, true);
                    }
                }
            }
            catch { /* best effort, same as Python launcher */ }
        }
        return outDir;
    }

    public static string OfflineUuid(string name)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x30);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        string h = Convert.ToHexString(hash).ToLowerInvariant();
        return $"{h[..8]}-{h[8..12]}-{h[12..16]}-{h[16..20]}-{h[20..32]}";
    }

    // ------------------------------------------------------------------ launch
    public static GameHandle Launch(string nickname, int ramMb, string? quickPlayKind = null, string? quickPlayValue = null, string? gc = "zgc")
    {
        if (!Regex.IsMatch(nickname, "^[A-Za-z0-9_]{3,16}$"))
            throw new ArgumentException("Ник: 3–16 символов, только латиница, цифры и «_».");
        if (!Directory.Exists(GameDir)) throw new DirectoryNotFoundException("Нет папки игры: " + GameDir);
        var cmd = BuildCommand(nickname, ramMb, quickPlayKind, quickPlayValue, gc);
        Directory.CreateDirectory(LogsDir);
        var psi = new ProcessStartInfo
        {
            FileName = cmd[0],
            WorkingDirectory = GameDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
        };
        foreach (var a in cmd.Skip(1)) psi.ArgumentList.Add(a);
        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        if (!proc.Start()) throw new InvalidOperationException("Не удалось запустить Java");
        try
        {
            Directory.CreateDirectory(Path.Combine(Root, "reports"));
            File.WriteAllText(Path.Combine(Root, "reports", "last_launch_command.txt"),
                string.Join(" ", cmd.Select(a => a.Contains(' ') ? "\"" + a + "\"" : a)), Encoding.UTF8);
        }
        catch { }
        return new GameHandle(proc, Path.Combine(LogsDir, "latest.log"));
    }

    // ------------------------------------------------------------------ misc
    public static int ModCount()
    {
        string mods = Path.Combine(GameDir, "mods");
        return Directory.Exists(mods) ? Directory.EnumerateFiles(mods, "*.jar").Count() : 0;
    }

    /// <summary>Add the winter resource packs to game/options.txt (called once before first launch
    /// so a previous game session cannot overwrite the list on exit).</summary>
    public static void EnsureResourcePacks(IEnumerable<string> packIds)
    {
        string p = Path.Combine(GameDir, "options.txt");
        if (!File.Exists(p)) return;
        var lines = File.ReadAllLines(p, Encoding.UTF8).ToList();
        int idx = lines.FindIndex(l => l.StartsWith("resourcePacks:", StringComparison.Ordinal));
        var current = new List<string>();
        if (idx >= 0)
        {
            string raw = lines[idx]["resourcePacks:".Length..];
            try { current = JsonSerializer.Deserialize<List<string>>(raw) ?? new List<string>(); }
            catch { current = new List<string>(); }
        }
        bool changed = false;
        foreach (var id in packIds)
            if (!current.Contains(id)) { current.Add(id); changed = true; }
        string val = "resourcePacks:" + JsonSerializer.Serialize(current);
        if (idx >= 0)
        {
            if (lines[idx] != val) { lines[idx] = val; changed = true; }
        }
        else { lines.Add(val); changed = true; }
        int iidx = lines.FindIndex(l => l.StartsWith("incompatibleResourcePacks:", StringComparison.Ordinal));
        if (iidx >= 0 && lines[iidx] != "incompatibleResourcePacks:[]")
        {
            lines[iidx] = "incompatibleResourcePacks:[]";
            changed = true;
        }
        if (changed) File.WriteAllLines(p, lines, new UTF8Encoding(false));
    }

    public static (string host, int port) ParseEndpoint(string? text)
    {
        string s = (text ?? "").Trim().Trim('"', '\'', '<', '>');
        s = Regex.Replace(s, "^[a-zA-Z][a-zA-Z0-9+.\\-]*://", "");
        s = s.Split('/')[0].StripWhitespace();
        var m = Regex.Match(s, "^([A-Za-z0-9_.\\-]+):(\\d{1,5})$");
        if (!m.Success) throw new FormatException("Формат: host:port (например, tunn3l.sh:16010)");
        int port = int.Parse(m.Groups[2].Value);
        if (port < 1 || port > 65535) throw new FormatException("Порт вне диапазона");
        return (m.Groups[1].Value, port);
    }

    private static string StripWhitespace(this string s) => s.Trim();

    public static async Task<bool> PingAsync(string host, int port, int timeoutMs = 4000)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, cts.Token);
            return client.Connected;
        }
        catch { return false; }
    }
}
