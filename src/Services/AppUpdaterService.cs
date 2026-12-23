using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PocketShelf.Services;

public sealed class AppUpdateManifest
{
    public string Version { get; set; } = "";
    public string BuildId { get; set; } = "";
    public string BuildUtc { get; set; } = "";
    public string Tag { get; set; } = "";
    public string LinuxAssetName { get; set; } = "";
    public string LinuxSha256 { get; set; } = "";
    public long LinuxSizeBytes { get; set; }
    public string WindowsAssetName { get; set; } = "";
    public string WindowsSha256 { get; set; } = "";
    public long WindowsSizeBytes { get; set; }
    public string Notes { get; set; } = "";
}

public sealed class AppUpdateCheckResult
{
    public bool UpdateAvailable { get; set; }
    public AppUpdateManifest? Manifest { get; set; }
    public string DownloadUrl { get; set; } = "";
    public string AssetName { get; set; } = "";
    public string ReleasePageUrl { get; set; } = "";
    public string ExpectedSha256 { get; set; } = "";
    public long ExpectedSizeBytes { get; set; }
    public string Message { get; set; } = "";
}

public sealed class AppInstallUpdateResult
{
    public bool ShouldExitForSwap { get; set; }
    public string? LinuxLaunchPath { get; set; }
}

public sealed class AppUpdaterService : IDisposable
{
    public const string DefaultGitHubRepo = "sheeshfr/Pocket-Stacks";
    public const string ManifestAssetName = "pocketshelf-manifest.json";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    private readonly HttpClient _apiHttp;
    private readonly HttpClient _dlHttp;

