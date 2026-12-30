using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace NewYearLauncher.Core;

public sealed record PackAsset(string Name, string Sha256, long Size);

public sealed record PackManifest(string Version, long InstallSize, List<PackAsset> Files);

public sealed record PackProgress(string Status, double Fraction, bool Indeterminate = false);

/// <summary>
/// Thin-installer support: the launcher executable only contains the UI and the downloader.
/// game/ and runtime/ are fetched as archives from GitHub Releases on the first run.
/// </summary>
public static class PackInstaller
{
    public const string DefaultOwner = "BlackTea702";
    public const string DefaultRepo = "newyear-factory";
    public const string DownloadDirName = ".ny-download";

    private static string BaseUrl
    {
        get
        {
            var custom = Environment.GetEnvironmentVariable("NEWYEAR_PACK_BASE");
            if (!string.IsNullOrWhiteSpace(custom)) return custom.TrimEnd('/');
            return $"https://github.com/{DefaultOwner}/{DefaultRepo}/releases/latest/download";
        }
    }

    private static string ManifestUrl => BaseUrl + "/manifest.json";

    public static bool IsInstalled(string root)
    {
        // A leftover .ny-download means a previous attempt was interrupted mid-extraction:
        // never treat that half-installed directory as a working game.
        if (Directory.Exists(Path.Combine(root, DownloadDirName))) return false;
        return Directory.Exists(Path.Combine(root, "runtime", "jre")) &&
               Directory.Exists(Path.Combine(root, "runtime", "minecraft", "versions")) &&
               Directory.Exists(Path.Combine(root, "game", "mods"));
    }

    public static async Task InstallAsync(string root, IProgress<PackProgress> progress, CancellationToken ct)
    {
        root = Path.GetFullPath(root);
        Directory.CreateDirectory(root);
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        using var http = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("NewYearLauncher/1.1");

        progress.Report(new("Получаю список файлов с GitHub…", 0, true));
        using (var manifestResponse = await http.GetAsync(ManifestUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            manifestResponse.EnsureSuccessStatusCode();
            await using var manifestStream = await manifestResponse.Content.ReadAsStreamAsync(ct);
            var manifest = await JsonSerializer.DeserializeAsync<PackManifest>(manifestStream, options, ct)
                           ?? throw new InvalidDataException("Пустой manifest.json с GitHub.");
            if (manifest.Files == null || manifest.Files.Count == 0)
                throw new InvalidDataException("В manifest.json нет файлов сборки.");
            foreach (var asset in manifest.Files)
            {
                if (string.IsNullOrWhiteSpace(asset.Name) ||
                    asset.Name.IndexOfAny(new[] { '/', '\\' }) >= 0 ||
                    asset.Name is "." or "..")
                    throw new InvalidDataException("Некорректное имя файла в manifest.json: " + asset.Name);
                if (asset.Size <= 0 || string.IsNullOrWhiteSpace(asset.Sha256))
                    throw new InvalidDataException("Некорректные параметры файла в manifest.json: " + asset.Name);
            }

            long totalDownload = manifest.Files.Sum(f => f.Size);
            long needed = totalDownload + Math.Max(0, manifest.InstallSize);
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(root) ?? root);
                if (drive.AvailableFreeSpace > 0 && drive.AvailableFreeSpace < needed)
                    throw new IOException(
                        $"Недостаточно места на диске {drive.Name}: нужно около {FormatSize(needed)}, свободно {FormatSize(drive.AvailableFreeSpace)}.");
            }
            catch (ArgumentException) { /* unavailable drive info: let extraction report the real error */ }

            string downloadDir = Path.Combine(root, DownloadDirName);
            Directory.CreateDirectory(downloadDir);
            bool preserveSaves = Directory.Exists(Path.Combine(root, "game", "saves"));
            long completed = 0;
            foreach (var asset in manifest.Files)
            {
                ct.ThrowIfCancellationRequested();
                string part = Path.Combine(downloadDir, asset.Name + ".part");
                string url = BaseUrl + "/" + Uri.EscapeDataString(asset.Name);
                await DownloadAndVerifyAsync(http, url, part, asset, completed, totalDownload, progress, ct);
                progress.Report(new($"Распаковываю {asset.Name}…", completed / (double)totalDownload, true));
                ExtractArchive(part, root, preserveSaves);
                completed += asset.Size;
                progress.Report(new($"Готово: {asset.Name}", completed / (double)totalDownload, false));
                try { File.Delete(part); } catch { }
            }
            try { Directory.Delete(downloadDir, true); } catch { }
            try
            {
                File.WriteAllText(Path.Combine(root, "pack-installed.json"),
                    JsonSerializer.Serialize(new
                    {
                        version = manifest.Version,
                        installedAtUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                        files = manifest.Files,
                    }, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
            progress.Report(new("Сборка загружена. Запускаю лаунчер…", 1, false));
        }
    }

    private static async Task DownloadAndVerifyAsync(HttpClient http, string url, string part, PackAsset asset,
        long completedBefore, long totalDownload, IProgress<PackProgress> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long existing = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (existing > asset.Size) { File.Delete(part); existing = 0; }

        if (existing < asset.Size)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (existing > 0) request.Headers.Range = new RangeHeaderValue(existing, null);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            bool append = false;
            if (existing > 0 && response.StatusCode == HttpStatusCode.PartialContent)
            {
                append = true;
            }
            else if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                existing = asset.Size;
            }
            else
            {
                response.EnsureSuccessStatusCode();
                if (existing > 0)
                {
                    // The CDN answered with the full file instead of a range: restart this asset.
                    existing = 0;
                }
            }
            if (existing < asset.Size)
            {
                await using var input = await response.Content.ReadAsStreamAsync(ct);
                await using var output = new FileStream(part, append ? FileMode.Append : FileMode.Create,
                    FileAccess.Write, FileShare.None, 131072, useAsync: true);
                long current = existing;
                var buffer = new byte[131072];
                var lastReport = Environment.TickCount64;
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    current += read;
                    long now = Environment.TickCount64;
                    if (now - lastReport >= 200 || current >= asset.Size)
                    {
                        lastReport = now;
                        double done = (completedBefore + Math.Min(current, asset.Size)) /
                                      (double)Math.Max(1, totalDownload);
                        progress.Report(new(
                            $"Скачиваю {asset.Name} — {FormatSize(current)} из {FormatSize(asset.Size)}",
                            done, false));
                    }
                }
            }
        }

