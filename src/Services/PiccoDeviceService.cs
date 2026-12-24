using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SkiaSharp;

namespace PocketShelf.Services;

public sealed record PiccoDriveInfo(
    string RootPath,
    string Letter,
    string Label,
    long TotalBytes,
    long FreeBytes
)
{
    public override string ToString()
        => !string.IsNullOrWhiteSpace(Letter) && Letter.Length == 1 && char.IsAsciiLetter(Letter[0])
            ? $"{Label} ({Letter}:)"
            : $"{Label} ({RootPath})";
}

public sealed record PiccoBookEntry(
    string Filename,
    string Format,
    long SizeBytes,
    string Title,
    string Author,
    double ProgressPercent,
    bool HasCover,
    bool HasCache,
    string BookKey,
    string Uid,
    DateTime AddedUtc = default
);

public sealed record PiccoWallpaperEntry(
    string Filename,
    long SizeBytes,
    bool IsActiveSleep,
    bool IsActiveReaderSleep = false,
    bool IsActivePowerOff = false
);

public sealed record PiccoFontEntry(
    string Filename,
    long SizeBytes,
    bool Recommended = false,
    string? FullPath = null
);

public sealed record PiccoScreenshotEntry(
    string Filename,
    long SizeBytes
);

public sealed record PiccoReadingStats(
    string Uid,
    string TodayDate,
    int TodayActiveSeconds,
    int WeekActiveSeconds,
    int TotalPageTurns,
    int StreakDays,
    int ReadingCount,
    int[] HourlySeconds
);

public enum SleepWallpaperTarget
{
    Menu,
    Book,
    Both,
    PowerOff,
    SleepAndPowerOff
}

public sealed record DeviceHygieneResult(int PrunedRecentCount, int UpdatedRecentTitles, bool InvalidatedIndex);

public sealed class PiccoSettingsBundle
{
    public int SleepScreenCoverMode { get; set; }
    public string SleepWallpaperPath { get; set; } = "";
    public string ReaderSleepWallpaperPath { get; set; } = "";
    public string PowerOffWallpaperPath { get; set; } = "";
    public int RefreshFrequency { get; set; } = 3;
    public int SleepTimeout { get; set; } = 2;
    public int StatusBarTitle { get; set; } = 1;
    public int HideBatteryPercentage { get; set; } = 1;
    public int StatusBarBattery { get; set; } = 1;
    public int StatusBarBookProgressPercentage { get; set; } = 1;
    public int StatusBarChapterPageCount { get; set; } = 1;
    public int StatusBarProgressBar { get; set; } = 2;

    public int FontSize { get; set; } = 19;
    public int EmboldenLevel { get; set; } = 2;
    public int LineHeight { get; set; } = 2;
    public int ParagraphSpacing { get; set; } = 2;
    public int ParagraphAlignment { get; set; }
    public int ScreenMargin { get; set; } = 2;
    public bool HyphenationEnabled { get; set; } = true;
    public bool TextAntiAliasing { get; set; }
    public bool IndentEnabled { get; set; } = true;
    public bool EnableReaderStatusBar { get; set; } = true;
    public bool TouchPageTurn { get; set; } = true;
    public bool NightMode { get; set; }
    public string CustomFontPath { get; set; } = "";
}

public sealed record PiccoDevicePayload(
    List<PiccoBookEntry> Books,
    Dictionary<string, byte[]> BookCoverPngs,
    List<PiccoWallpaperEntry> Wallpapers,
    Dictionary<string, byte[]> WallpaperPngs,
    List<PiccoFontEntry> DeviceFonts,
    List<PiccoFontEntry> WindowsFonts,
    List<PiccoScreenshotEntry> Screenshots,
    Dictionary<string, byte[]> ScreenshotPngs,
    PiccoReadingStats Stats,
    PiccoSettingsBundle Settings
);

public sealed class PiccoDeviceService
{
    private static List<PiccoFontEntry>? _cachedWinFonts;
    private static readonly object _winFontsLock = new();
    private static readonly string[] PreferredWinFonts =
    {
        "georgia.ttf", "georgiab.ttf", "georgiai.ttf", "georgiaz.ttf",
        "palab.ttf", "pala.ttf", "palai.ttf", "bkant.ttf",
        "times.ttf", "timesbd.ttf", "consola.ttf", "arial.ttf",
        "segoeui.ttf", "cambria.ttc", "calibri.ttf", "gara.ttf"
    };