    public AppUpdaterService()
    {
        _apiHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        _apiHttp.DefaultRequestHeaders.UserAgent.ParseAdd("PocketShelf-Updater/1.0");
        _apiHttp.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = DecompressionMethods.All
        };
        _dlHttp = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        _dlHttp.DefaultRequestHeaders.UserAgent.ParseAdd("PocketShelf-Updater/1.0");
    }

    public async Task<AppUpdateCheckResult> CheckForUpdateAsync(
        PocketBuildInfo current,
        CancellationToken ct = default,
        string? repoOverride = null)
    {
        string repo = string.IsNullOrWhiteSpace(repoOverride) ? DefaultGitHubRepo : repoOverride.Trim();
        bool isWin = OperatingSystem.IsWindows();

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

            JsonDocument? releaseDoc = null;
            HttpStatusCode? lastStatus = null;

            using (var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases/latest"))
            using (HttpResponseMessage resp = await _apiHttp.SendAsync(req, timeoutCts.Token).ConfigureAwait(false))
            {
                lastStatus = resp.StatusCode;
                if (resp.IsSuccessStatusCode)
                {
                    await using Stream s = await resp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
                    releaseDoc = await JsonDocument.ParseAsync(s, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
                }
            }

            if (releaseDoc is null && lastStatus == HttpStatusCode.NotFound)
            {
                using var listReq = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases?per_page=5");
                using HttpResponseMessage listResp = await _apiHttp.SendAsync(listReq, timeoutCts.Token).ConfigureAwait(false);
                lastStatus = listResp.StatusCode;
                if (listResp.IsSuccessStatusCode)
                {
                    await using Stream s = await listResp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
                    using JsonDocument listDoc = await JsonDocument.ParseAsync(s, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
                    if (listDoc.RootElement.ValueKind == JsonValueKind.Array && listDoc.RootElement.GetArrayLength() > 0)
                    {
                        releaseDoc = JsonDocument.Parse(listDoc.RootElement[0].GetRawText());
                    }
                }
            }

            if (releaseDoc is null)
            {
                string msg = lastStatus switch
                {
                    HttpStatusCode.NotFound => "No published releases found on GitHub yet.",
                    HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => "GitHub update check rate-limited — try again shortly.",
                    _ => $"Unable to reach GitHub Releases ({(int?)lastStatus ?? 0})."
                };
                return new AppUpdateCheckResult { UpdateAvailable = false, Message = msg };
            }

            using (releaseDoc)
            {
                JsonElement root = releaseDoc.RootElement;
                string relTag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "") : "";
                string htmlUrl = root.TryGetProperty("html_url", out var htmlEl) ? (htmlEl.GetString() ?? $"https://github.com/{repo}/releases") : $"https://github.com/{repo}/releases";
                string publishedAt = root.TryGetProperty("published_at", out var pubEl) ? (pubEl.GetString() ?? "") : "";

                if (!root.TryGetProperty("assets", out var assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
                {
                    return new AppUpdateCheckResult
                    {
                        UpdateAvailable = false,
                        ReleasePageUrl = htmlUrl,
                        Message = $"Up to date ({AppVersionInfo.FormatDisplay(current.Version)})."
                    };
                }

                string? manifestUrl = null;
                foreach (JsonElement asset in assetsEl.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                    if (string.Equals(name, ManifestAssetName, StringComparison.OrdinalIgnoreCase))
                    {
                        manifestUrl = asset.TryGetProperty("browser_download_url", out var uEl) ? uEl.GetString() : null;
                        break;
                    }
                }

                AppUpdateManifest? manifest = null;
                if (!string.IsNullOrWhiteSpace(manifestUrl))
                {
                    try
                    {
                        using HttpResponseMessage mResp = await _dlHttp.GetAsync(manifestUrl, timeoutCts.Token).ConfigureAwait(false);
                        if (mResp.IsSuccessStatusCode)
                        {
                            await using Stream ms = await mResp.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
                            manifest = await JsonSerializer.DeserializeAsync<AppUpdateManifest>(ms, JsonOpts, timeoutCts.Token).ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                        // Fall back to release metadata below
                    }
                }

                string? hintName = isWin ? manifest?.WindowsAssetName : manifest?.LinuxAssetName;
                string suffix = isWin ? "-win-x64.zip" : "-linux-x64.tar.gz";

                JsonElement? matched = null;
                foreach (JsonElement asset in assetsEl.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                    if (!string.IsNullOrWhiteSpace(hintName) && string.Equals(name, hintName, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = asset;
                        break;
                    }
                    if (matched is null && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    {
                        matched = asset;
                    }
                }

                if (matched is null)
                {
                    return new AppUpdateCheckResult
                    {
                        UpdateAvailable = false,
                        ReleasePageUrl = htmlUrl,
                        Message = $"Release {relTag} has no {(isWin ? "Windows" : "Linux")} package attached."
                    };
                }

                JsonElement pkg = matched.Value;
                string pkgName = pkg.TryGetProperty("name", out var pnEl) ? (pnEl.GetString() ?? "") : "";
                string pkgUrl = pkg.TryGetProperty("browser_download_url", out var puEl) ? (puEl.GetString() ?? "") : "";
                long pkgSize = pkg.TryGetProperty("size", out var psEl) ? psEl.GetInt64() : 0;
                string updatedAt = pkg.TryGetProperty("updated_at", out var puaEl) ? (puaEl.GetString() ?? publishedAt) : publishedAt;
                long assetId = pkg.TryGetProperty("id", out var pidEl) ? pidEl.GetInt64() : 0;

                if (manifest is null || string.IsNullOrWhiteSpace(manifest.Version))
                {
                    string cleanedVer = relTag.Trim().TrimStart('v', 'V');
                    manifest = new AppUpdateManifest
                    {
                        Version = cleanedVer,
                        BuildId = $"gh-{assetId}",
                        BuildUtc = updatedAt,
                        Tag = relTag,
                        WindowsAssetName = isWin ? pkgName : "",
                        LinuxAssetName = !isWin ? pkgName : "",
                        WindowsSizeBytes = isWin ? pkgSize : 0,
                        LinuxSizeBytes = !isWin ? pkgSize : 0
                    };
                }
                else if (string.IsNullOrWhiteSpace(manifest.BuildId))
                {
                    manifest.BuildId = $"gh-{assetId}";
                }

                if (!IsNewerBuild(manifest, current))
                {
                    return new AppUpdateCheckResult
                    {
                        UpdateAvailable = false,
                        Manifest = manifest,
                        ReleasePageUrl = htmlUrl,
                        Message = $"Up to date ({AppVersionInfo.FormatDisplay(current.Version)})."
                    };
                }

                string expectedSha = isWin ? manifest.WindowsSha256 : manifest.LinuxSha256;
                long expectedSize = (isWin ? manifest.WindowsSizeBytes : manifest.LinuxSizeBytes) > 0
                    ? (isWin ? manifest.WindowsSizeBytes : manifest.LinuxSizeBytes)
                    : pkgSize;

                return new AppUpdateCheckResult
                {
                    UpdateAvailable = true,
                    Manifest = manifest,
                    DownloadUrl = pkgUrl,
                    AssetName = pkgName,
                    ReleasePageUrl = htmlUrl,
                    ExpectedSha256 = expectedSha,
                    ExpectedSizeBytes = expectedSize,
                    Message = $"Update available: {AppVersionInfo.FormatDisplay(manifest.Version)}"
                };
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new AppUpdateCheckResult
            {
                UpdateAvailable = false,
                Message = $"Update check failed: {ex.Message}"
            };
        }
    }

    public static bool IsNewerBuild(AppUpdateManifest candidate, PocketBuildInfo current)
    {
        if (candidate is null) return false;

        if (!string.IsNullOrWhiteSpace(candidate.Version) && !string.IsNullOrWhiteSpace(current.Version))
        {
            int cmp = AppVersionInfo.CompareVersions(candidate.Version, current.Version);
            if (cmp < 0) return false;
            if (cmp > 0) return true;
        }

        if (string.IsNullOrWhiteSpace(current.BuildId) ||
            string.Equals(current.BuildId, "dev", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(candidate.BuildId, current.BuildId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (DateTimeOffset.TryParse(candidate.BuildUtc, out DateTimeOffset candTime) &&
            DateTimeOffset.TryParse(current.BuildUtc, out DateTimeOffset curTime))
        {
            return candTime > curTime;
        }

        return false;
    }

    public async Task<AppInstallUpdateResult> DownloadAndInstallAsync(
        AppUpdateCheckResult candidate,
        Action<string, double>? onProgress = null,
        CancellationToken ct = default)
    {
        if (candidate.Manifest is null || string.IsNullOrWhiteSpace(candidate.DownloadUrl))
            throw new InvalidOperationException("No update package metadata available.");

        string appDir = Path.GetFullPath(AppContext.BaseDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string stageDir = Path.Combine(Path.GetTempPath(), $"pocketshelf_update_{Guid.NewGuid():N}");
        string extractDir = Path.Combine(stageDir, "extracted");
        Directory.CreateDirectory(extractDir);

        string safeAsset = Path.GetFileName(
            string.IsNullOrWhiteSpace(candidate.AssetName)
                ? (OperatingSystem.IsWindows() ? "PocketShelf-win-x64.zip" : "PocketShelf-linux-x64.tar.gz")
                : candidate.AssetName);
        string archivePath = Path.Combine(stageDir, safeAsset);

        try
        {
            string verDisplay = AppVersionInfo.FormatDisplay(candidate.Manifest.Version);
            onProgress?.Invoke($"Downloading Pocket Stacks {verDisplay}…", 2.0);

            using (HttpResponseMessage resp = await _dlHttp.GetAsync(candidate.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? candidate.ExpectedSizeBytes;

                await using Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fs = new FileStream(archivePath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true);
                byte[] buffer = new byte[128 * 1024];
                long done = 0;
                var sw = Stopwatch.StartNew();
                long lastReportMs = -150;
                long lastBytes = 0;
                double smoothedBps = 0;
                int read;
                while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    done += read;
                    long nowMs = sw.ElapsedMilliseconds;
                    if (nowMs - lastReportMs >= 150)
                    {
                        double dtSec = Math.Max(0.001, (nowMs - lastReportMs) / 1000.0);
                        double instBps = lastReportMs < 0
                            ? (done / Math.Max(0.05, sw.Elapsed.TotalSeconds))
                            : ((done - lastBytes) / dtSec);
                        smoothedBps = smoothedBps <= 0 ? instBps : (smoothedBps * 0.65 + instBps * 0.35);
                        lastReportMs = nowMs;
                        lastBytes = done;

                        double pct = total > 0 ? Math.Clamp((double)done / total * 75.0, 2.0, 75.0) : 35.0;
                        string speed = smoothedBps > 1024 ? $" ({FormatSpeed(smoothedBps)})" : "";
                        int dispPct = total > 0 ? (int)Math.Clamp((double)done / total * 100.0, 0, 100) : 0;
                        onProgress?.Invoke($"Downloading {verDisplay}: {dispPct}%{speed}", pct);
                    }
                }
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(candidate.ExpectedSha256))
            {
                onProgress?.Invoke("Verifying SHA-256 checksum…", 78.0);
                string actualSha = await ComputeSha256Async(archivePath, ct).ConfigureAwait(false);
                if (!string.Equals(actualSha, candidate.ExpectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Update checksum mismatch: expected {candidate.ExpectedSha256}, got {actualSha}.");
            }

            onProgress?.Invoke("Extracting update package…", 84.0);
            string payloadDir = await ExtractAndLocatePayloadAsync(archivePath, extractDir, ct).ConfigureAwait(false);

            string payloadBuildInfo = Path.Combine(payloadDir, "build_info.json");
            if (!File.Exists(payloadBuildInfo))
            {
                var info = new PocketBuildInfo
                {
                    Version = candidate.Manifest.Version,
                    BuildId = candidate.Manifest.BuildId,
                    BuildUtc = candidate.Manifest.BuildUtc,
                    Tag = candidate.Manifest.Tag
                };
                await File.WriteAllTextAsync(payloadBuildInfo, JsonSerializer.Serialize(info, JsonOpts), ct).ConfigureAwait(false);
            }

            if (!OperatingSystem.IsWindows())
            {
                onProgress?.Invoke("Applying update files…", 94.0);
                ApplyLinuxPayloadAtomically(payloadDir, appDir);
                try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }

                string launchSh = Path.Combine(appDir, "launch_pocketshelf.sh");
                string parentLaunchSh = Path.GetFullPath(Path.Combine(appDir, "..", "launch_linux.sh"));
                string launchExe = Path.Combine(appDir, "PocketShelf");
                string launchCmd = File.Exists(launchSh)
                    ? launchSh
                    : (File.Exists(parentLaunchSh) ? parentLaunchSh : launchExe);

                onProgress?.Invoke("Restarting Pocket Stacks…", 100.0);
                SpawnLinuxRelaunch(launchCmd, appDir);
                return new AppInstallUpdateResult { ShouldExitForSwap = true, LinuxLaunchPath = launchCmd };
            }

            onProgress?.Invoke("Applying update and restarting…", 100.0);
            SpawnWindowsSwapper(payloadDir, appDir, stageDir);
            return new AppInstallUpdateResult { ShouldExitForSwap = true };
        }
        catch
        {
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
            throw;
        }
    }

    private static async Task<string> ExtractAndLocatePayloadAsync(string archivePath, string extractDir, CancellationToken ct)
    {
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using ZipArchive archive = ZipFile.OpenRead(archivePath);
            string fullExtractDir = Path.GetFullPath(extractDir);
            string rootWithSep = fullExtractDir.EndsWith(Path.DirectorySeparatorChar)
                ? fullExtractDir
                : fullExtractDir + Path.DirectorySeparatorChar;

            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                string destPath = Path.GetFullPath(Path.Combine(fullExtractDir, entry.FullName));
                if (!destPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(destPath, fullExtractDir, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Zip entry escapes destination directory: {entry.FullName}");
                }

                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(destPath);
                }
                else
                {
                    string? dir = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                    entry.ExtractToFile(destPath, overwrite: true);
                }
            }
        }
        else if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
                 archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            var psi = new ProcessStartInfo("tar")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-xzf");
            psi.ArgumentList.Add(archivePath);
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(extractDir);

            using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start tar.");
            string err = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"tar extraction failed (exit {proc.ExitCode}): {err}");
        }
        else
        {
            throw new InvalidDataException($"Unsupported update archive: {Path.GetFileName(archivePath)}");
        }

        string exeName = OperatingSystem.IsWindows() ? "PocketShelf.exe" : "PocketShelf";
        if (File.Exists(Path.Combine(extractDir, exeName)))
            return extractDir;

        foreach (string sub in Directory.EnumerateDirectories(extractDir))
        {
            if (File.Exists(Path.Combine(sub, exeName)))
                return sub;
        }

        throw new InvalidDataException($"Update archive did not contain '{exeName}'.");
    }

    private static void ApplyLinuxPayloadAtomically(string payloadDir, string appDir)
    {
        if (OperatingSystem.IsWindows()) return;

        string fullAppDir = Path.GetFullPath(appDir);
        string appRootWithSep = fullAppDir.EndsWith('/') ? fullAppDir : fullAppDir + "/";

        foreach (string srcFile in Directory.EnumerateFiles(payloadDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(payloadDir, srcFile);
            string destPath = Path.GetFullPath(Path.Combine(fullAppDir, rel));
            if (!destPath.StartsWith(appRootWithSep, StringComparison.Ordinal))
                throw new InvalidDataException($"Refusing to write outside install dir: {rel}");

            // Never touch portable library data even if present
            if (rel.StartsWith("library/", StringComparison.OrdinalIgnoreCase) ||
                rel.StartsWith($"library{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                continue;

            string? destParent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrWhiteSpace(destParent))
                Directory.CreateDirectory(destParent);

            string tmpDest = $"{destPath}.upd_tmp.{Guid.NewGuid():N}";
            try
            {
                File.Copy(srcFile, tmpDest, overwrite: true);
                string fileName = Path.GetFileName(destPath);
                bool exec = string.Equals(fileName, "PocketShelf", StringComparison.Ordinal) ||
                            fileName.EndsWith(".sh", StringComparison.OrdinalIgnoreCase) ||
                            fileName.EndsWith(".desktop", StringComparison.OrdinalIgnoreCase) ||
                            fileName.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ||
                            fileName.Contains(".so.", StringComparison.OrdinalIgnoreCase);
                if (exec)
                {
                    try
                    {
                        File.SetUnixFileMode(tmpDest,
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                    }
                    catch { }
                }
                File.Move(tmpDest, destPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmpDest)) File.Delete(tmpDest); } catch { }
                throw;
            }
        }
    }

    private static void SpawnLinuxRelaunch(string launchCmd, string appDir)
    {
        var psi = new ProcessStartInfo("/bin/bash")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = appDir
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add($"sleep 0.6; nohup '{EscapeSh(launchCmd)}' >/dev/null 2>&1 &");
        Process.Start(psi);
    }

    private static void SpawnWindowsSwapper(string payloadDir, string appDir, string stageDir)
    {
        int pid = Environment.ProcessId;
        string scriptPath = Path.Combine(stageDir, "apply_update.ps1");
        string psContent = $@"param()
$ErrorActionPreference = 'SilentlyContinue'
$TargetPid = {pid}
$SrcDir = '{EscapePs(payloadDir)}'
$AppDir = '{EscapePs(appDir)}'
$StageDir = '{EscapePs(stageDir)}'

for ($i = 0; $i -lt 20; $i++) {{
    $p = Get-Process -Id $TargetPid -ErrorAction SilentlyContinue
    if (-not $p) {{ break }}
    Start-Sleep -Milliseconds 250
}}
if (Get-Process -Id $TargetPid -ErrorAction SilentlyContinue) {{
    Stop-Process -Id $TargetPid -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 400
}}
Start-Sleep -Milliseconds 300

for ($attempt = 0; $attempt -lt 6; $attempt++) {{
    try {{
        Get-ChildItem -Path $SrcDir -Force | Where-Object {{ $_.Name -ne 'library' }} | ForEach-Object {{
            Copy-Item -Path $_.FullName -Destination $AppDir -Recurse -Force -ErrorAction Stop
        }}
        break
    }} catch {{
        Start-Sleep -Milliseconds 500
    }}
}}

$exe = Join-Path $AppDir 'PocketShelf.exe'
if (Test-Path $exe) {{
    Start-Process -FilePath $exe -WorkingDirectory $AppDir
}}
Start-Sleep -Milliseconds 300
Remove-Item -Path $StageDir -Recurse -Force -ErrorAction SilentlyContinue
";
        File.WriteAllText(scriptPath, psContent, Encoding.UTF8);

        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath()
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-WindowStyle");
        psi.ArgumentList.Add("Hidden");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(scriptPath);
        Process.Start(psi);
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using FileStream fs = File.OpenRead(filePath);
        byte[] hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string EscapePs(string v) => v.Replace("'", "''");
    private static string EscapeSh(string v) => v.Replace("'", "'\"'\"'");

    private static string FormatSpeed(double bps)
        => bps >= 1024.0 * 1024.0 ? $"{bps / (1024.0 * 1024.0):0.0} MB/s"
         : bps >= 1024.0 ? $"{bps / 1024.0:0} KB/s"
         : $"{bps:0} B/s";

    public void Dispose()
    {
        _apiHttp.Dispose();
        _dlHttp.Dispose();
    }
}