        long actualSize = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (actualSize != asset.Size)
            throw new IOException($"{asset.Name}: ожидалось {asset.Size} байт, получено {actualSize}.");

        progress.Report(new($"Проверяю {asset.Name}…", completedBefore / (double)Math.Max(1, totalDownload), true));
        string hash;
        await using (var stream = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, useAsync: true))
        {
            var digest = await SHA256.HashDataAsync(stream, ct);
            hash = Convert.ToHexString(digest);
        }
        if (!string.Equals(hash, asset.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(part); } catch { }
            throw new InvalidDataException($"{asset.Name}: контрольная сумма SHA-256 не совпала. Файл удалён, нажми «Повторить».");
        }
    }

    private static void ExtractArchive(string zipPath, string root, bool preserveSaves)
    {
        string rootFull = Path.GetFullPath(root);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar)) rootFull += Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            string relative = entry.FullName.Replace('\\', '/');
            if (string.IsNullOrEmpty(relative)) continue;
            if (preserveSaves && relative.StartsWith("game/saves/", StringComparison.OrdinalIgnoreCase))
                continue;
            string target = Path.GetFullPath(Path.Combine(rootFull,
                relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Архив содержит путь за пределами папки установки: " + relative);
            if (relative.EndsWith('/'))
            {
                Directory.CreateDirectory(target);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1L << 30) return (bytes / (double)(1L << 30)).ToString("0.00", CultureInfo.InvariantCulture) + " ГБ";
        if (bytes >= 1L << 20) return (bytes / (double)(1L << 20)).ToString("0.0", CultureInfo.InvariantCulture) + " МБ";
        if (bytes >= 1L << 10) return (bytes / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " КБ";
        return bytes + " Б";
    }
}