    private static readonly HashSet<string> FontExts = new(StringComparer.OrdinalIgnoreCase) { ".ttf", ".otf", ".ttc", ".woff2" };
    private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".bmp", ".opg" };

    public bool IsDeviceRootAccessible(string? root, int timeoutMs = 1200)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        try
        {
            var probe = Task.Run(() =>
            {
                try
                {
                    if (!Directory.Exists(root)) return false;
                    return Directory.Exists(Path.Combine(root, ".onyx")) &&
                           Directory.Exists(Path.Combine(root, "books"));
                }
                catch
                {
                    return false;
                }
            });
            return probe.Wait(timeoutMs) && probe.Result;
        }
        catch
        {
            return false;
        }
    }

    private static readonly string[] PreferredLinuxFontKeywords =
    {
        "liberationserif", "dejavuserif", "notoserif", "georgia", "ebgaramond",
        "literata", "charis", "ibmplex", "lora", "merriweather", "bitter",
        "crimson", "atkinson", "lexend", "opendyslexic", "freeserif", "palatino",
        "garamond", "times", "baskerville", "source"
    };

    private static readonly string[] LinuxSystemMountPrefixes =
    {
        "/proc", "/sys", "/dev", "/boot", "/var", "/srv", "/root", "/home",
        "/snap", "/run/user", "/tmp"
    };

    public (long TotalBytes, long FreeBytes) GetDriveSpace(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return (0, 0);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var di = new DriveInfo(Path.GetPathRoot(rootPath)!);
                return (di.TotalSize, di.AvailableFreeSpace);
            }

            var direct = new DriveInfo(rootPath);
            if (direct.IsReady)
                return (direct.TotalSize, direct.AvailableFreeSpace);
        }
        catch
        {
            // Fall through to longest matching ready DriveInfo on Unix
        }

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                string norm = Path.GetFullPath(rootPath).TrimEnd('/');
                DriveInfo? best = DriveInfo.GetDrives()
                    .Where(d =>
                    {
                        try { return d.IsReady; } catch { return false; }
                    })
                    .OrderByDescending(d => d.RootDirectory.FullName.Length)
                    .FirstOrDefault(d =>
                    {
                        string dr = d.RootDirectory.FullName.TrimEnd('/');
                        return norm.Equals(dr, StringComparison.Ordinal) ||
                               (dr.Length > 0 && norm.StartsWith(dr + "/", StringComparison.Ordinal));
                    });
                if (best is not null)
                    return (best.TotalSize, best.AvailableFreeSpace);
            }
            catch
            {
                // Ignore
            }
        }
        return (0, 0);
    }

    public List<PiccoDriveInfo> DetectPiccoDrives(int probeTimeoutMs = 1200)
    {
        var drives = new List<PiccoDriveInfo>();
        if (OperatingSystem.IsWindows())
        {
            DriveInfo[] all;
            try
            {
                var listTask = Task.Run(DriveInfo.GetDrives);
                if (!listTask.Wait(probeTimeoutMs)) return drives;
                all = listTask.Result;
            }
            catch
            {
                return drives;
            }

            foreach (DriveInfo di in all)
            {
                try
                {
                    var check = Task.Run<PiccoDriveInfo?>(() =>
                    {
                        try
                        {
                            if (!di.IsReady) return null;
                            if (di.DriveType is not (DriveType.Removable or DriveType.Fixed)) return null;
                            string root = di.RootDirectory.FullName;
                            if (!Directory.Exists(Path.Combine(root, ".onyx")) || !Directory.Exists(Path.Combine(root, "books")))
                                return null;
                            string letter = root.TrimEnd('\\', ':');
                            string label = string.IsNullOrWhiteSpace(di.VolumeLabel) ? "BOOX PICCO" : di.VolumeLabel;
                            return new PiccoDriveInfo(root, letter, label, di.TotalSize, di.AvailableFreeSpace);
                        }
                        catch
                        {
                            return null;
                        }
                    });

                    if (check.Wait(probeTimeoutMs) && check.Result is PiccoDriveInfo found)
                    {
                        drives.Add(found);
                    }
                }
                catch
                {
                    // Skip inaccessible/slow drives
                }
            }
            return drives;
        }

        // Linux / macOS mount discovery
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var listTask = Task.Run(DriveInfo.GetDrives);
            if (listTask.Wait(probeTimeoutMs))
            {
                foreach (DriveInfo di in listTask.Result)
                {
                    try
                    {
                        if (!di.IsReady) continue;
                        if (di.DriveType is DriveType.Ram or DriveType.CDRom or DriveType.Network or DriveType.NoRootDirectory)
                            continue;
                        string rawRoot = di.RootDirectory.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        if (string.IsNullOrEmpty(rawRoot)) continue;
                        if (LinuxSystemMountPrefixes.Any(p => rawRoot.Equals(p, StringComparison.Ordinal) || rawRoot.StartsWith(p + "/", StringComparison.Ordinal)))
                            continue;
                        candidates.Add(rawRoot);
                    }
                    catch
                    {
                        // Skip inaccessible mount
                    }
                }
            }
        }
        catch
        {
            // Continue with directory probe
        }

        string? user = Environment.UserName;
        var mediaParents = new List<string> { "/media", "/mnt", "/Volumes" };
        if (!string.IsNullOrWhiteSpace(user))
        {
            mediaParents.Add($"/run/media/{user}");
            mediaParents.Add($"/media/{user}");
        }
        // Also scan all subdirs of /run/media in case HOME/USER differs from desktop session user
        try
        {
            if (Directory.Exists("/run/media"))
            {
                foreach (string userDir in Directory.GetDirectories("/run/media"))
                    mediaParents.Add(userDir);
            }
        }
        catch { }

        foreach (string parent in mediaParents.Distinct(StringComparer.Ordinal))
        {
            try
            {
                if (!Directory.Exists(parent)) continue;
                foreach (string sub in Directory.GetDirectories(parent))
                {
                    string norm = sub.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (!string.IsNullOrEmpty(norm))
                        candidates.Add(norm);
                }
            }
            catch
            {
                // Skip unreadable parent
            }
        }

        foreach (string root in candidates.OrderBy(c => c, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var check = Task.Run<PiccoDriveInfo?>(() =>
                {
                    try
                    {
                        if (!Directory.Exists(Path.Combine(root, ".onyx")) || !Directory.Exists(Path.Combine(root, "books")))
                            return null;
                        string label = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                        if (string.IsNullOrWhiteSpace(label)) label = "BOOX PICCO";
                        var (total, free) = GetDriveSpace(root);
                        return new PiccoDriveInfo(root, "", label, total, free);
                    }
                    catch
                    {
                        return null;
                    }
                });

                if (check.Wait(probeTimeoutMs) && check.Result is PiccoDriveInfo found)
                {
                    drives.Add(found);
                }
            }
            catch
            {
                // Skip inaccessible/slow mounts
            }
        }
        return drives;
    }

    public string FindUserDir(string root)
    {
        string onyx = Path.Combine(root, ".onyx");
        if (!Directory.Exists(onyx)) return Path.Combine(onyx, "guest");
        var candidates = Directory.GetDirectories(onyx)
            .Where(d =>
            {
                string name = Path.GetFileName(d);
                return name is not ("guest" or "covers") && Directory.Exists(Path.Combine(d, "local"));
            })
            .OrderByDescending(Directory.GetLastWriteTimeUtc)
            .ToList();
        return candidates.Count > 0 ? candidates[0] : Path.Combine(onyx, "guest");
    }

    private sealed record BookStateInfo(string BookKey, string Path, string Title, string Author, double Progress, long LastOpenedAt);

    private Dictionary<string, BookStateInfo> LoadBookStates(string root)
    {
        var map = new Dictionary<string, BookStateInfo>(StringComparer.OrdinalIgnoreCase);
        string booksDir = Path.Combine(FindUserDir(root), "local", "books");
        if (!Directory.Exists(booksDir)) return map;

        foreach (string bd in Directory.GetDirectories(booksDir))
        {
            string sf = Path.Combine(bd, "state.json");
            if (!File.Exists(sf)) continue;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(sf, Encoding.UTF8));
                JsonElement r = doc.RootElement;
                string path = r.TryGetProperty("path", out var pEl) ? (pEl.GetString() ?? "") : "";
                string title = r.TryGetProperty("title", out var tEl) ? (tEl.GetString() ?? "") : "";
                string author = r.TryGetProperty("author", out var aEl) ? (aEl.GetString() ?? "") : "";
                double prog = r.TryGetProperty("progressPercent", out var prEl) ? prEl.GetDouble() : 0.0;
                long lastOpened = r.TryGetProperty("lastOpenedAt", out var loEl) ? loEl.GetInt64() : 0L;
                var info = new BookStateInfo(Path.GetFileName(bd), path, title, author, prog, lastOpened);

                void StoreIfNewer(string key)
                {
                    if (string.IsNullOrEmpty(key)) return;
                    if (!map.TryGetValue(key, out BookStateInfo? existing)
                        || info.LastOpenedAt > existing.LastOpenedAt
                        || (info.LastOpenedAt == existing.LastOpenedAt && info.Progress > existing.Progress))
                    {
                        map[key] = info;
                    }
                }

                if (!string.IsNullOrEmpty(path))
                {
                    StoreIfNewer(path);
                    StoreIfNewer(Path.GetFileName(path));
                }
            }
            catch
            {
                // Ignore malformed state
            }
        }
        return map;
    }

    private sealed record CoverCacheEntry(string Dir, byte[] BookBinRaw, string Thumb128, string Thumb252);

    private List<CoverCacheEntry> IndexCoverCaches(string root)
    {
        var list = new List<CoverCacheEntry>();
        string cdir = Path.Combine(root, ".onyx", "covers");
        if (!Directory.Exists(cdir)) return list;
        foreach (string d in Directory.GetDirectories(cdir))
        {
            string bb = Path.Combine(d, "book.bin");
            byte[] raw = File.Exists(bb) ? File.ReadAllBytes(bb) : Array.Empty<byte>();
            list.Add(new CoverCacheEntry(
                d,
                raw,
                Path.Combine(d, "lite_cover_thumb-128x192.bin"),
                Path.Combine(d, "lite_cover_thumb-252x380.bin")
            ));
        }
        return list;
    }

    private CoverCacheEntry? MatchCoverCache(List<CoverCacheEntry> caches, string bookKey, string title, string uid)
    {
        string[] needles = new[] { bookKey, uid, title }
            .Where(n => !string.IsNullOrWhiteSpace(n) && n.Length >= 4)
            .ToArray();

        foreach (CoverCacheEntry c in caches)
        {
            foreach (string n in needles)
            {
                if (c.BookBinRaw.AsSpan().IndexOf(Encoding.UTF8.GetBytes(n)) >= 0)
                    return c;
            }
        }
        return null;
    }

    public List<PiccoBookEntry> ScanLibrary(string root)
    {
        var list = new List<PiccoBookEntry>();
        string booksDir = Path.Combine(root, "books");
        if (!Directory.Exists(booksDir)) return list;

        Dictionary<string, BookStateInfo> states = LoadBookStates(root);
        List<CoverCacheEntry> caches = IndexCoverCaches(root);

        foreach (string file in Directory.GetFiles(booksDir).OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase))
        {
            string ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext is not (".epub" or ".opub" or ".txt")) continue;
            string fname = Path.GetFileName(file);

            states.TryGetValue($"/books/{fname}", out BookStateInfo? st);
            st ??= states.GetValueOrDefault(fname);

            EpubMetaResult? epubMeta = null;
            OpubMetaResult? opubMeta = null;
            ParsedDocumentInput? docMeta = null;
            bool hasCover = false;
            if (ext == ".epub")
            {
                try
                {
                    epubMeta = PiccoFormatsService.ReadEpubMeta(file);
                    hasCover = epubMeta.CoverBytes is { Length: > 0 };
                }
                catch
                {
                    // Ignore bad EPUB
                }
            }
            else if (ext == ".opub")
            {
                opubMeta = OpubConverterService.ReadOpubMeta(file);
                hasCover = PiccoFormatsService.HasOpubCover(file);
            }
            else if (ext == ".txt")
            {
                try { docMeta = DocumentImportService.ParseTxtFile(file); }
                catch { }
            }

            string title = !string.IsNullOrWhiteSpace(st?.Title) ? st!.Title : (epubMeta?.Title ?? opubMeta?.Title ?? docMeta?.Title ?? Path.GetFileNameWithoutExtension(file));
            if (title == "book2cs.indd" && epubMeta is not null) title = epubMeta.Title;
            string author = !string.IsNullOrWhiteSpace(st?.Author) ? st!.Author : (epubMeta?.Author ?? opubMeta?.Author ?? docMeta?.Author ?? "Unknown");
            if (author == "Unknown" && epubMeta is not null && !string.IsNullOrWhiteSpace(epubMeta.Author)) author = epubMeta.Author;
            if (author == "Unknown" && opubMeta is not null && !string.IsNullOrWhiteSpace(opubMeta.Author)) author = opubMeta.Author;
            if (author == "Unknown" && docMeta is not null && !string.IsNullOrWhiteSpace(docMeta.Author)) author = docMeta.Author;

            string uid = epubMeta?.Uid ?? opubMeta?.BookId ?? docMeta?.Uid ?? "";
            string bookKey = st?.BookKey ?? "";
            CoverCacheEntry? cache = MatchCoverCache(caches, bookKey, title, uid);
            if (cache is not null && File.Exists(cache.Thumb252)) hasCover = true;

            var fi = new FileInfo(file);
            list.Add(new PiccoBookEntry(
                fname,
                ext.TrimStart('.').ToUpperInvariant(),
                fi.Length,
                title,
                author,
                st?.Progress ?? 0.0,
                hasCover,
                cache is not null,
                bookKey,
                uid,
                fi.LastWriteTimeUtc
            ));
        }

        return list;
    }

    public SKBitmap? LoadBookCoverBitmap(string root, PiccoBookEntry book)
        => LoadBookCoverBitmap(root, book, null);

    private SKBitmap? LoadBookCoverBitmap(string root, PiccoBookEntry book, List<CoverCacheEntry>? preloadedCaches)
    {
        string path = Path.Combine(root, "books", book.Filename);
        if (!File.Exists(path)) return null;

        if (book.Format == "EPUB")
        {
            try
            {
                EpubMetaResult meta = PiccoFormatsService.ReadEpubMeta(path);
                if (meta.CoverBytes is { Length: > 0 })
                {
                    SKBitmap? bmp = SKBitmap.Decode(meta.CoverBytes);
                    if (bmp is not null) return bmp;
                }
            }
            catch
            {
                // Fallback to cache
            }
        }
        else if (book.Format == "OPUB")
        {
            try
            {
                SKBitmap? opubBmp = PiccoFormatsService.ReadOpubCover(path);
                if (opubBmp is not null) return opubBmp;
            }
            catch
            {
                // Fallback to cache
            }
        }

        List<CoverCacheEntry> caches = preloadedCaches ?? IndexCoverCaches(root);
        CoverCacheEntry? cache = MatchCoverCache(caches, book.BookKey, book.Title, book.Uid);
        if (cache is not null)
        {
            foreach (string tp in new[] { cache.Thumb252, cache.Thumb128 })
            {
                if (!File.Exists(tp)) continue;
                try { return PiccoFormatsService.DecodeLiteThumb(File.ReadAllBytes(tp)); }
                catch { /* try next */ }
            }
        }
        return null;
    }

    public (List<PiccoBookEntry> Books, Dictionary<string, byte[]> CoverPngs) LoadLibraryWithCovers(string root, CancellationToken ct = default)
    {
        var books = ScanLibrary(root);
        ct.ThrowIfCancellationRequested();
        var caches = IndexCoverCaches(root);
        var pngs = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (PiccoBookEntry book in books)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using SKBitmap? cov = LoadBookCoverBitmap(root, book, caches);
                if (cov is not null)
                {
                    pngs[book.Filename] = PiccoFormatsService.ToPngBytes(cov);
                }
            }
            catch
            {
                // Skip unreadable cover
            }
        }
        return (books, pngs);
    }

    public (List<PiccoWallpaperEntry> Wallpapers, Dictionary<string, byte[]> Pngs) LoadWallpapersWithPreviews(string root, CancellationToken ct = default)
    {
        var wallpapers = ListWallpapers(root);
        var pngs = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (PiccoWallpaperEntry w in wallpapers)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using SKBitmap? bmp = LoadWallpaperBitmap(root, w.Filename);
                if (bmp is not null)
                {
                    pngs[w.Filename] = PiccoFormatsService.ToPngBytes(bmp);
                }
            }
            catch
            {
                // Skip unreadable wallpaper
            }
        }
        return (wallpapers, pngs);
    }

    public (List<PiccoScreenshotEntry> Screenshots, Dictionary<string, byte[]> Pngs) LoadScreenshotsWithPreviews(string root, CancellationToken ct = default)
    {
        var shots = ListScreenshots(root);
        var pngs = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (PiccoScreenshotEntry s in shots)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using SKBitmap? bmp = LoadScreenshotBitmap(root, s.Filename);
                if (bmp is not null)
                {
                    pngs[s.Filename] = PiccoFormatsService.ToPngBytes(bmp);
                }
            }
            catch
            {
                // Skip unreadable screenshot
            }
        }
        return (shots, pngs);
    }

    public PiccoDevicePayload LoadAllDeviceData(string root, CancellationToken ct = default)
    {
        var (books, coverPngs) = LoadLibraryWithCovers(root, ct);
        ct.ThrowIfCancellationRequested();
        var (wallpapers, wallpaperPngs) = LoadWallpapersWithPreviews(root, ct);
        ct.ThrowIfCancellationRequested();
        var deviceFonts = ListFonts(root);
        var winFonts = ListWindowsFonts();
        ct.ThrowIfCancellationRequested();
        var (screenshots, screenshotPngs) = LoadScreenshotsWithPreviews(root, ct);
        ct.ThrowIfCancellationRequested();
        var stats = GetReadingStats(root);
        var settings = GetSettings(root);
        return new PiccoDevicePayload(
            books,
            coverPngs,
            wallpapers,
            wallpaperPngs,
            deviceFonts,
            winFonts,
            screenshots,
            screenshotPngs,
            stats,
            settings
        );
    }

    public (bool UpdatedEpub, bool UpdatedCache) ApplyCustomCover(string root, PiccoBookEntry book, SKBitmap processedCover)
    {
        string bookPath = Path.Combine(root, "books", book.Filename);
        bool updatedEpub = false;
        bool updatedCache = false;

        if (book.Format == "EPUB")
        {
            PiccoFormatsService.UpdateEpubCoverAndMeta(bookPath, coverImg: processedCover);
            updatedEpub = true;
        }
        else if (book.Format == "OPUB")
        {
            updatedEpub = PiccoFormatsService.PatchOpubCoverInPlace(bookPath, processedCover);
        }

        List<CoverCacheEntry> caches = IndexCoverCaches(root);
        CoverCacheEntry? cache = MatchCoverCache(caches, book.BookKey, book.Title, book.Uid);
        if (cache is not null)
        {
            if (File.Exists(cache.Thumb128))
            {
                File.WriteAllBytes(cache.Thumb128, PiccoFormatsService.EncodeLiteThumb(processedCover, 128, 192));
                updatedCache = true;
            }
            if (File.Exists(cache.Thumb252))
            {
                File.WriteAllBytes(cache.Thumb252, PiccoFormatsService.EncodeLiteThumb(processedCover, 252, 380));
                updatedCache = true;
            }
        }
        return (updatedEpub, updatedCache);
    }

    public bool RefreshDeviceCoverCacheIfPresent(string root, string filename)
    {
        string safeName = Path.GetFileName(filename);
        string bookPath = Path.Combine(root, "books", safeName);
        if (!File.Exists(bookPath)) return false;

        string ext = Path.GetExtension(safeName).ToLowerInvariant();
        string title = Path.GetFileNameWithoutExtension(safeName);
        string uid = "";
        SKBitmap? coverBmp = null;

        try
        {
            if (ext == ".epub")
            {
                EpubMetaResult meta = PiccoFormatsService.ReadEpubMeta(bookPath);
                title = meta.Title;
                uid = meta.Uid;
                if (meta.CoverBytes is { Length: > 0 })
                    coverBmp = SKBitmap.Decode(meta.CoverBytes);
            }
            else if (ext == ".opub")
            {
                OpubMetaResult? meta = OpubConverterService.ReadOpubMeta(bookPath);
                if (meta is not null)
                {
                    title = meta.Title;
                    uid = meta.BookId;
                }
                coverBmp = PiccoFormatsService.ReadOpubCover(bookPath);
            }

            if (coverBmp is null) return false;
            using (coverBmp)
            {
                Dictionary<string, BookStateInfo> states = LoadBookStates(root);
                states.TryGetValue($"/books/{safeName}", out BookStateInfo? st);
                st ??= states.GetValueOrDefault(safeName);
                string bookKey = st?.BookKey ?? "";

                List<CoverCacheEntry> caches = IndexCoverCaches(root);
                CoverCacheEntry? cache = MatchCoverCache(caches, bookKey, title, uid);
                if (cache is null) return false;

                bool updated = false;
                if (File.Exists(cache.Thumb128))
                {
                    File.WriteAllBytes(cache.Thumb128, PiccoFormatsService.EncodeLiteThumb(coverBmp, 128, 192));
                    updated = true;
                }
                if (File.Exists(cache.Thumb252))
                {
                    File.WriteAllBytes(cache.Thumb252, PiccoFormatsService.EncodeLiteThumb(coverBmp, 252, 380));
                    updated = true;
                }
                return updated;
            }
        }
        catch
        {
            coverBmp?.Dispose();
            return false;
        }
    }

    public void SetSleepWallpaper(string root, string filename, SleepWallpaperTarget target)
    {
        PiccoSettingsBundle cur = GetSettings(root);
        string devPath = string.IsNullOrWhiteSpace(filename) ? "" : $"/images/{Path.GetFileName(filename)}";
        switch (target)
        {
            case SleepWallpaperTarget.Menu:
                cur.SleepWallpaperPath = devPath;
                break;
            case SleepWallpaperTarget.Book:
                cur.ReaderSleepWallpaperPath = devPath;
                if (!string.IsNullOrEmpty(devPath)) cur.SleepScreenCoverMode = 1;
                break;
            case SleepWallpaperTarget.Both:
                cur.SleepWallpaperPath = devPath;
                cur.ReaderSleepWallpaperPath = devPath;
                if (!string.IsNullOrEmpty(devPath)) cur.SleepScreenCoverMode = 1;
                break;
            case SleepWallpaperTarget.PowerOff:
                cur.PowerOffWallpaperPath = devPath;
                break;
            case SleepWallpaperTarget.SleepAndPowerOff:
                cur.SleepWallpaperPath = devPath;
                cur.PowerOffWallpaperPath = devPath;
                cur.ReaderSleepWallpaperPath = "";
                cur.SleepScreenCoverMode = 1;
                break;
        }
        SaveSettings(root, cur);
    }

    public void SetActiveSleepWallpaper(string root, string filename)
        => SetSleepWallpaper(root, filename, SleepWallpaperTarget.SleepAndPowerOff);

    public void MarkGalleryScanDirty(string root)
    {
        try
        {
            MergeJsonWithBak(Path.Combine(root, ".onyx", "settings.json"), obj =>
            {
                obj["galleryScanStatus"] = new JsonObject
                {
                    ["mediaType"] = 1,
                    ["status"] = 2
                };
            });
        }
        catch
        {
            // Non-fatal
        }
    }

    public void UpdateBookMetadata(string root, string filename, string title, string author)
    {
        string bookPath = Path.Combine(root, "books", Path.GetFileName(filename));
        if (bookPath.EndsWith(".epub", StringComparison.OrdinalIgnoreCase))
            PiccoFormatsService.UpdateEpubCoverAndMeta(bookPath, title: title, author: author);
        else if (bookPath.EndsWith(".opub", StringComparison.OrdinalIgnoreCase))
            OpubConverterService.UpdateOpubMetadata(bookPath, title, author);
        else
            throw new InvalidOperationException("Metadata editing is supported for EPUB and OPUB files.");
    }

    public void DeleteBook(string root, string filename)
    {
        string path = Path.Combine(root, "books", Path.GetFileName(filename));
        if (File.Exists(path)) File.Delete(path);
    }

    public PiccoOptimizeStats ImportEpub(string root, string srcPath, bool optimize, PiccoOptimizeOptions opts)
    {
        string booksDir = Path.Combine(root, "books");
        Directory.CreateDirectory(booksDir);
        string dst = Path.Combine(booksDir, Path.GetFileName(srcPath));
        if (!optimize)
        {
            File.Copy(srcPath, dst, overwrite: true);
            long len = new FileInfo(dst).Length;
            return new PiccoOptimizeStats(len, len, 0);
        }
        return PiccoFormatsService.OptimizeEpubForPicco(srcPath, dst, opts);
    }

    public PiccoOptimizeStats OptimizeExistingBook(string root, string filename, PiccoOptimizeOptions opts)
    {
        string path = Path.Combine(root, "books", Path.GetFileName(filename));
        return PiccoFormatsService.OptimizeEpubForPicco(path, path, opts);
    }

    public OpubConvertResult ImportEpubAsOpub(string root, string srcEpubPath, OpubConvertOptions opts, Action<int, string>? progress = null)
        => ImportDocumentAsOpub(root, srcEpubPath, opts, progress);

    public OpubConvertResult ImportDocumentAsOpub(string root, string srcPath, OpubConvertOptions opts, Action<int, string>? progress = null)
    {
        string booksDir = Path.Combine(root, "books");
        Directory.CreateDirectory(booksDir);
        string dst = Path.Combine(booksDir, Path.GetFileNameWithoutExtension(srcPath) + ".opub");
        return OpubConverterService.ConvertDocumentToOpub(srcPath, dst, opts, progress);
    }

    public long ImportTxtRaw(string root, string srcTxtPath)
    {
        string booksDir = Path.Combine(root, "books");
        Directory.CreateDirectory(booksDir);
        string dst = Path.Combine(booksDir, Path.GetFileName(srcTxtPath));
        File.Copy(srcTxtPath, dst, overwrite: true);
        return new FileInfo(dst).Length;
    }

    public bool TransferReadingState(
        string root,
        string oldFilename,
        string newFilename,
        string newBookId,
        string newTitle,
        string newAuthor,
        string newBookFullPath)
    {
        string booksStateDir = Path.Combine(FindUserDir(root), "local", "books");
        if (!Directory.Exists(booksStateDir)) return false;

        string targetOldPath = $"/books/{Path.GetFileName(oldFilename)}";
        string oldStem = Path.GetFileNameWithoutExtension(oldFilename);

        string? srcStateDir = null;
        JsonObject? srcRoot = null;
        int matchRank = 0; // 2 = exact path/filename, 1 = stem match

        foreach (string bd in Directory.GetDirectories(booksStateDir))
        {
            string sf = Path.Combine(bd, "state.json");
            if (!File.Exists(sf)) continue;
            try
            {
                JsonObject? obj = JsonNode.Parse(File.ReadAllText(sf, Encoding.UTF8))?.AsObject();
                if (obj is null) continue;
                string p = obj["path"]?.GetValue<string>() ?? "";
                string fn = Path.GetFileName(p);
                int rank = 0;
                if (string.Equals(p, targetOldPath, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fn, Path.GetFileName(oldFilename), StringComparison.OrdinalIgnoreCase))
                {
                    rank = 2;
                }
                else if (!string.IsNullOrEmpty(oldStem) &&
                         string.Equals(Path.GetFileNameWithoutExtension(fn), oldStem, StringComparison.OrdinalIgnoreCase))
                {
                    rank = 1;
                }

                if (rank > matchRank)
                {
                    matchRank = rank;
                    srcStateDir = bd;
                    srcRoot = obj;
                }
            }
            catch
            {
                // Ignore malformed state
            }
        }

        if (srcStateDir is null || srcRoot is null) return false;

        double progressPercent = srcRoot["progressPercent"]?.GetValue<double>() ?? 0.0;
        long lastOpenedAt = srcRoot["lastOpenedAt"]?.GetValue<long>() ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool finished = srcRoot["finished"]?.GetValue<bool>() ?? false;
        int pageTurnsTotal = srcRoot["pageTurnsTotal"]?.GetValue<int>() ?? 0;

        string targetKey;
        if (newFilename.EndsWith(".opub", StringComparison.OrdinalIgnoreCase))
        {
            targetKey = newBookId.StartsWith("urn:uuid:", StringComparison.OrdinalIgnoreCase)
                ? newBookId["urn:uuid:".Length..]
                : newBookId;
            if (string.IsNullOrWhiteSpace(targetKey))
                targetKey = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes($"/books/{newFilename}"))).ToLowerInvariant();
        }
        else
        {
            using FileStream fs = File.OpenRead(newBookFullPath);
            targetKey = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(fs)).ToLowerInvariant();
        }

        string dstStateDir = Path.Combine(booksStateDir, targetKey);
        Directory.CreateDirectory(dstStateDir);

        var outState = new JsonObject
        {
            ["version"] = 1,
            ["path"] = $"/books/{Path.GetFileName(newFilename)}",
            ["title"] = newTitle,
            ["author"] = newAuthor,
            ["lastOpenedAt"] = lastOpenedAt,
            ["progressPercent"] = progressPercent,
            ["finished"] = finished,
            ["pageTurnsTotal"] = pageTurnsTotal
        };

        if (newFilename.EndsWith(".opub", StringComparison.OrdinalIgnoreCase))
        {
            (uint chIdx, uint paraIdx) = OpubConverterService.MapProgressPercentToOpubPosition(newBookFullPath, progressPercent);
            byte[] posBytes = new byte[16];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(posBytes.AsSpan(0, 4), chIdx);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(posBytes.AsSpan(4, 4), paraIdx);
            posBytes[15] = 3;
            var arr = new JsonArray();
            foreach (byte b in posBytes) arr.Add((int)b);
            outState["position"] = new JsonObject
            {
                ["plugin"] = 1,
                ["version"] = 1,
                ["data"] = arr
            };
        }
        else if (srcRoot["position"] is JsonNode existingPos)
        {
            outState["position"] = existingPos.DeepClone();
        }

        File.WriteAllText(
            Path.Combine(dstStateDir, "state.json"),
            outState.ToJsonString(new JsonSerializerOptions { WriteIndented = false, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() }),
            Encoding.UTF8
        );

        string srcDetails = Path.Combine(srcStateDir, "details");
        if (Directory.Exists(srcDetails) && !string.Equals(srcStateDir, dstStateDir, StringComparison.OrdinalIgnoreCase))
        {
            string dstDetails = Path.Combine(dstStateDir, "details");
            Directory.CreateDirectory(dstDetails);
            foreach (string df in Directory.GetFiles(srcDetails, "*.json"))
            {
                File.Copy(df, Path.Combine(dstDetails, Path.GetFileName(df)), overwrite: true);
            }
        }

        return true;
    }

    public OpubConvertResult ConvertDeviceEpubToOpub(
        string root,
        string epubFilename,
        OpubConvertOptions opts,
        bool deleteOriginalEpub,
        bool carryOverProgress = true,
        Action<int, string>? progress = null)
    {
        string safeName = Path.GetFileName(epubFilename);
        string srcPath = Path.Combine(root, "books", safeName);
        if (!File.Exists(srcPath))
            throw new FileNotFoundException("EPUB not found on device.", srcPath);

        string dstFilename = Path.GetFileNameWithoutExtension(safeName) + ".opub";
        string dstPath = Path.Combine(root, "books", dstFilename);
        OpubConvertResult res = OpubConverterService.ConvertDocumentToOpub(srcPath, dstPath, opts, progress);
        OpubValidationReport report = OpubConverterService.ValidateOpub(dstPath);
        if (!report.Valid)
            throw new InvalidDataException($"Converted .opub failed verification: {report.Summary}");

        if (carryOverProgress)
        {
            TransferReadingState(root, safeName, dstFilename, res.BookId, res.Title, res.Author, dstPath);
        }

        if (deleteOriginalEpub && !string.Equals(srcPath, dstPath, StringComparison.OrdinalIgnoreCase) && File.Exists(srcPath))
        {
            File.Delete(srcPath);
        }
        return res;
    }

    public OpubConvertResult ConvertDeviceOpubToEpub(
        string root,
        string opubFilename,
        bool deleteOriginalOpub,
        bool carryOverProgress = true,
        Action<int, string>? progress = null)
    {
        string safeName = Path.GetFileName(opubFilename);
        string srcPath = Path.Combine(root, "books", safeName);
        if (!File.Exists(srcPath))
            throw new FileNotFoundException("OPUB not found on device.", srcPath);

        string dstFilename = Path.GetFileNameWithoutExtension(safeName) + ".epub";
        string dstPath = Path.Combine(root, "books", dstFilename);
        OpubConvertResult res = OpubConverterService.ConvertOpubToEpub(srcPath, dstPath, progress);
        EpubMetaResult epubMeta = PiccoFormatsService.ReadEpubMeta(dstPath);

        if (carryOverProgress)
        {
            TransferReadingState(root, safeName, dstFilename, epubMeta.Uid, epubMeta.Title, epubMeta.Author, dstPath);
        }

        if (deleteOriginalOpub && !string.Equals(srcPath, dstPath, StringComparison.OrdinalIgnoreCase) && File.Exists(srcPath))
        {
            File.Delete(srcPath);
        }
        return res;
    }

    // --- Wallpapers (.opg) ---

    public List<PiccoWallpaperEntry> ListWallpapers(string root)
    {
        var list = new List<PiccoWallpaperEntry>();
        string imgDir = Path.Combine(root, "images");
        if (!Directory.Exists(imgDir)) return list;

        PiccoSettingsBundle settings = GetSettings(root);
        foreach (string f in Directory.GetFiles(imgDir, "*.opg").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            string fname = Path.GetFileName(f);
            string devPath = $"/images/{fname}";
            bool isMenu = string.Equals(settings.SleepWallpaperPath, devPath, StringComparison.OrdinalIgnoreCase);
            bool isReader = string.Equals(settings.ReaderSleepWallpaperPath, devPath, StringComparison.OrdinalIgnoreCase);
            bool isPowerOff = string.Equals(settings.PowerOffWallpaperPath, devPath, StringComparison.OrdinalIgnoreCase);
            list.Add(new PiccoWallpaperEntry(fname, new FileInfo(f).Length, isMenu, isReader, isPowerOff));
        }
        return list;
    }

    public SKBitmap? LoadWallpaperBitmap(string root, string filename)
    {
        string path = Path.Combine(root, "images", Path.GetFileName(filename));
        if (!File.Exists(path)) return null;
        return PiccoFormatsService.DecodeOpg(File.ReadAllBytes(path)).Origin;
    }

    public string SaveWallpaperOpg(string root, string name, SKBitmap processed480x800, bool setAsSleep)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        string safe = Regex.Replace(stem, @"[^A-Za-z0-9._-]+", "_").Trim('_');
        if (string.IsNullOrEmpty(safe)) safe = "wallpaper";
        string outName = $"{safe}.opg";

        string imgDir = Path.Combine(root, "images");
        Directory.CreateDirectory(imgDir);
        byte[] bytes = PiccoFormatsService.EncodeOpg(processed480x800);
        File.WriteAllBytes(Path.Combine(imgDir, outName), bytes);

        if (setAsSleep)
        {
            SetSleepWallpaper(root, outName, SleepWallpaperTarget.SleepAndPowerOff);
        }
        return outName;
    }

    public void DeleteWallpaper(string root, string filename)
    {
        string path = Path.Combine(root, "images", Path.GetFileName(filename));
        if (File.Exists(path)) File.Delete(path);
    }

    public string RenameWallpaper(string root, string oldFilename, string newName)
    {
        string stem = Path.GetFileNameWithoutExtension(newName);
        string safe = Regex.Replace(stem, @"[^A-Za-z0-9._-]+", "_").Trim('_');
        if (string.IsNullOrEmpty(safe))
            throw new InvalidOperationException("Please enter a valid filename.");
        string outName = $"{safe}.opg";

        string imgDir = Path.Combine(root, "images");
        string oldLeaf = Path.GetFileName(oldFilename);
        string oldPath = Path.Combine(imgDir, oldLeaf);
        string newPath = Path.Combine(imgDir, outName);

        if (!File.Exists(oldPath))
            throw new FileNotFoundException("Art file not found.", oldPath);
        if (string.Equals(oldLeaf, outName, StringComparison.Ordinal))
            return outName;
        if (!string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase) && File.Exists(newPath))
            throw new InvalidOperationException($"'{outName}' already exists.");

        if (string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
        {
            string tmp = oldPath + ".renametmp";
            File.Move(oldPath, tmp, overwrite: true);
            File.Move(tmp, newPath, overwrite: true);
        }
        else
        {
            File.Move(oldPath, newPath);
        }
        return outName;
    }

    // --- Fonts & Screenshots ---

    public List<PiccoFontEntry> ListFonts(string root)
    {
        string dir = Path.Combine(root, "fonts");
        if (!Directory.Exists(dir)) return new List<PiccoFontEntry>();
        return Directory.GetFiles(dir)
            .Where(f => FontExts.Contains(Path.GetExtension(f)))
            .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .Select(f => new PiccoFontEntry(Path.GetFileName(f), new FileInfo(f).Length))
            .ToList();
    }

    public void InstallFontFile(string root, string srcPath)
    {
        string dir = Path.Combine(root, "fonts");
        Directory.CreateDirectory(dir);
        File.Copy(srcPath, Path.Combine(dir, Path.GetFileName(srcPath)), overwrite: true);
    }

    public void InstallFontBytes(string root, string filename, byte[] fontBytes)
    {
        string dir = Path.Combine(root, "fonts");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, Path.GetFileName(filename)), fontBytes);
    }

    public void DeleteFont(string root, string filename)
    {
        string path = Path.Combine(root, "fonts", Path.GetFileName(filename));
        if (File.Exists(path)) File.Delete(path);
    }

    public List<PiccoFontEntry> ListWindowsFonts()
    {
        lock (_winFontsLock)
        {
            if (_cachedWinFonts is not null)
                return new List<PiccoFontEntry>(_cachedWinFonts);

            if (OperatingSystem.IsWindows())
            {
                string winDir = @"C:\Windows\Fonts";
                if (!Directory.Exists(winDir))
                {
                    _cachedWinFonts = new List<PiccoFontEntry>();
                    return new List<PiccoFontEntry>();
                }
                var pref = new HashSet<string>(PreferredWinFonts, StringComparer.OrdinalIgnoreCase);
                _cachedWinFonts = Directory.GetFiles(winDir)
                    .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".ttf" or ".otf")
                    .Select(f => new PiccoFontEntry(Path.GetFileName(f), new FileInfo(f).Length, pref.Contains(Path.GetFileName(f)), f))
                    .OrderByDescending(x => x.Recommended)
                    .ThenBy(x => x.Filename, StringComparer.OrdinalIgnoreCase)
                    .Take(80)
                    .ToList();
                return new List<PiccoFontEntry>(_cachedWinFonts);
            }

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var fontDirs = new[]
            {
                "/usr/share/fonts",
                "/usr/local/share/fonts",
                "/System/Library/Fonts",
                "/Library/Fonts",
                string.IsNullOrWhiteSpace(home) ? "" : Path.Combine(home, ".local", "share", "fonts"),
                string.IsNullOrWhiteSpace(home) ? "" : Path.Combine(home, ".fonts"),
            }.Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d)).Distinct(StringComparer.Ordinal);

            var enumOpts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true };
            var byName = new Dictionary<string, PiccoFontEntry>(StringComparer.OrdinalIgnoreCase);

            foreach (string dir in fontDirs)
            {
                try
                {
                    foreach (string f in Directory.EnumerateFiles(dir, "*.*", enumOpts))
                    {
                        string ext = Path.GetExtension(f);
                        if (!ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase) &&
                            !ext.Equals(".otf", StringComparison.OrdinalIgnoreCase))
                            continue;
                        string fname = Path.GetFileName(f);
                        if (byName.ContainsKey(fname)) continue;
                        string lower = fname.ToLowerInvariant();
                        bool rec = PreferredLinuxFontKeywords.Any(k => lower.Contains(k, StringComparison.Ordinal));
                        long len = 0;
                        try { len = new FileInfo(f).Length; } catch { continue; }
                        byName[fname] = new PiccoFontEntry(fname, len, rec, f);
                    }
                }
                catch
                {
                    // Skip unreadable font root
                }
            }

            _cachedWinFonts = byName.Values
                .OrderByDescending(x => x.Recommended)
                .ThenBy(x => x.Filename, StringComparer.OrdinalIgnoreCase)
                .Take(80)
                .ToList();
            return new List<PiccoFontEntry>(_cachedWinFonts);
        }
    }

    public List<PiccoScreenshotEntry> ListScreenshots(string root)
    {
        string dir = Path.Combine(root, "screenshots");
        if (!Directory.Exists(dir)) return new List<PiccoScreenshotEntry>();
        return Directory.GetFiles(dir)
            .Where(f => ImageExts.Contains(Path.GetExtension(f)))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Select(f => new PiccoScreenshotEntry(Path.GetFileName(f), new FileInfo(f).Length))
            .ToList();
    }

    public SKBitmap? LoadScreenshotBitmap(string root, string filename)
    {
        string path = Path.Combine(root, "screenshots", Path.GetFileName(filename));
        if (!File.Exists(path)) return null;
        if (path.EndsWith(".opg", StringComparison.OrdinalIgnoreCase))
            return PiccoFormatsService.DecodeOpg(File.ReadAllBytes(path)).Origin;
        return SKBitmap.Decode(path);
    }

    // --- Stats & Settings ---

    public PiccoReadingStats GetReadingStats(string root)
    {
        string userDir = FindUserDir(root);
        string sumPath = Path.Combine(userDir, "local", "summary.json");
        string todayDate = "—";
        int todaySecs = 0, weekSecs = 0, turns = 0, streak = 0, readingCount = 0;

        if (File.Exists(sumPath))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(sumPath, Encoding.UTF8));
                JsonElement r = doc.RootElement;
                todayDate = r.TryGetProperty("todayDate", out var td) ? (td.GetString() ?? "—") : "—";
                todaySecs = r.TryGetProperty("todayActiveSeconds", out var ts) ? ts.GetInt32() : 0;
                weekSecs = r.TryGetProperty("weekActiveSeconds", out var ws) ? ws.GetInt32() : 0;
                turns = r.TryGetProperty("totalPageTurns", out var pt) ? pt.GetInt32() : 0;
                streak = r.TryGetProperty("streakDays", out var sk) ? sk.GetInt32() : 0;
                readingCount = r.TryGetProperty("readingCount", out var rc) ? rc.GetInt32() : 0;
            }
            catch { /* default zeros */ }
        }

        var hourly = new int[24];
        string dailyDir = Path.Combine(userDir, "local", "daily");
        if (Directory.Exists(dailyDir))
        {
            foreach (string jf in Directory.GetFiles(dailyDir, "*.json"))
            {
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(jf, Encoding.UTF8));
                    if (!doc.RootElement.TryGetProperty("days", out var daysEl)) continue;
                    foreach (JsonProperty prop in daysEl.EnumerateObject())
                    {
                        if (!prop.Value.TryGetProperty("readingSecsPerHour", out var arrEl)) continue;
                        int idx = 0;
                        foreach (JsonElement val in arrEl.EnumerateArray())
                        {
                            if (idx >= 24) break;
                            hourly[idx++] += val.GetInt32();
                        }
                    }
                }
                catch { /* skip */ }
            }
        }

        return new PiccoReadingStats(
            Path.GetFileName(userDir),
            todayDate,
            todaySecs,
            weekSecs,
            turns,
            streak,
            readingCount,
            hourly
        );
    }

    public PiccoSettingsBundle GetSettings(string root)
    {
        var b = new PiccoSettingsBundle();
        string sPath = Path.Combine(root, ".onyx", "settings.json");
        if (File.Exists(sPath))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(sPath, Encoding.UTF8));
                JsonElement r = doc.RootElement;
                if (r.TryGetProperty("sleepScreenCoverMode", out var v)) b.SleepScreenCoverMode = v.GetInt32();
                if (r.TryGetProperty("sleepWallpaperPath", out var v2)) b.SleepWallpaperPath = v2.GetString() ?? "";
                if (r.TryGetProperty("readerSleepWallpaperPath", out var v2r)) b.ReaderSleepWallpaperPath = v2r.GetString() ?? "";
                if (r.TryGetProperty("powerOffWallpaperPath", out var v2p)) b.PowerOffWallpaperPath = v2p.GetString() ?? "";
                if (r.TryGetProperty("refreshFrequency", out var v3)) b.RefreshFrequency = v3.GetInt32();
                if (r.TryGetProperty("sleepTimeout", out var v4)) b.SleepTimeout = v4.GetInt32();
                if (r.TryGetProperty("statusBarTitle", out var v5)) b.StatusBarTitle = v5.GetInt32();
                if (r.TryGetProperty("hideBatteryPercentage", out var v6)) b.HideBatteryPercentage = v6.GetInt32();
                if (r.TryGetProperty("statusBarBattery", out var v7)) b.StatusBarBattery = v7.GetInt32();
                if (r.TryGetProperty("statusBarBookProgressPercentage", out var v8)) b.StatusBarBookProgressPercentage = v8.GetInt32();
                if (r.TryGetProperty("statusBarChapterPageCount", out var v9)) b.StatusBarChapterPageCount = v9.GetInt32();
                if (r.TryGetProperty("statusBarProgressBar", out var v10)) b.StatusBarProgressBar = v10.GetInt32();
            }
            catch { }
        }

        string rPath = Path.Combine(FindUserDir(root), "local", "reader_config.json");
        if (File.Exists(rPath))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(rPath, Encoding.UTF8));
                JsonElement r = doc.RootElement;
                if (r.TryGetProperty("fontSize", out var v)) b.FontSize = v.GetInt32();
                if (r.TryGetProperty("emboldenLevel", out var v2)) b.EmboldenLevel = v2.GetInt32();
                if (r.TryGetProperty("lineHeight", out var v3)) b.LineHeight = v3.GetInt32();
                if (r.TryGetProperty("paragraphSpacing", out var vps)) b.ParagraphSpacing = vps.GetInt32();
                if (r.TryGetProperty("paragraphAlignment", out var vpa)) b.ParagraphAlignment = vpa.GetInt32();
                if (r.TryGetProperty("screenMargin", out var v4)) b.ScreenMargin = v4.GetInt32();
                if (r.TryGetProperty("hyphenationEnabled", out var vh))
                    b.HyphenationEnabled = vh.ValueKind == JsonValueKind.Number ? vh.GetInt32() != 0 : vh.GetBoolean();
                if (r.TryGetProperty("textAntiAliasing", out var vaa))
                    b.TextAntiAliasing = vaa.ValueKind == JsonValueKind.Number ? vaa.GetInt32() != 0 : vaa.GetBoolean();
                if (r.TryGetProperty("indentEnabled", out var vi)) b.IndentEnabled = vi.GetBoolean();
                if (r.TryGetProperty("enableReaderStatusBar", out var vrs)) b.EnableReaderStatusBar = vrs.GetBoolean();
                if (r.TryGetProperty("touchPageTurn", out var v5)) b.TouchPageTurn = v5.GetBoolean();
                if (r.TryGetProperty("nightMode", out var v6)) b.NightMode = v6.GetBoolean();
                if (r.TryGetProperty("customFont", out var cf) && cf.ValueKind == JsonValueKind.Object &&
                    cf.TryGetProperty("path", out var cfp) && cfp.ValueKind == JsonValueKind.String)
                {
                    b.CustomFontPath = cfp.GetString() ?? "";
                }
            }
            catch { }
        }
        return b;
    }

    private static void MergeJsonWithBak(string path, Action<JsonObject> mutator)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string bak = path + ".bak";
        JsonObject obj;
        if (File.Exists(path))
        {
            if (!File.Exists(bak)) File.Copy(path, bak);
            obj = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))?.AsObject() ?? new JsonObject();
        }
        else
        {
            obj = new JsonObject();
        }
        mutator(obj);
        File.WriteAllText(path, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = false, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() }), Encoding.UTF8);
    }

    public void SaveSettings(string root, PiccoSettingsBundle b)
    {
        MergeJsonWithBak(Path.Combine(root, ".onyx", "settings.json"), obj =>
        {
            obj["sleepScreenCoverMode"] = b.SleepScreenCoverMode;
            obj["sleepWallpaperPath"] = b.SleepWallpaperPath;
            obj["readerSleepWallpaperPath"] = b.ReaderSleepWallpaperPath;
            obj["powerOffWallpaperPath"] = b.PowerOffWallpaperPath;
            if (!string.IsNullOrWhiteSpace(b.SleepWallpaperPath) ||
                !string.IsNullOrWhiteSpace(b.ReaderSleepWallpaperPath) ||
                !string.IsNullOrWhiteSpace(b.PowerOffWallpaperPath))
            {
                obj["wallUploadPending"] = 1;
            }
            obj["refreshFrequency"] = b.RefreshFrequency;
            obj["sleepTimeout"] = b.SleepTimeout;
            obj["statusBarTitle"] = b.StatusBarTitle;
            obj["hideBatteryPercentage"] = b.HideBatteryPercentage;
            obj["statusBarBattery"] = b.StatusBarBattery;
            obj["statusBarBookProgressPercentage"] = b.StatusBarBookProgressPercentage;
            obj["statusBarChapterPageCount"] = b.StatusBarChapterPageCount;
            obj["statusBarProgressBar"] = b.StatusBarProgressBar;
        });

        MergeJsonWithBak(Path.Combine(FindUserDir(root), "local", "reader_config.json"), obj =>
        {
            obj["fontSize"] = b.FontSize;
            obj["emboldenLevel"] = b.EmboldenLevel;
            obj["lineHeight"] = b.LineHeight;
            obj["paragraphSpacing"] = b.ParagraphSpacing;
            obj["paragraphAlignment"] = b.ParagraphAlignment;
            obj["screenMargin"] = b.ScreenMargin;
            obj["hyphenationEnabled"] = b.HyphenationEnabled ? 1 : 0;
            obj["textAntiAliasing"] = b.TextAntiAliasing ? 1 : 0;
            obj["indentEnabled"] = b.IndentEnabled;
            obj["enableReaderStatusBar"] = b.EnableReaderStatusBar;
            obj["touchPageTurn"] = b.TouchPageTurn;
            obj["nightMode"] = b.NightMode;

            JsonObject cf = obj["customFont"]?.AsObject() ?? new JsonObject();
            string fp = b.CustomFontPath ?? "";
            cf["path"] = fp;
            cf["builtInName"] = string.IsNullOrEmpty(fp) ? "" : Path.GetFileNameWithoutExtension(fp);
            cf["source"] = string.IsNullOrEmpty(fp) ? 1 : 2;
            if (!cf.ContainsKey("faceIndex")) cf["faceIndex"] = 0;
            if (!cf.ContainsKey("weight")) cf["weight"] = 0;
            if (!cf.ContainsKey("slant")) cf["slant"] = 0;
            obj["customFont"] = cf;
        });
    }

    public DeviceHygieneResult CleanDeviceHygiene(string root, bool invalidateLibraryIndex = true)
    {
        string booksDir = Path.Combine(root, "books");
        var byDevicePath = new Dictionary<string, (string Title, string Author)>(StringComparer.OrdinalIgnoreCase);
        var byFilename = new Dictionary<string, (string Title, string Author)>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(booksDir))
        {
            foreach (string fullPath in Directory.EnumerateFiles(booksDir, "*", SearchOption.AllDirectories))
            {
                string ext = Path.GetExtension(fullPath).ToLowerInvariant();
                if (ext is not (".opub" or ".epub" or ".txt" or ".pdf" or ".mobi")) continue;

                string rel = Path.GetRelativePath(booksDir, fullPath).Replace('\\', '/');
                string devPath = "/books/" + rel.TrimStart('/');
                string fn = Path.GetFileName(fullPath);
                string title = Path.GetFileNameWithoutExtension(fullPath);
                string author = "Unknown";

                try
                {
                    if (ext == ".opub")
                    {
                        OpubMetaResult? meta = OpubConverterService.ReadOpubMeta(fullPath);
                        if (!string.IsNullOrWhiteSpace(meta?.Title)) title = meta.Title.Trim();
                        if (!string.IsNullOrWhiteSpace(meta?.Author)) author = meta.Author.Trim();
                    }
                    else if (ext == ".epub")
                    {
                        EpubMetaResult em = PiccoFormatsService.ReadEpubMeta(fullPath);
                        if (!string.IsNullOrWhiteSpace(em.Title)) title = em.Title.Trim();
                        if (!string.IsNullOrWhiteSpace(em.Author)) author = em.Author.Trim();
                    }
                }
                catch { }

                byDevicePath[devPath] = (title, author);
                if (!byFilename.ContainsKey(fn))
                    byFilename[fn] = (title, author);
            }
        }

        int pruned = 0;
        int updatedTitles = 0;
        string sumPath = Path.Combine(FindUserDir(root), "local", "summary.json");
        if (File.Exists(sumPath))
        {
            try
            {
                MergeJsonWithBak(sumPath, obj =>
                {
                    if (obj["recent"] is JsonArray arr)
                    {
                        var clean = new JsonArray();
                        int readingCount = 0;
                        foreach (JsonNode? node in arr)
                        {
                            if (node is not JsonObject entry) continue;
                            string entryPath = (entry["path"]?.GetValue<string>() ?? "").Replace('\\', '/');
                            if (!entryPath.StartsWith('/')) entryPath = "/" + entryPath;
                            string entryFn = Path.GetFileName(entryPath);

                            (string Title, string Author) liveMeta;
                            if (!byDevicePath.TryGetValue(entryPath, out liveMeta) &&
                                !byFilename.TryGetValue(entryFn, out liveMeta))
                            {
                                pruned++;
                                continue;
                            }

                            var cloned = entry.DeepClone().AsObject();
                            string oldTitle = cloned["title"]?.GetValue<string>() ?? "";
                            string oldAuthor = cloned["author"]?.GetValue<string>() ?? "";
                            if (!string.IsNullOrWhiteSpace(liveMeta.Title) && !string.Equals(oldTitle, liveMeta.Title, StringComparison.Ordinal))
                            {
                                cloned["title"] = liveMeta.Title;
                                updatedTitles++;
                            }
                            if (!string.IsNullOrWhiteSpace(liveMeta.Author) && !string.Equals(oldAuthor, liveMeta.Author, StringComparison.Ordinal))
                            {
                                cloned["author"] = liveMeta.Author;
                            }

                            double pct = cloned["progressPercent"]?.GetValue<double>() ?? 0.0;
                            if (pct > 0.0 && pct < 98.0) readingCount++;
                            clean.Add(cloned);
                        }
                        obj["recent"] = clean;
                        obj["readingCount"] = readingCount;
                    }
                });
            }
            catch { }
        }

        bool invalidated = false;
        if (invalidateLibraryIndex)
        {
            string onyxDir = Path.Combine(root, ".onyx");
            string idxPath = Path.Combine(onyxDir, "library.idx");
            if (File.Exists(idxPath))
            {
                try
                {
                    File.Delete(idxPath);
                    invalidated = true;
                }
                catch { }
            }
            try
            {
                Directory.CreateDirectory(onyxDir);
                File.WriteAllBytes(Path.Combine(onyxDir, "library.dirty"), Array.Empty<byte>());
            }
            catch { }
        }

        return new DeviceHygieneResult(pruned, updatedTitles, invalidated);
    }

    public bool SetBookProgressOnDevice(string root, string filename, string title, string author, double progressPercent, bool finished)
    {
        string safeName = Path.GetFileName(filename);
        string deviceBookPath = Path.Combine(root, "books", safeName);
        if (!File.Exists(deviceBookPath)) return false;

        string userDir = FindUserDir(root);
        string booksStateDir = Path.Combine(userDir, "local", "books");
        Directory.CreateDirectory(booksStateDir);

        string? existingStatePath = null;
        foreach (string bd in Directory.GetDirectories(booksStateDir))
        {
            string sf = Path.Combine(bd, "state.json");
            if (!File.Exists(sf)) continue;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(sf, Encoding.UTF8));
                string p = doc.RootElement.TryGetProperty("path", out var pEl) ? (pEl.GetString() ?? "") : "";
                if (string.Equals(Path.GetFileName(p), safeName, StringComparison.OrdinalIgnoreCase))
                {
                    existingStatePath = sf;
                    break;
                }
            }
            catch { }
        }

        string statePath;
        if (existingStatePath is not null)
        {
            statePath = existingStatePath;
        }
        else
        {
            string targetKey;
            if (safeName.EndsWith(".opub", StringComparison.OrdinalIgnoreCase))
            {
                OpubMetaResult? meta = OpubConverterService.ReadOpubMeta(deviceBookPath);
                string bookId = meta?.BookId ?? "";
                targetKey = bookId.StartsWith("urn:uuid:", StringComparison.OrdinalIgnoreCase)
                    ? bookId["urn:uuid:".Length..]
                    : bookId;
                if (string.IsNullOrWhiteSpace(targetKey))
                    targetKey = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes($"/books/{safeName}"))).ToLowerInvariant();
            }
            else
            {
                using FileStream fs = File.OpenRead(deviceBookPath);
                targetKey = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(fs)).ToLowerInvariant();
            }
            string dstDir = Path.Combine(booksStateDir, targetKey);
            Directory.CreateDirectory(dstDir);
            statePath = Path.Combine(dstDir, "state.json");
        }

        double clamped = Math.Clamp(progressPercent, 0.0, 100.0);
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        MergeJsonWithBak(statePath, obj =>
        {
            if (!obj.ContainsKey("version")) obj["version"] = 1;
            obj["path"] = $"/books/{safeName}";
            obj["title"] = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(safeName) : title.Trim();
            obj["author"] = string.IsNullOrWhiteSpace(author) ? "Unknown" : author.Trim();
            obj["progressPercent"] = clamped;
            obj["finished"] = finished;
            obj["lastOpenedAt"] = nowUnix;
            if (!obj.ContainsKey("pageTurnsTotal")) obj["pageTurnsTotal"] = 0;
            if (!finished && clamped <= 0.01)
            {
                var zeros = new JsonArray();
                for (int i = 0; i < 16; i++) zeros.Add(0);
                obj["position"] = new JsonObject
                {
                    ["plugin"] = 1,
                    ["version"] = 1,
                    ["data"] = zeros
                };
            }
        });

        string sumPath = Path.Combine(userDir, "local", "summary.json");
        if (File.Exists(sumPath))
        {
            try
            {
                MergeJsonWithBak(sumPath, obj =>
                {
                    if (obj["recent"] is JsonArray arr)
                    {
                        foreach (JsonNode? node in arr)
                        {
                            if (node is not JsonObject entry) continue;
                            string ep = entry["path"]?.GetValue<string>() ?? "";
                            if (string.Equals(Path.GetFileName(ep), safeName, StringComparison.OrdinalIgnoreCase))
                            {
                                entry["progressPercent"] = clamped;
                                break;
                            }
                        }
                    }
                });
            }
            catch { }
        }
        return true;
    }
}
