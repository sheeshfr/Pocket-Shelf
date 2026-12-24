using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SkiaSharp;

namespace PocketShelf.Services;

public enum SyncItemKind
{
    Book,
    Wallpaper,
    Font
}

public enum SyncItemStatus
{
    OnBoth,
    LibraryOnly,
    DeviceOnly,
    Modified
}

public enum TransferAction
{
    None,
    Push,
    UpdateOnDevice,
    Pull,
    RemoveFromDevice
}

public sealed record ArtEditParameters(
    double PanX = 0.0,
    double PanY = 0.0,
    double Zoom = 1.0,
    string Fit = "cover",
    string Style = "smart",
    bool Invert = false,
    bool Frame = false,
    bool AutoTrim = true,
    string Title = "",
    string Author = "",
    string SourceLabel = ""
);

public sealed record ArchivedCaptureEntry(
    string Filename,
    long SizeBytes,
    DateTime LastWriteUtc
);

public sealed record FinishedBookRecord(
    string Key,
    string Title,
    string Author,
    string Filename,
    double PeakProgressPercent,
    DateTime FinishedUtc,
    int PageTurnsTotal
);

public sealed record BookMetaRecord(
    string Category = "",
    List<string>? Genres = null,
    string DeweyCode = ""
);

public sealed record DeweyClassInfo(
    string Code,
    string ShortName,
    string FullName
);

public static class DeweyDecimalCatalog
{
    public static readonly IReadOnlyList<DeweyClassInfo> Classes = new[]
    {
        new DeweyClassInfo("000", "General & CS", "Computer Science, Information & General Works"),
        new DeweyClassInfo("100", "Philosophy & Psych", "Philosophy & Psychology"),
        new DeweyClassInfo("200", "Religion", "Religion & Spirituality"),
        new DeweyClassInfo("300", "Social Sciences", "Social Sciences"),
        new DeweyClassInfo("400", "Language", "Language"),
        new DeweyClassInfo("500", "Science & Nature", "Science & Mathematics"),
        new DeweyClassInfo("600", "Technology", "Technology & Applied Sciences"),
        new DeweyClassInfo("700", "Arts & Recreation", "Arts & Recreation"),
        new DeweyClassInfo("800", "Literature", "Literature, Poetry & Essays"),
        new DeweyClassInfo("900", "History & Bio", "History, Geography & Biography"),
    };

    public static string NormalizeDeweyCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        // Strip MARC/OCLC segmentation slashes & apostrophes (e.g. "823/.8" -> "823.8", "128/.54" -> "128.54")
        string s = raw.Trim().Replace("/", "").Replace("'", "");
        var m = System.Text.RegularExpressions.Regex.Match(s, @"(?<!\d)(\d{3})(?:\.(\d{1,4}))?(?!\d)");
        if (!m.Success) return "";
        string whole = m.Groups[1].Value;
        string frac = m.Groups[2].Success ? m.Groups[2].Value.TrimEnd('0') : "";
        return string.IsNullOrEmpty(frac) ? whole : $"{whole}.{frac}";
    }

    public static string InferCategoryFromDewey(string? deweyCode)
    {
        string norm = NormalizeDeweyCode(deweyCode);
        if (norm.Length < 3) return "";
        // Standard fiction DDC divisions: 813/823/833/843/853/863/873/883 + major 89x.x3 fiction
        if (System.Text.RegularExpressions.Regex.IsMatch(norm, @"^(?:8[1-8]3|89[0-9]\.\d?3)(?:\.|$)"))
            return "Fiction";
        // General literature/poetry/essays/criticism/humor (800-899 non-x3) — let subjects decide
        if (norm[0] == '8')
            return "";
        return "Nonfiction";
    }

    public static string GetClassCode(string? raw)
    {
        string norm = NormalizeDeweyCode(raw);
        if (norm.Length < 3) return "";
        return $"{norm[0]}00";
    }

    public static DeweyClassInfo? FindClass(string? rawOrClassCode)
    {
        string cls = GetClassCode(rawOrClassCode);
        if (string.IsNullOrEmpty(cls)) return null;
        return Classes.FirstOrDefault(c => c.Code == cls);
    }
}

public sealed record BookCollection(
    string Id,
    string Name,
    List<string> BookStems
);

public sealed class LibraryCatalogData
{
    public Dictionary<string, BookMetaRecord> MetadataByStem { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<BookCollection> Collections { get; set; } = new();
    public List<string> TransferQueueStems { get; set; } = new();
    public List<string> LastKnownDeviceBookStems { get; set; } = new();
    public List<string> PendingRemoveBookStems { get; set; } = new();
    public DateTime? LastDeviceSyncUtc { get; set; }
}

public sealed record SyncManifestEntry(
    string Kind,
    string Filename,
    long LibrarySize,
    long LibraryMtimeUtcTicks,
    long DeviceSize,
    long DeviceMtimeUtcTicks
);

public sealed record LocalLibraryPayload(
    string LibraryRoot,
    List<PiccoBookEntry> Books,
    Dictionary<string, byte[]> BookCoverPngs,
    List<PiccoWallpaperEntry> Wallpapers,
    Dictionary<string, byte[]> WallpaperPngs,
    List<PiccoFontEntry> CustomFonts,
    List<PiccoFontEntry> WindowsFonts,
    List<ArchivedCaptureEntry> ArchivedCaptures,
    Dictionary<string, byte[]> ArchivedCapturePngs,
    Dictionary<string, double> SavedProgressByStem
);

public sealed record DeviceSyncItem(
    SyncItemKind Kind,
    string Filename,
    string DisplayName,
    string Subtitle,
    long LibrarySizeBytes,
    long DeviceSizeBytes,
    SyncItemStatus Status,
    bool IsBundledFont,
    bool IsActiveSleep,
    double ProgressPercent,
    byte[]? PreviewPng,
    string Author = "",
    bool IsActiveReaderSleep = false,
    bool IsActivePowerOff = false
);

public sealed record TransferOperation(
    SyncItemKind Kind,
    string Filename,
    TransferAction Action,
    bool IsBundledFont = false
);

public sealed record TransferBatchResult(
    int Pushed,
    int Updated,
    int Pulled,
    int Removed,
    int ProgressBackedUp,
    int ProgressRestored,
    List<string> Errors,
    int FontsSynced = 0
);

public sealed class PocketLibraryService
{
    public const double FinishedThresholdPercent = 98.0;
    private static readonly long Fat32MtimeToleranceTicks = TimeSpan.FromSeconds(2).Ticks;
    private static readonly HashSet<string> CaptureExts = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".bmp" };
    private static readonly JsonSerializerOptions JsonCompact = new() { WriteIndented = false, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };
    private static readonly JsonSerializerOptions JsonPretty = new() { WriteIndented = true, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };

    public static string MakeSyncKey(SyncItemKind kind, string filename)
        => $"{kind}:{Path.GetFileName(filename)}";

    public static string SafeStem(string filename)
    {
        string stem = Path.GetFileNameWithoutExtension(filename);
        if (string.IsNullOrWhiteSpace(stem)) return "book";
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(stem.Length);
        foreach (char c in stem)
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        string res = sb.ToString().Trim().TrimEnd('.').ToLowerInvariant();
        return string.IsNullOrEmpty(res) ? "book" : res;
    }

    public void EnsureLibraryStructure(string libraryRoot)
    {
        Directory.CreateDirectory(libraryRoot);
        Directory.CreateDirectory(Path.Combine(libraryRoot, "books"));
        Directory.CreateDirectory(Path.Combine(libraryRoot, "images"));
        Directory.CreateDirectory(Path.Combine(libraryRoot, "fonts"));
        Directory.CreateDirectory(Path.Combine(libraryRoot, "captures"));
        Directory.CreateDirectory(Path.Combine(libraryRoot, "progress"));
    }

    private static string ManifestPath(string libraryRoot)
        => Path.Combine(libraryRoot, ".sync_manifest.json");

    public Dictionary<string, SyncManifestEntry> LoadManifest(string libraryRoot)
    {
        string p = ManifestPath(libraryRoot);
        if (!File.Exists(p))
            return new Dictionary<string, SyncManifestEntry>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, SyncManifestEntry>>(File.ReadAllText(p, Encoding.UTF8));
            if (raw is not null)
                return new Dictionary<string, SyncManifestEntry>(raw, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            // Fall back to empty manifest if corrupt
        }
        return new Dictionary<string, SyncManifestEntry>(StringComparer.OrdinalIgnoreCase);
    }

    public void SaveManifest(string libraryRoot, Dictionary<string, SyncManifestEntry> manifest)
    {
        try
        {
            Directory.CreateDirectory(libraryRoot);
            File.WriteAllText(ManifestPath(libraryRoot), JsonSerializer.Serialize(manifest, JsonPretty), Encoding.UTF8);
        }
        catch
        {
            // Non-fatal manifest persistence failure
        }
    }

    private Dictionary<string, double> LoadSavedProgressMap(string libraryRoot)
    {
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        string progressRoot = Path.Combine(libraryRoot, "progress");
        if (!Directory.Exists(progressRoot)) return map;

        foreach (string dir in Directory.GetDirectories(progressRoot))
        {
            string sf = Path.Combine(dir, "state.json");
            if (!File.Exists(sf)) continue;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(sf, Encoding.UTF8));
                JsonElement r = doc.RootElement;
                double pct = r.TryGetProperty("progressPercent", out var prEl) ? prEl.GetDouble() : 0.0;
                string stem = Path.GetFileName(dir);
                if (!string.IsNullOrEmpty(stem))
                    map[stem] = pct;
                if (r.TryGetProperty("path", out var pEl))
                {
                    string pathStr = pEl.GetString() ?? "";
                    if (!string.IsNullOrWhiteSpace(pathStr))
                        map[SafeStem(pathStr)] = pct;
                }
            }
            catch
            {
                // Ignore malformed backup
            }
        }
        return map;
    }

    public LocalLibraryPayload LoadLocalLibrary(string libraryRoot, PiccoDeviceService device, CancellationToken ct = default)
    {
        EnsureLibraryStructure(libraryRoot);
        ct.ThrowIfCancellationRequested();

        var savedProgress = LoadSavedProgressMap(libraryRoot);
        var (rawBooks, coverPngs) = device.LoadLibraryWithCovers(libraryRoot, ct);
        var books = rawBooks.Select(b =>
        {
            if (b.ProgressPercent > 0) return b;
            string stem = SafeStem(b.Filename);
            return savedProgress.TryGetValue(stem, out double savedPct) && savedPct > 0
                ? b with { ProgressPercent = savedPct }
                : b;
        }).ToList();

        ct.ThrowIfCancellationRequested();
        var (wallpapers, wallpaperPngs) = device.LoadWallpapersWithPreviews(libraryRoot, ct);

        ct.ThrowIfCancellationRequested();
        var customFonts = device.ListFonts(libraryRoot);
        var winFonts = device.ListWindowsFonts();

        ct.ThrowIfCancellationRequested();
        var (captures, capturePngs) = LoadArchivedCaptures(libraryRoot, ct);

        return new LocalLibraryPayload(
            libraryRoot,
            books,
            coverPngs,
            wallpapers,
            wallpaperPngs,
            customFonts,
            winFonts,
            captures,
            capturePngs,
            savedProgress
        );
    }

    private (List<ArchivedCaptureEntry> Entries, Dictionary<string, byte[]> Pngs) LoadArchivedCaptures(string libraryRoot, CancellationToken ct)
    {
        var entries = new List<ArchivedCaptureEntry>();
        var pngs = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        string dir = Path.Combine(libraryRoot, "captures");
        if (!Directory.Exists(dir)) return (entries, pngs);

        foreach (string f in Directory.GetFiles(dir)
            .Where(p => CaptureExts.Contains(Path.GetExtension(p)))
            .OrderByDescending(File.GetLastWriteTimeUtc))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var fi = new FileInfo(f);
                entries.Add(new ArchivedCaptureEntry(fi.Name, fi.Length, fi.LastWriteTimeUtc));
                if (fi.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase))
                {
                    pngs[fi.Name] = File.ReadAllBytes(f);
                }
                else
                {
                    using SKBitmap? bmp = SKBitmap.Decode(f);
                    if (bmp is not null)
                        pngs[fi.Name] = PiccoFormatsService.ToPngBytes(bmp);
                }
            }
            catch
            {
                // Skip unreadable capture
            }
        }
        return (entries, pngs);
    }

    public List<DeviceSyncItem> BuildSyncRoster(
        string libraryRoot,
        LocalLibraryPayload local,
        string deviceRoot,
        PiccoDevicePayload devicePayload)
    {
        Dictionary<string, SyncManifestEntry> manifest = LoadManifest(libraryRoot);
        var items = new List<DeviceSyncItem>();

        // 1. Books
        var libBooks = local.Books.ToDictionary(b => b.Filename, StringComparer.OrdinalIgnoreCase);
        var devBooks = devicePayload.Books.ToDictionary(b => b.Filename, StringComparer.OrdinalIgnoreCase);
        var bookNames = new HashSet<string>(libBooks.Keys, StringComparer.OrdinalIgnoreCase);
        bookNames.UnionWith(devBooks.Keys);

        var bookItems = new List<DeviceSyncItem>();
        foreach (string fn in bookNames)
        {
            libBooks.TryGetValue(fn, out PiccoBookEntry? lb);
            devBooks.TryGetValue(fn, out PiccoBookEntry? db);
            string libPath = Path.Combine(libraryRoot, "books", fn);
            string devPath = Path.Combine(deviceRoot, "books", fn);
            long libSize = lb?.SizeBytes ?? 0;
            long devSize = db?.SizeBytes ?? 0;

            SyncItemStatus status = CompareStatus(
                SyncItemKind.Book, fn,
                lb is not null, libPath, libSize,
                db is not null, devPath, devSize,
                manifest
            );

            PiccoBookEntry primary = lb ?? db!;
            byte[]? preview = null;
            if (local.BookCoverPngs.TryGetValue(fn, out byte[]? lp)) preview = lp;
            else if (devicePayload.BookCoverPngs.TryGetValue(fn, out byte[]? dp)) preview = dp;

            double progress = db is not null && db.ProgressPercent > 0 ? db.ProgressPercent : primary.ProgressPercent;
            string author = string.IsNullOrWhiteSpace(primary.Author) ? "Unknown" : primary.Author;
            string sub = $"{primary.Format} · {author}";
            if (progress > 0) sub += $" · {progress:0.0}% read";

            bookItems.Add(new DeviceSyncItem(
                SyncItemKind.Book,
                primary.Filename,
                primary.Title,
                sub,
                libSize,
                devSize,
                status,
                IsBundledFont: false,
                IsActiveSleep: false,
                ProgressPercent: progress,
                PreviewPng: preview,
                Author: author
            ));
        }
        items.AddRange(bookItems.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase));

        // 2. Wallpapers (.opg)
        var libWps = local.Wallpapers.ToDictionary(w => w.Filename, StringComparer.OrdinalIgnoreCase);
        var devWps = devicePayload.Wallpapers.ToDictionary(w => w.Filename, StringComparer.OrdinalIgnoreCase);
        var wpNames = new HashSet<string>(libWps.Keys, StringComparer.OrdinalIgnoreCase);
        wpNames.UnionWith(devWps.Keys);

        var wpItems = new List<DeviceSyncItem>();
        foreach (string fn in wpNames)
        {
            libWps.TryGetValue(fn, out PiccoWallpaperEntry? lw);
            devWps.TryGetValue(fn, out PiccoWallpaperEntry? dw);
            string libPath = Path.Combine(libraryRoot, "images", fn);
            string devPath = Path.Combine(deviceRoot, "images", fn);
            long libSize = lw?.SizeBytes ?? 0;
            long devSize = dw?.SizeBytes ?? 0;

            SyncItemStatus status = CompareStatus(
                SyncItemKind.Wallpaper, fn,
                lw is not null, libPath, libSize,
                dw is not null, devPath, devSize,
                manifest
            );

            bool activeMenu = dw?.IsActiveSleep ?? false;
            bool activeReader = dw?.IsActiveReaderSleep ?? false;
            bool activePowerOff = dw?.IsActivePowerOff ?? false;
            string wpSubtitle = (activeMenu && activeReader)
                ? "Menu & Book Sleep · Active"
                : activeMenu
                    ? "Menu Sleep · Active"
                    : activeReader
                        ? "Book Sleep · Active"
                        : activePowerOff
                            ? "Power-Off Image · Active"
                            : "Sleep Image · 480×800";

            byte[]? preview = null;
            if (local.WallpaperPngs.TryGetValue(fn, out byte[]? lp)) preview = lp;
            else if (devicePayload.WallpaperPngs.TryGetValue(fn, out byte[]? dp)) preview = dp;

            wpItems.Add(new DeviceSyncItem(
                SyncItemKind.Wallpaper,
                (lw ?? dw)!.Filename,
                Path.GetFileNameWithoutExtension(fn),
                wpSubtitle,
                libSize,
                devSize,
                status,
                IsBundledFont: false,
                IsActiveSleep: activeMenu,
                ProgressPercent: 0,
                PreviewPng: preview,
                IsActiveReaderSleep: activeReader,
                IsActivePowerOff: activePowerOff
            ));
        }
        items.AddRange(wpItems.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase));

        // 3. Fonts (Bundled pack + local custom fonts + device fonts)
        var bundledMap = BundledFontsService.All.ToDictionary(f => f.Filename, StringComparer.OrdinalIgnoreCase);
        var libFonts = local.CustomFonts.ToDictionary(f => f.Filename, StringComparer.OrdinalIgnoreCase);
        var devFonts = devicePayload.DeviceFonts.ToDictionary(f => f.Filename, StringComparer.OrdinalIgnoreCase);
        var fontNames = new HashSet<string>(bundledMap.Keys, StringComparer.OrdinalIgnoreCase);
        fontNames.UnionWith(libFonts.Keys);
        fontNames.UnionWith(devFonts.Keys);

        var fontItems = new List<DeviceSyncItem>();
        foreach (string fn in fontNames)
        {
            bool hasCustom = libFonts.TryGetValue(fn, out PiccoFontEntry? lf);
            bool hasBundled = bundledMap.TryGetValue(fn, out BundledFontInfo? bf);
            bool inLib = hasCustom || hasBundled;
            bool inDev = devFonts.TryGetValue(fn, out PiccoFontEntry? df);

            string? libPath = hasCustom ? Path.Combine(libraryRoot, "fonts", fn) : null;
            string devPath = Path.Combine(deviceRoot, "fonts", fn);
            long libSize = hasCustom ? lf!.SizeBytes : (hasBundled ? BundledFontsService.GetFontSizeBytes(bf!) : 0);
            long devSize = inDev ? df!.SizeBytes : 0;

            SyncItemStatus status = CompareStatus(
                SyncItemKind.Font, fn,
                inLib, libPath, libSize,
                inDev, devPath, devSize,
                manifest
            );

            bool isBundledEntry = hasBundled && !hasCustom;
            string displayName = hasBundled ? bf!.DisplayName : Path.GetFileNameWithoutExtension(fn);
            string subtitle = isBundledEntry
                ? $"Bundled Font · {bf!.Category}"
                : (hasCustom ? "Custom Font" : "Device Font");

            fontItems.Add(new DeviceSyncItem(
                SyncItemKind.Font,
                fn,
                displayName,
                subtitle,
                libSize,
                devSize,
                status,
                IsBundledFont: isBundledEntry,
                IsActiveSleep: false,
                ProgressPercent: 0,
                PreviewPng: null
            ));
        }
        items.AddRange(fontItems.OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase));

        return items;
    }

    private static bool FileBytesEqual(string pathA, string pathB)
    {
        try
        {
            using var fa = new FileStream(pathA, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var fb = new FileStream(pathB, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fa.Length != fb.Length) return false;
            byte[] bufA = new byte[65536];
            byte[] bufB = new byte[65536];
            while (true)
            {
                int ra = fa.Read(bufA, 0, bufA.Length);
                int rb = fb.Read(bufB, 0, bufB.Length);
                if (ra != rb) return false;
                if (ra == 0) return true;
                if (!bufA.AsSpan(0, ra).SequenceEqual(bufB.AsSpan(0, rb)))
                    return false;
            }
        }
        catch
        {
            return false;
        }
    }

    private static SyncItemStatus CompareStatus(
        SyncItemKind kind,
        string filename,
        bool inLib,
        string? libPath,
        long libSize,
        bool inDev,
        string? devPath,
        long devSize,
        Dictionary<string, SyncManifestEntry> manifest)
    {
        if (inLib && !inDev) return SyncItemStatus.LibraryOnly;
        if (!inLib && inDev) return SyncItemStatus.DeviceOnly;
        if (libSize != devSize) return SyncItemStatus.Modified;

        // 480x800 .opg wallpapers are fixed-size (502,864 B), so compare bytes directly
        if (kind == SyncItemKind.Wallpaper &&
            libPath is not null &&
            devPath is not null &&
            File.Exists(libPath) &&
            File.Exists(devPath))
        {
            if (!FileBytesEqual(libPath, devPath))
                return SyncItemStatus.Modified;
        }

        if (libPath is not null && manifest.TryGetValue(MakeSyncKey(kind, filename), out SyncManifestEntry? m))
        {
            try
            {
                if (File.Exists(libPath))
                {
                    long curLibTicks = File.GetLastWriteTimeUtc(libPath).Ticks;
                    if (curLibTicks > m.LibraryMtimeUtcTicks + Fat32MtimeToleranceTicks)
                        return SyncItemStatus.Modified;
                }
            }
            catch
            {
                // Ignore mtime probe failure
            }
        }
        else if (libPath is not null && devPath is not null)
        {
            try
            {
                if (File.Exists(libPath) && File.Exists(devPath))
                {
                    long curLibTicks = File.GetLastWriteTimeUtc(libPath).Ticks;
                    long curDevTicks = File.GetLastWriteTimeUtc(devPath).Ticks;
                    if (curLibTicks > curDevTicks + Fat32MtimeToleranceTicks)
                        return SyncItemStatus.Modified;
                }
            }
            catch
            {
                // Ignore mtime probe failure
            }
        }
        return SyncItemStatus.OnBoth;
    }

    public bool BackupBookProgressFromDevice(string deviceRoot, string libraryRoot, string filename, PiccoDeviceService device)
    {
        string safeName = Path.GetFileName(filename);
        string booksStateDir = Path.Combine(device.FindUserDir(deviceRoot), "local", "books");
        if (!Directory.Exists(booksStateDir)) return false;

        string targetPath = $"/books/{safeName}";
        string targetStem = Path.GetFileNameWithoutExtension(safeName);

        string? srcStateDir = null;
        int matchRank = 0;

        foreach (string bd in Directory.GetDirectories(booksStateDir))
        {
            string sf = Path.Combine(bd, "state.json");
            if (!File.Exists(sf)) continue;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(sf, Encoding.UTF8));
                string p = doc.RootElement.TryGetProperty("path", out var pEl) ? (pEl.GetString() ?? "") : "";
                string fn = Path.GetFileName(p);
                int rank = 0;
                if (string.Equals(p, targetPath, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fn, safeName, StringComparison.OrdinalIgnoreCase))
                {
                    rank = 2;
                }
                else if (!string.IsNullOrEmpty(targetStem) &&
                         string.Equals(Path.GetFileNameWithoutExtension(fn), targetStem, StringComparison.OrdinalIgnoreCase))
                {
                    rank = 1;
                }

                if (rank > matchRank)
                {
                    matchRank = rank;
                    srcStateDir = bd;
                }
            }
            catch
            {
                // Ignore malformed state
            }
        }

        if (srcStateDir is null) return false;

        string dstDir = Path.Combine(libraryRoot, "progress", SafeStem(safeName));
        Directory.CreateDirectory(dstDir);
        File.Copy(Path.Combine(srcStateDir, "state.json"), Path.Combine(dstDir, "state.json"), overwrite: true);

        string srcDetails = Path.Combine(srcStateDir, "details");
        if (Directory.Exists(srcDetails))
        {
            string dstDetails = Path.Combine(dstDir, "details");
            Directory.CreateDirectory(dstDetails);
            foreach (string df in Directory.GetFiles(srcDetails, "*.json"))
            {
                File.Copy(df, Path.Combine(dstDetails, Path.GetFileName(df)), overwrite: true);
            }
        }
        return true;
    }

    public int SyncAllReadingProgressFromDevice(string deviceRoot, string libraryRoot, PiccoDeviceService device)
    {
        string booksStateDir = Path.Combine(device.FindUserDir(deviceRoot), "local", "books");
        if (!Directory.Exists(booksStateDir)) return 0;

        int updated = 0;
        foreach (string bd in Directory.GetDirectories(booksStateDir))
        {
            string sf = Path.Combine(bd, "state.json");
            if (!File.Exists(sf)) continue;

            string pathStr;
            double devProgress;
            long devLastOpened;
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(sf, Encoding.UTF8));
                JsonElement r = doc.RootElement;
                pathStr = r.TryGetProperty("path", out var pEl) ? (pEl.GetString() ?? "") : "";
                devProgress = r.TryGetProperty("progressPercent", out var prEl) ? prEl.GetDouble() : 0.0;
                devLastOpened = r.TryGetProperty("lastOpenedAt", out var loEl) ? loEl.GetInt64() : 0L;
            }
            catch
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(pathStr) || (devProgress <= 0 && devLastOpened <= 0))
                continue;

            string fn = Path.GetFileName(pathStr);
            if (string.IsNullOrWhiteSpace(fn)) continue;

            string dstDir = Path.Combine(libraryRoot, "progress", SafeStem(fn));
            string dstState = Path.Combine(dstDir, "state.json");

            bool shouldCopy = !File.Exists(dstState);
            if (!shouldCopy)
            {
                try
                {
                    using JsonDocument exDoc = JsonDocument.Parse(File.ReadAllText(dstState, Encoding.UTF8));
                    JsonElement er = exDoc.RootElement;
                    double exProgress = er.TryGetProperty("progressPercent", out var eprEl) ? eprEl.GetDouble() : 0.0;
                    long exLastOpened = er.TryGetProperty("lastOpenedAt", out var eloEl) ? eloEl.GetInt64() : 0L;
                    shouldCopy = devLastOpened > exLastOpened
                        || (devLastOpened == exLastOpened && devProgress > exProgress)
                        || (devProgress > 0 && exProgress <= 0);
                }
                catch
                {
                    shouldCopy = true;
                }
            }

            if (!shouldCopy) continue;

            try
            {
                Directory.CreateDirectory(dstDir);
                File.Copy(sf, dstState, overwrite: true);
                string srcDetails = Path.Combine(bd, "details");
                if (Directory.Exists(srcDetails))
                {
                    string dstDetails = Path.Combine(dstDir, "details");
                    Directory.CreateDirectory(dstDetails);
                    foreach (string df in Directory.GetFiles(srcDetails, "*.json"))
                    {
                        File.Copy(df, Path.Combine(dstDetails, Path.GetFileName(df)), overwrite: true);
                    }
                }
                updated++;
            }
            catch
            {
                // Non-fatal backup error
            }
        }
        return updated;
    }

    public bool RestoreBookProgressToDevice(string libraryRoot, string deviceRoot, string filename, PiccoDeviceService device, bool forceOverwrite = false)
    {
        string safeName = Path.GetFileName(filename);
        string backupDir = Path.Combine(libraryRoot, "progress", SafeStem(safeName));
        string backupState = Path.Combine(backupDir, "state.json");
        if (!File.Exists(backupState)) return false;

        string deviceBookPath = Path.Combine(deviceRoot, "books", safeName);
        if (!File.Exists(deviceBookPath)) return false;

        JsonObject? srcObj;
        try
        {
            srcObj = JsonNode.Parse(File.ReadAllText(backupState, Encoding.UTF8))?.AsObject();
        }
        catch
        {
            return false;
        }
        if (srcObj is null) return false;

        double progressPercent = srcObj["progressPercent"]?.GetValue<double>() ?? 0.0;
        long backupLastOpened = srcObj["lastOpenedAt"]?.GetValue<long>() ?? 0L;
        bool finished = srcObj["finished"]?.GetValue<bool>() ?? false;
        int pageTurnsTotal = srcObj["pageTurnsTotal"]?.GetValue<int>() ?? 0;
        string title = srcObj["title"]?.GetValue<string>() ?? Path.GetFileNameWithoutExtension(safeName);
        string author = srcObj["author"]?.GetValue<string>() ?? "Unknown";

        string targetKey;
        if (safeName.EndsWith(".opub", StringComparison.OrdinalIgnoreCase))
        {
            OpubMetaResult? meta = OpubConverterService.ReadOpubMeta(deviceBookPath);
            string bookId = meta?.BookId ?? "";
            if (!string.IsNullOrWhiteSpace(meta?.Title)) title = meta.Title;
            if (!string.IsNullOrWhiteSpace(meta?.Author)) author = meta.Author;

            targetKey = bookId.StartsWith("urn:uuid:", StringComparison.OrdinalIgnoreCase)
                ? bookId["urn:uuid:".Length..]
                : bookId;
            if (string.IsNullOrWhiteSpace(targetKey))
                targetKey = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes($"/books/{safeName}"))).ToLowerInvariant();
        }
        else
        {
            using FileStream fs = File.OpenRead(deviceBookPath);
            targetKey = Convert.ToHexString(MD5.HashData(fs)).ToLowerInvariant();
        }

        string booksStateDir = Path.Combine(device.FindUserDir(deviceRoot), "local", "books");
        string dstDir = Path.Combine(booksStateDir, targetKey);
        string dstState = Path.Combine(dstDir, "state.json");

        // Never overwrite newer reading progress on device (unless forceOverwrite requested by Vault Restore)
        if (!forceOverwrite && File.Exists(dstState))
        {
            try
            {
                JsonObject? existing = JsonNode.Parse(File.ReadAllText(dstState, Encoding.UTF8))?.AsObject();
                long existingLastOpened = existing?["lastOpenedAt"]?.GetValue<long>() ?? 0L;
                if (existingLastOpened >= backupLastOpened && existingLastOpened > 0)
                    return false;
            }
            catch
            {
                // Proceed to restore if existing state is corrupt
            }
        }

        Directory.CreateDirectory(dstDir);
        var outState = new JsonObject
        {
            ["version"] = 1,
            ["path"] = $"/books/{safeName}",
            ["title"] = title,
            ["author"] = author,
            ["lastOpenedAt"] = backupLastOpened > 0 ? backupLastOpened : DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["progressPercent"] = progressPercent,
            ["finished"] = finished,
            ["pageTurnsTotal"] = pageTurnsTotal
        };

        if (srcObj["position"] is JsonNode existingPos)
        {
            outState["position"] = existingPos.DeepClone();
        }
        else if (safeName.EndsWith(".opub", StringComparison.OrdinalIgnoreCase))
        {
            (uint chIdx, uint paraIdx) = OpubConverterService.MapProgressPercentToOpubPosition(deviceBookPath, progressPercent);
            byte[] posBytes = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(posBytes.AsSpan(0, 4), chIdx);
            BinaryPrimitives.WriteUInt32LittleEndian(posBytes.AsSpan(4, 4), paraIdx);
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

        File.WriteAllText(dstState, outState.ToJsonString(JsonCompact), Encoding.UTF8);

        string srcDetails = Path.Combine(backupDir, "details");
        if (Directory.Exists(srcDetails))
        {
            string dstDetails = Path.Combine(dstDir, "details");
            Directory.CreateDirectory(dstDetails);
            foreach (string df in Directory.GetFiles(srcDetails, "*.json"))
            {
                File.Copy(df, Path.Combine(dstDetails, Path.GetFileName(df)), overwrite: true);
            }
        }
        return true;
    }

    public TransferBatchResult ExecuteTransfers(
        string libraryRoot,
        string deviceRoot,
        IReadOnlyList<TransferOperation> ops,
        PiccoDeviceService device,
        Action<int, int, string>? progress = null,
        CancellationToken ct = default)
    {
        EnsureLibraryStructure(libraryRoot);
        Directory.CreateDirectory(Path.Combine(deviceRoot, "books"));
        Directory.CreateDirectory(Path.Combine(deviceRoot, "images"));
        Directory.CreateDirectory(Path.Combine(deviceRoot, "fonts"));

        var manifest = LoadManifest(libraryRoot);
        int pushed = 0, updated = 0, pulled = 0, removed = 0;
        int progBackedUp = 0, progRestored = 0, fontsSynced = 0;
        bool updatedAnyWallpaper = false;
        var errors = new List<string>();

        void RecordManifest(SyncItemKind kind, string filename, string? libPath, string devPath, long fallbackLibSize = 0)
        {
            long ls = fallbackLibSize;
            long lt = 0;
            if (libPath is not null && File.Exists(libPath))
            {
                var lfi = new FileInfo(libPath);
                ls = lfi.Length;
                lt = lfi.LastWriteTimeUtc.Ticks;
            }
            long ds = 0;
            long dt = 0;
            if (File.Exists(devPath))
            {
                var dfi = new FileInfo(devPath);
                ds = dfi.Length;
                dt = dfi.LastWriteTimeUtc.Ticks;
            }
            manifest[MakeSyncKey(kind, filename)] = new SyncManifestEntry(kind.ToString(), filename, ls, lt, ds, dt);
        }

        try
        {
            for (int i = 0; i < ops.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                TransferOperation op = ops[i];
                string safeName = Path.GetFileName(op.Filename);
                string stepMsg = op.Action switch
                {
                    TransferAction.Push or TransferAction.UpdateOnDevice => op.Kind switch
                    {
                        SyncItemKind.Book => $"Syncing books to Picco ({i + 1}/{ops.Count}): {safeName}",
                        SyncItemKind.Wallpaper => $"Syncing images to Picco ({i + 1}/{ops.Count}): {safeName}",
                        _ => $"Syncing fonts from Settings ({i + 1}/{ops.Count}): {safeName}"
                    },
                    TransferAction.Pull => $"Saving to Library ({i + 1}/{ops.Count}): {safeName}",
                    TransferAction.RemoveFromDevice => $"Removing from Picco ({i + 1}/{ops.Count}): {safeName}",
                    _ => $"Checking ({i + 1}/{ops.Count}): {safeName}"
                };
                progress?.Invoke(i, ops.Count, stepMsg);

                if (op.Action == TransferAction.None) continue;

                try
                {
                    string subFolder = op.Kind switch
                    {
                        SyncItemKind.Book => "books",
                        SyncItemKind.Wallpaper => "images",
                        _ => "fonts"
                    };
                    string libPath = Path.Combine(libraryRoot, subFolder, safeName);
                    string devPath = Path.Combine(deviceRoot, subFolder, safeName);

                    switch (op.Action)
                    {
                        case TransferAction.Push:
                        case TransferAction.UpdateOnDevice:
                            if (op.Kind == SyncItemKind.Font && !File.Exists(libPath))
                            {
                                BundledFontInfo? bf = BundledFontsService.All.FirstOrDefault(f =>
                                    string.Equals(f.Filename, safeName, StringComparison.OrdinalIgnoreCase));
                                if (bf is null)
                                    throw new FileNotFoundException($"Font not found in library or bundled pack: {safeName}");
                                byte[] fontBytes = BundledFontsService.LoadFontBytes(bf);
                                device.InstallFontBytes(deviceRoot, safeName, fontBytes);
                                RecordManifest(op.Kind, safeName, null, devPath, fontBytes.LongLength);
                            }
                            else
                            {
                                if (!File.Exists(libPath))
                                    throw new FileNotFoundException($"File not found in library: {safeName}");
                                File.Copy(libPath, devPath, overwrite: true);
                                if (op.Kind == SyncItemKind.Book)
                                {
                                    if (op.Action == TransferAction.UpdateOnDevice)
                                        device.RefreshDeviceCoverCacheIfPresent(deviceRoot, safeName);
                                    if (RestoreBookProgressToDevice(libraryRoot, deviceRoot, safeName, device))
                                        progRestored++;
                                }
                                RecordManifest(op.Kind, safeName, libPath, devPath);
                            }
                            if (op.Kind == SyncItemKind.Font) fontsSynced++;
                            if (op.Kind == SyncItemKind.Wallpaper) updatedAnyWallpaper = true;
                            if (op.Action == TransferAction.Push) pushed++;
                            else updated++;
                            break;

                        case TransferAction.Pull:
                            if (!File.Exists(devPath))
                                throw new FileNotFoundException($"File not found on device: {safeName}");
                            File.Copy(devPath, libPath, overwrite: true);
                            if (op.Kind == SyncItemKind.Book && BackupBookProgressFromDevice(deviceRoot, libraryRoot, safeName, device))
                                progBackedUp++;
                            RecordManifest(op.Kind, safeName, libPath, devPath);
                            pulled++;
                            break;

                        case TransferAction.RemoveFromDevice:
                            if (op.Kind == SyncItemKind.Book)
                            {
                                if (BackupBookProgressFromDevice(deviceRoot, libraryRoot, safeName, device))
                                    progBackedUp++;
                                device.DeleteBook(deviceRoot, safeName);
                            }
                            else if (op.Kind == SyncItemKind.Wallpaper)
                            {
                                device.DeleteWallpaper(deviceRoot, safeName);
                            }
                            else
                            {
                                device.DeleteFont(deviceRoot, safeName);
                            }
                            manifest.Remove(MakeSyncKey(op.Kind, safeName));
                            removed++;
                            break;
                    }
                }
                catch (Exception ex) when (ex is IOException or DirectoryNotFoundException)
                {
                    if (!device.IsDeviceRootAccessible(deviceRoot, 600))
                    {
                        errors.Add("Device disconnected during transfer.");
                        break;
                    }
                    errors.Add($"{safeName}: {ex.Message}");
                }
                catch (Exception ex)
                {
                    errors.Add($"{safeName}: {ex.Message}");
                }
            }
        }
        finally
        {
            SaveManifest(libraryRoot, manifest);
        }

        if (updatedAnyWallpaper)
        {
            device.MarkGalleryScanDirty(deviceRoot);
        }

        progress?.Invoke(ops.Count, ops.Count, "Done");
        return new TransferBatchResult(pushed, updated, pulled, removed, progBackedUp, progRestored, errors, fontsSynced);
    }

    public string ArchiveDeviceCapture(string deviceRoot, string libraryRoot, string filename, PiccoDeviceService device)
    {
        EnsureLibraryStructure(libraryRoot);
        string safeName = Path.GetFileName(filename);
        using SKBitmap? bmp = device.LoadScreenshotBitmap(deviceRoot, safeName);
        if (bmp is null)
            throw new InvalidDataException($"Could not decode screenshot '{safeName}'.");

        string outName = Path.GetFileNameWithoutExtension(safeName) + ".png";
        string dst = Path.Combine(libraryRoot, "captures", outName);
        File.WriteAllBytes(dst, PiccoFormatsService.ToPngBytes(bmp));
        return outName;
    }

    public void DeleteArchivedCapture(string libraryRoot, string filename)
    {
        string path = Path.Combine(libraryRoot, "captures", Path.GetFileName(filename));
        if (File.Exists(path)) File.Delete(path);
    }

    // --- Persistent Books Finished Log (≥ 98%, preserved even if book file is removed) ---

    private static string FinishedBooksPath(string libraryRoot)
        => Path.Combine(libraryRoot, "finished_books.json");

    public List<FinishedBookRecord> LoadFinishedBooks(string libraryRoot)
    {
        string p = FinishedBooksPath(libraryRoot);
        if (!File.Exists(p)) return new List<FinishedBookRecord>();
        try
        {
            var list = JsonSerializer.Deserialize<List<FinishedBookRecord>>(File.ReadAllText(p, Encoding.UTF8));
            if (list is not null)
                return list.OrderByDescending(r => r.FinishedUtc).ToList();
        }
        catch
        {
            // Return empty list on corrupt file
        }
        return new List<FinishedBookRecord>();
    }

    public void SaveFinishedBooks(string libraryRoot, IEnumerable<FinishedBookRecord> records)
    {
        try
        {
            Directory.CreateDirectory(libraryRoot);
            var ordered = records.OrderByDescending(r => r.FinishedUtc).ToList();
            string tmp = FinishedBooksPath(libraryRoot) + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(ordered, JsonPretty), Encoding.UTF8);
            File.Move(tmp, FinishedBooksPath(libraryRoot), overwrite: true);
        }
        catch
        {
            // Non-fatal persistence failure
        }
    }

    public List<FinishedBookRecord> SyncFinishedBooks(
        string libraryRoot,
        IEnumerable<PiccoBookEntry> books,
        string? deviceRoot = null,
        PiccoDeviceService? device = null)
    {
        var map = LoadFinishedBooks(libraryRoot)
            .GroupBy(r => r.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.FinishedUtc).First(), StringComparer.OrdinalIgnoreCase);

        bool changed = false;

        void Upsert(string filename, string title, string author, double progress, bool finishedFlag, long lastOpenedUnix, int pageTurns, DateTime fallbackUtc)
        {
            if (progress < FinishedThresholdPercent && !finishedFlag) return;
            string safeFn = Path.GetFileName(filename);
            if (string.IsNullOrWhiteSpace(safeFn)) return;
            string key = SafeStem(safeFn);
            string cleanTitle = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(safeFn) : title.Trim();
            string cleanAuthor = string.IsNullOrWhiteSpace(author) ? "Unknown" : author.Trim();
            double peak = Math.Clamp(progress > 0 ? progress : (finishedFlag ? 100.0 : 0.0), 0.0, 100.0);
            DateTime finUtc = lastOpenedUnix > 946_684_800L
                ? DateTimeOffset.FromUnixTimeSeconds(lastOpenedUnix).UtcDateTime
                : (fallbackUtc != default ? fallbackUtc : DateTime.UtcNow);

            if (!map.TryGetValue(key, out FinishedBookRecord? ex))
            {
                map[key] = new FinishedBookRecord(key, cleanTitle, cleanAuthor, safeFn, peak, finUtc, Math.Max(0, pageTurns));
                changed = true;
            }
            else
            {
                string nextTitle = (ex.Title == "book2cs.indd" || string.IsNullOrWhiteSpace(ex.Title)) && !string.IsNullOrWhiteSpace(cleanTitle) ? cleanTitle : ex.Title;
                string nextAuthor = (ex.Author == "Unknown" || string.IsNullOrWhiteSpace(ex.Author)) && !string.IsNullOrWhiteSpace(cleanAuthor) ? cleanAuthor : ex.Author;
                double nextPeak = Math.Max(ex.PeakProgressPercent, peak);
                int nextTurns = Math.Max(ex.PageTurnsTotal, pageTurns);
                DateTime nextDate = finUtc > ex.FinishedUtc ? finUtc : ex.FinishedUtc;
                if (nextTitle != ex.Title || nextAuthor != ex.Author || Math.Abs(nextPeak - ex.PeakProgressPercent) > 0.01 || nextTurns != ex.PageTurnsTotal || nextDate != ex.FinishedUtc)
                {
                    map[key] = ex with
                    {
                        Title = nextTitle,
                        Author = nextAuthor,
                        PeakProgressPercent = nextPeak,
                        PageTurnsTotal = nextTurns,
                        FinishedUtc = nextDate
                    };
                    changed = true;
                }
            }
        }

        // 1. In-memory books (merged library/device entries)
        foreach (PiccoBookEntry b in books)
        {
            if (b.ProgressPercent >= FinishedThresholdPercent)
                Upsert(b.Filename, b.Title, b.Author, b.ProgressPercent, finishedFlag: false, lastOpenedUnix: 0, pageTurns: 0, fallbackUtc: b.AddedUtc);
        }

        void ScanStateRoot(string stateRoot)
        {
            if (!Directory.Exists(stateRoot)) return;
            foreach (string bd in Directory.GetDirectories(stateRoot))
            {
                string sf = Path.Combine(bd, "state.json");
                if (!File.Exists(sf)) continue;
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(sf, Encoding.UTF8));
                    JsonElement r = doc.RootElement;
                    string path = r.TryGetProperty("path", out var pEl) ? (pEl.GetString() ?? "") : "";
                    if (string.IsNullOrWhiteSpace(path)) continue;
                    double prog = r.TryGetProperty("progressPercent", out var prEl) ? prEl.GetDouble() : 0.0;
                    bool fin = r.TryGetProperty("finished", out var fEl) && fEl.ValueKind == JsonValueKind.True;
                    if (prog < FinishedThresholdPercent && !fin) continue;
                    string title = r.TryGetProperty("title", out var tEl) ? (tEl.GetString() ?? "") : "";
                    string author = r.TryGetProperty("author", out var aEl) ? (aEl.GetString() ?? "") : "";
                    long lastOpened = r.TryGetProperty("lastOpenedAt", out var loEl) ? loEl.GetInt64() : 0L;
                    int turns = r.TryGetProperty("pageTurnsTotal", out var ptEl) ? ptEl.GetInt32() : 0;
                    Upsert(path, title, author, prog, fin, lastOpened, turns, File.GetLastWriteTimeUtc(sf));
                }
                catch
                {
                    // Skip unreadable state
                }
            }
        }

        // 2. Local library progress backups
        ScanStateRoot(Path.Combine(libraryRoot, "progress"));

        // 3. Connected device states (if available)
        if (!string.IsNullOrWhiteSpace(deviceRoot) && device is not null)
            ScanStateRoot(Path.Combine(device.FindUserDir(deviceRoot), "local", "books"));

        if (changed)
            SaveFinishedBooks(libraryRoot, map.Values);

        return map.Values.OrderByDescending(r => r.FinishedUtc).ToList();
    }

    // --- Manual Progress Override (#5) ---

    public void SetBookProgressLocal(string libraryRoot, string filename, string title, string author, double progressPercent, bool finished)
    {
        string safeFn = Path.GetFileName(filename);
        if (string.IsNullOrWhiteSpace(safeFn)) return;
        string stem = SafeStem(safeFn);
        string cleanTitle = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(safeFn) : title.Trim();
        string cleanAuthor = string.IsNullOrWhiteSpace(author) ? "Unknown" : author.Trim();
        double clamped = Math.Clamp(progressPercent, 0.0, 100.0);

        string dstDir = Path.Combine(libraryRoot, "progress", stem);
        Directory.CreateDirectory(dstDir);
        string statePath = Path.Combine(dstDir, "state.json");

        JsonObject obj;
        try
        {
            obj = File.Exists(statePath)
                ? (JsonNode.Parse(File.ReadAllText(statePath, Encoding.UTF8))?.AsObject() ?? new JsonObject())
                : new JsonObject();
        }
        catch
        {
            obj = new JsonObject();
        }

        obj["version"] = 1;
        obj["path"] = $"/books/{safeFn}";
        obj["title"] = cleanTitle;
        obj["author"] = cleanAuthor;
        obj["progressPercent"] = clamped;
        obj["finished"] = finished;
        obj["lastOpenedAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!obj.ContainsKey("pageTurnsTotal")) obj["pageTurnsTotal"] = 0;
        if (!finished && clamped <= 0.01)
            obj.Remove("position");

        File.WriteAllText(statePath, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = false, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() }), Encoding.UTF8);

        var finList = LoadFinishedBooks(libraryRoot);
        if (finished || clamped >= FinishedThresholdPercent)
        {
            var existing = finList.FirstOrDefault(r => string.Equals(r.Key, stem, StringComparison.OrdinalIgnoreCase));
            int turns = existing?.PageTurnsTotal ?? (obj["pageTurnsTotal"]?.GetValue<int>() ?? 0);
            finList.RemoveAll(r => string.Equals(r.Key, stem, StringComparison.OrdinalIgnoreCase));
            finList.Add(new FinishedBookRecord(stem, cleanTitle, cleanAuthor, safeFn, Math.Max(existing?.PeakProgressPercent ?? 0, clamped), DateTime.UtcNow, turns));
            SaveFinishedBooks(libraryRoot, finList);
        }
        else if (!finished && clamped <= 0.01)
        {
            if (finList.RemoveAll(r => string.Equals(r.Key, stem, StringComparison.OrdinalIgnoreCase)) > 0)
                SaveFinishedBooks(libraryRoot, finList);
        }
    }

    // --- Reading State & Streak Vault (#5) ---

    public sealed record ReadingVaultSummary(
        DateTime? LastBackupUtc,
        int StreakDays,
        int TotalPageTurns,
        int BookProgressCount,
        int DailyWeeksCount,
        bool HasSummary
    );

    private static string VaultDir(string libraryRoot) => Path.Combine(libraryRoot, "vault");
    private static string VaultMetaPath(string libraryRoot) => Path.Combine(VaultDir(libraryRoot), "vault_meta.json");

    private static (int TotalTurns, int Streak, string TodayDate) ReadSummaryStats(string path)
    {
        if (!File.Exists(path)) return (0, 0, "");
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            JsonElement r = doc.RootElement;
            int turns = r.TryGetProperty("totalPageTurns", out var pt) ? pt.GetInt32() : 0;
            int streak = r.TryGetProperty("streakDays", out var sk) ? sk.GetInt32() : 0;
            string today = r.TryGetProperty("todayDate", out var td) ? (td.GetString() ?? "") : "";
            return (turns, streak, today);
        }
        catch
        {
            return (0, 0, "");
        }
    }

    private static int ReadDailyTotalSeconds(string path)
    {
        if (!File.Exists(path)) return 0;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (!doc.RootElement.TryGetProperty("days", out var daysEl)) return 0;
            int total = 0;
            foreach (JsonProperty p in daysEl.EnumerateObject())
            {
                if (p.Value.TryGetProperty("activeSeconds", out var sec))
                    total += sec.GetInt32();
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }

    public bool BackupReadingVaultFromDevice(string deviceRoot, string libraryRoot, PiccoDeviceService device)
    {
        string userDir = device.FindUserDir(deviceRoot);
        string srcSum = Path.Combine(userDir, "local", "summary.json");
        string srcDaily = Path.Combine(userDir, "local", "daily");

        string vDir = VaultDir(libraryRoot);
        string vDaily = Path.Combine(vDir, "daily");
        string dstSum = Path.Combine(vDir, "summary.json");
        Directory.CreateDirectory(vDir);
        Directory.CreateDirectory(vDaily);

        bool backedUpAnything = false;

        if (File.Exists(srcSum))
        {
            var devStats = ReadSummaryStats(srcSum);
            var vaultStats = ReadSummaryStats(dstSum);
            bool devHasActivity = devStats.TotalTurns > 0 || devStats.Streak > 0;
            bool shouldOverwrite = !File.Exists(dstSum)
                || (devHasActivity && (devStats.TotalTurns >= vaultStats.TotalTurns
                                       || string.CompareOrdinal(devStats.TodayDate, vaultStats.TodayDate) > 0
                                       || devStats.Streak > vaultStats.Streak));
            if (shouldOverwrite)
            {
                File.Copy(srcSum, dstSum, overwrite: true);
                backedUpAnything = true;
            }
        }

        if (Directory.Exists(srcDaily))
        {
            foreach (string df in Directory.GetFiles(srcDaily, "*.json"))
            {
                string target = Path.Combine(vDaily, Path.GetFileName(df));
                if (!File.Exists(target) || ReadDailyTotalSeconds(df) >= ReadDailyTotalSeconds(target))
                {
                    File.Copy(df, target, overwrite: true);
                    backedUpAnything = true;
                }
            }
        }

        if (backedUpAnything || !File.Exists(VaultMetaPath(libraryRoot)))
        {
            try
            {
                var meta = new JsonObject { ["lastBackupUtc"] = DateTime.UtcNow.ToString("O") };
                File.WriteAllText(VaultMetaPath(libraryRoot), meta.ToJsonString(new JsonSerializerOptions { WriteIndented = true, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() }), Encoding.UTF8);
            }
            catch { }
        }
        return backedUpAnything;
    }

    public ReadingVaultSummary GetReadingVaultSummary(string libraryRoot)
    {
        string vDir = VaultDir(libraryRoot);
        string sumPath = Path.Combine(vDir, "summary.json");
        string dailyDir = Path.Combine(vDir, "daily");
        string progDir = Path.Combine(libraryRoot, "progress");

        DateTime? lastUtc = null;
        string metaPath = VaultMetaPath(libraryRoot);
        if (File.Exists(metaPath))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(metaPath, Encoding.UTF8));
                if (doc.RootElement.TryGetProperty("lastBackupUtc", out var lu) &&
                    DateTime.TryParse(lu.GetString(), null, System.Globalization.DateTimeStyles.RoundtripKind, out DateTime parsed))
                {
                    lastUtc = parsed;
                }
            }
            catch { }
        }

        var (turns, streak, _) = ReadSummaryStats(sumPath);
        int dailyWeeks = Directory.Exists(dailyDir) ? Directory.GetFiles(dailyDir, "*.json").Length : 0;
        int progCount = 0;
        if (Directory.Exists(progDir))
        {
            foreach (string d in Directory.GetDirectories(progDir))
                if (File.Exists(Path.Combine(d, "state.json"))) progCount++;
        }

        return new ReadingVaultSummary(lastUtc, streak, turns, progCount, dailyWeeks, File.Exists(sumPath));
    }

    public (bool RestoredSummary, int RestoredDailyFiles, int RestoredBooks) RestoreReadingVaultToDevice(string libraryRoot, string deviceRoot, PiccoDeviceService device)
    {
        string userDir = device.FindUserDir(deviceRoot);
        string dstLocal = Path.Combine(userDir, "local");
        string dstDaily = Path.Combine(dstLocal, "daily");
        Directory.CreateDirectory(dstLocal);
        Directory.CreateDirectory(dstDaily);

        bool restoredSum = false;
        string srcSum = Path.Combine(VaultDir(libraryRoot), "summary.json");
        string dstSum = Path.Combine(dstLocal, "summary.json");
        if (File.Exists(srcSum))
        {
            if (File.Exists(dstSum))
            {
                try { File.Copy(dstSum, dstSum + ".bak", overwrite: true); } catch { }
            }
            File.Copy(srcSum, dstSum, overwrite: true);
            restoredSum = true;
        }

        int restoredDaily = 0;
        string srcDaily = Path.Combine(VaultDir(libraryRoot), "daily");
        if (Directory.Exists(srcDaily))
        {
            foreach (string df in Directory.GetFiles(srcDaily, "*.json"))
            {
                File.Copy(df, Path.Combine(dstDaily, Path.GetFileName(df)), overwrite: true);
                restoredDaily++;
            }
        }

        int restoredBooks = 0;
        string booksDir = Path.Combine(deviceRoot, "books");
        if (Directory.Exists(booksDir))
        {
            foreach (string bf in Directory.GetFiles(booksDir))
            {
                if (RestoreBookProgressToDevice(libraryRoot, deviceRoot, Path.GetFileName(bf), device, forceOverwrite: true))
                    restoredBooks++;
            }
        }

        return (restoredSum, restoredDaily, restoredBooks);
    }

    // --- Offline Device Settings Cache (#6) ---

    public sealed class CachedDeviceSettingsData
    {
        public PiccoSettingsBundle? LastKnown { get; set; }
        public PiccoSettingsBundle? Pending { get; set; }
        public DateTime? PendingUpdatedUtc { get; set; }
    }

    private static string DeviceSettingsCachePath(string libraryRoot) => Path.Combine(libraryRoot, "device_settings_cache.json");

    public CachedDeviceSettingsData LoadDeviceSettingsCache(string libraryRoot)
    {
        string path = DeviceSettingsCachePath(libraryRoot);
        if (!File.Exists(path)) return new CachedDeviceSettingsData();
        try
        {
            return JsonSerializer.Deserialize<CachedDeviceSettingsData>(File.ReadAllText(path, Encoding.UTF8), JsonPretty)
                ?? new CachedDeviceSettingsData();
        }
        catch
        {
            return new CachedDeviceSettingsData();
        }
    }

    public void SaveDeviceSettingsCache(string libraryRoot, CachedDeviceSettingsData data)
    {
        try
        {
            Directory.CreateDirectory(libraryRoot);
            string path = DeviceSettingsCachePath(libraryRoot);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data, JsonPretty), Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    public CachedDeviceSettingsData UpdateLastKnownDeviceSettings(string libraryRoot, PiccoSettingsBundle live)
    {
        CachedDeviceSettingsData data = LoadDeviceSettingsCache(libraryRoot);
        data.LastKnown = live;
        SaveDeviceSettingsCache(libraryRoot, data);
        return data;
    }

    public CachedDeviceSettingsData QueuePendingDeviceSettings(string libraryRoot, PiccoSettingsBundle pending)
    {
        CachedDeviceSettingsData data = LoadDeviceSettingsCache(libraryRoot);
        data.Pending = pending;
        data.PendingUpdatedUtc = DateTime.UtcNow;
        SaveDeviceSettingsCache(libraryRoot, data);
        return data;
    }

    public CachedDeviceSettingsData ClearPendingDeviceSettings(string libraryRoot, PiccoSettingsBundle applied)
    {
        CachedDeviceSettingsData data = LoadDeviceSettingsCache(libraryRoot);
        data.LastKnown = applied;
        data.Pending = null;
        data.PendingUpdatedUtc = null;
        SaveDeviceSettingsCache(libraryRoot, data);
        return data;
    }

    public List<FinishedBookRecord> RemoveFinishedBook(string libraryRoot, string key)
    {
        var list = LoadFinishedBooks(libraryRoot)
            .Where(r => !string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase))
            .ToList();
        SaveFinishedBooks(libraryRoot, list);
        return list;
    }

    // --- Local Catalog (Metadata, Collections & Transfer Queue) ---

    private static string CatalogPath(string libraryRoot)
        => Path.Combine(libraryRoot, "catalog.json");

    public LibraryCatalogData LoadCatalog(string libraryRoot)
    {
        string p = CatalogPath(libraryRoot);
        var cat = new LibraryCatalogData();
        if (!File.Exists(p)) return cat;

        try
        {
            var raw = JsonSerializer.Deserialize<LibraryCatalogData>(File.ReadAllText(p, Encoding.UTF8));
            if (raw is not null)
            {
                if (raw.MetadataByStem is not null)
                {
                    foreach (var kv in raw.MetadataByStem)
                    {
                        if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value is null) continue;
                        cat.MetadataByStem[kv.Key] = new BookMetaRecord(
                            NormalizeCategory(kv.Value.Category),
                            NormalizeGenres(kv.Value.Genres),
                            DeweyDecimalCatalog.NormalizeDeweyCode(kv.Value.DeweyCode)
                        );
                    }
                }
                if (raw.Collections is not null)
                {
                    foreach (BookCollection c in raw.Collections)
                    {
                        if (c is null || string.IsNullOrWhiteSpace(c.Id) || string.IsNullOrWhiteSpace(c.Name)) continue;
                        var stems = (c.BookStems ?? new List<string>())
                            .Where(s => !string.IsNullOrWhiteSpace(s))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        cat.Collections.Add(new BookCollection(c.Id.Trim(), c.Name.Trim(), stems));
                    }
                }
                if (raw.TransferQueueStems is not null)
                {
                    cat.TransferQueueStems = raw.TransferQueueStems
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
                if (raw.LastKnownDeviceBookStems is not null)
                {
                    cat.LastKnownDeviceBookStems = raw.LastKnownDeviceBookStems
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
                if (raw.PendingRemoveBookStems is not null)
                {
                    cat.PendingRemoveBookStems = raw.PendingRemoveBookStems
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
                cat.LastDeviceSyncUtc = raw.LastDeviceSyncUtc;
            }
        }
        catch
        {
            // Fall back to empty catalog if malformed
        }
        return cat;
    }

    public void SaveCatalog(string libraryRoot, LibraryCatalogData catalog)
    {
        Directory.CreateDirectory(libraryRoot);
        string p = CatalogPath(libraryRoot);
        string tmp = p + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(catalog, JsonPretty), Encoding.UTF8);
        File.Move(tmp, p, overwrite: true);
    }

    public static string NormalizeCategory(string? category)
    {
        string c = (category ?? "").Trim();
        if (string.Equals(c, "Fiction", StringComparison.OrdinalIgnoreCase)) return "Fiction";
        if (string.Equals(c, "Nonfiction", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c, "Non-Fiction", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c, "Non Fiction", StringComparison.OrdinalIgnoreCase)) return "Nonfiction";
        return "";
    }

    public static List<string> NormalizeGenres(IEnumerable<string>? genres)
    {
        if (genres is null) return new List<string>();
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in genres)
        {
            string g = (raw ?? "").Trim();
            if (g.Length == 0 || g.Length > 36) continue;
            if (seen.Add(g)) list.Add(g);
            if (list.Count >= 8) break;
        }
        return list;
    }

    public BookMetaRecord GetBookMeta(LibraryCatalogData catalog, string filename)
    {
        string stem = SafeStem(filename);
        return catalog.MetadataByStem.TryGetValue(stem, out BookMetaRecord? rec)
            ? rec
            : new BookMetaRecord("", new List<string>(), "");
    }

    public string GetBookDeweyClass(LibraryCatalogData catalog, string filename)
        => DeweyDecimalCatalog.GetClassCode(GetBookMeta(catalog, filename).DeweyCode);

    public bool IsBookFiction(LibraryCatalogData catalog, string filename)
        => string.Equals(GetBookMeta(catalog, filename).Category, "Fiction", StringComparison.OrdinalIgnoreCase);

    public void SetBookCategory(string libraryRoot, LibraryCatalogData catalog, string filename, string category)
    {
        BookMetaRecord cur = GetBookMeta(catalog, filename);
        SetBookMeta(libraryRoot, catalog, filename, category, cur.Genres ?? new List<string>(), null);
    }

    public void SetBookMeta(string libraryRoot, LibraryCatalogData catalog, string filename, string category, IEnumerable<string> genres, string? deweyCode = null)
    {
        string stem = SafeStem(filename);
        BookMetaRecord? existing = catalog.MetadataByStem.TryGetValue(stem, out BookMetaRecord? r) ? r : null;
        string normCat = NormalizeCategory(category);
        var normGenres = NormalizeGenres(genres);
        string normDewey = deweyCode is null
            ? DeweyDecimalCatalog.NormalizeDeweyCode(existing?.DeweyCode)
            : DeweyDecimalCatalog.NormalizeDeweyCode(deweyCode);
        if (string.IsNullOrEmpty(normCat) && normGenres.Count == 0 && string.IsNullOrEmpty(normDewey))
            catalog.MetadataByStem.Remove(stem);
        else
            catalog.MetadataByStem[stem] = new BookMetaRecord(normCat, normGenres, normDewey);
        SaveCatalog(libraryRoot, catalog);
    }

    public void SetBookDewey(string libraryRoot, LibraryCatalogData catalog, string filename, string deweyCode)
    {
        BookMetaRecord cur = GetBookMeta(catalog, filename);
        SetBookMeta(libraryRoot, catalog, filename, cur.Category, cur.Genres ?? new List<string>(), deweyCode);
    }

    public BookCollection CreateCollection(string libraryRoot, LibraryCatalogData catalog, string name)
    {
        string clean = (name ?? "").Trim();
        if (string.IsNullOrEmpty(clean))
            throw new InvalidOperationException("Please enter a collection name.");
        string id = Guid.NewGuid().ToString("N")[..8];
        var col = new BookCollection(id, clean, new List<string>());
        catalog.Collections.Add(col);
        SaveCatalog(libraryRoot, catalog);
        return col;
    }

    public bool RenameCollection(string libraryRoot, LibraryCatalogData catalog, string id, string newName)
    {
        string clean = (newName ?? "").Trim();
        if (string.IsNullOrEmpty(clean)) return false;
        int idx = catalog.Collections.FindIndex(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        if (idx < 0) return false;
        catalog.Collections[idx] = catalog.Collections[idx] with { Name = clean };
        SaveCatalog(libraryRoot, catalog);
        return true;
    }

    public bool DeleteCollection(string libraryRoot, LibraryCatalogData catalog, string id)
    {
        int removed = catalog.Collections.RemoveAll(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        if (removed > 0) SaveCatalog(libraryRoot, catalog);
        return removed > 0;
    }

    public bool AddBookToCollection(string libraryRoot, LibraryCatalogData catalog, string collectionId, string filename)
    {
        BookCollection? col = catalog.Collections.FirstOrDefault(c => string.Equals(c.Id, collectionId, StringComparison.OrdinalIgnoreCase));
        if (col is null) return false;
        string stem = SafeStem(filename);
        if (col.BookStems.Any(s => string.Equals(s, stem, StringComparison.OrdinalIgnoreCase)))
            return false;
        col.BookStems.Add(stem);
        SaveCatalog(libraryRoot, catalog);
        return true;
    }

    public bool RemoveBookFromCollection(string libraryRoot, LibraryCatalogData catalog, string collectionId, string filename)
    {
        BookCollection? col = catalog.Collections.FirstOrDefault(c => string.Equals(c.Id, collectionId, StringComparison.OrdinalIgnoreCase));
        if (col is null) return false;
        string stem = SafeStem(filename);
        int removed = col.BookStems.RemoveAll(s => string.Equals(s, stem, StringComparison.OrdinalIgnoreCase));
        if (removed > 0) SaveCatalog(libraryRoot, catalog);
        return removed > 0;
    }

    public bool IsBookQueued(LibraryCatalogData catalog, string filename)
    {
        string stem = SafeStem(filename);
        return catalog.TransferQueueStems.Any(s => string.Equals(s, stem, StringComparison.OrdinalIgnoreCase));
    }

    public bool SetBookQueued(string libraryRoot, LibraryCatalogData catalog, string filename, bool queued)
    {
        string stem = SafeStem(filename);
        bool exists = catalog.TransferQueueStems.Any(s => string.Equals(s, stem, StringComparison.OrdinalIgnoreCase));
        if (queued && !exists)
        {
            catalog.TransferQueueStems.Add(stem);
            SaveCatalog(libraryRoot, catalog);
            return true;
        }
        if (!queued && exists)
        {
            catalog.TransferQueueStems.RemoveAll(s => string.Equals(s, stem, StringComparison.OrdinalIgnoreCase));
            SaveCatalog(libraryRoot, catalog);
            return true;
        }
        return false;
    }

    public void ClearQueuedStems(string libraryRoot, LibraryCatalogData catalog, IEnumerable<string> stems)
    {
        var toRemove = new HashSet<string>(stems, StringComparer.OrdinalIgnoreCase);
        if (toRemove.Count == 0) return;
        int removed = catalog.TransferQueueStems.RemoveAll(s => toRemove.Contains(s));
        if (removed > 0) SaveCatalog(libraryRoot, catalog);
    }

    public bool IsBookKnownOnDevice(LibraryCatalogData catalog, string filename)
    {
        string stem = SafeStem(filename);
        return catalog.LastKnownDeviceBookStems.Any(s => string.Equals(s, stem, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsBookPendingRemoval(LibraryCatalogData catalog, string filename)
    {
        string stem = SafeStem(filename);
        return catalog.PendingRemoveBookStems.Any(s => string.Equals(s, stem, StringComparison.OrdinalIgnoreCase));
    }

    public bool SetBookPendingRemoval(string libraryRoot, LibraryCatalogData catalog, string filename, bool pending)
    {
        string stem = SafeStem(filename);
        bool exists = catalog.PendingRemoveBookStems.Any(s => string.Equals(s, stem, StringComparison.OrdinalIgnoreCase));
        if (pending && !exists)
        {
            catalog.PendingRemoveBookStems.Add(stem);
            SaveCatalog(libraryRoot, catalog);
            return true;
        }
        if (!pending && exists)
        {
            catalog.PendingRemoveBookStems.RemoveAll(s => string.Equals(s, stem, StringComparison.OrdinalIgnoreCase));
            SaveCatalog(libraryRoot, catalog);
            return true;
        }
        return false;
    }

    public void UpdateKnownDeviceBooks(string libraryRoot, LibraryCatalogData catalog, IEnumerable<string> deviceBookFilenames)
    {
        var nextStems = deviceBookFilenames
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(SafeStem)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var prevSet = new HashSet<string>(catalog.LastKnownDeviceBookStems, StringComparer.OrdinalIgnoreCase);
        var nextSet = new HashSet<string>(nextStems, StringComparer.OrdinalIgnoreCase);
        bool stemsChanged = !prevSet.SetEquals(nextSet);

        int prunedQueue = catalog.TransferQueueStems.RemoveAll(s => nextSet.Contains(s));
        int prunedPendingRem = catalog.PendingRemoveBookStems.RemoveAll(s => !nextSet.Contains(s));

        if (stemsChanged || prunedQueue > 0 || prunedPendingRem > 0 || catalog.LastDeviceSyncUtc is null)
        {
            catalog.LastKnownDeviceBookStems = nextStems;
            catalog.LastDeviceSyncUtc = DateTime.UtcNow;
            SaveCatalog(libraryRoot, catalog);
        }
    }

    // --- Non-Destructive Art Studio Sidecar Master Originals ---

    private static (string PngPath, string JsonPath) GetArtSidecarPaths(string libraryRoot, string kind, string targetFilename)
    {
        string dir = Path.Combine(libraryRoot, ".art_sources");
        string stem = SafeStem(targetFilename);
        string prefix = string.Equals(kind, "cover", StringComparison.OrdinalIgnoreCase) ? "cover" : "sleep";
        return (
            Path.Combine(dir, $"{prefix}_{stem}.png"),
            Path.Combine(dir, $"{prefix}_{stem}.json")
        );
    }

    public bool HasArtSidecar(string libraryRoot, string kind, string targetFilename)
        => !string.IsNullOrWhiteSpace(targetFilename) && File.Exists(GetArtSidecarPaths(libraryRoot, kind, targetFilename).PngPath);

    public void SaveArtSidecar(string libraryRoot, string kind, string targetFilename, SKBitmap masterOriginal, ArtEditParameters editParams)
    {
        if (string.IsNullOrWhiteSpace(targetFilename)) return;
        var (pngPath, jsonPath) = GetArtSidecarPaths(libraryRoot, kind, targetFilename);
        Directory.CreateDirectory(Path.GetDirectoryName(pngPath)!);

        string tmpPng = pngPath + ".tmp";
        File.WriteAllBytes(tmpPng, PiccoFormatsService.ToPngBytes(masterOriginal));
        File.Move(tmpPng, pngPath, overwrite: true);

        string tmpJson = jsonPath + ".tmp";
        File.WriteAllText(tmpJson, JsonSerializer.Serialize(editParams, JsonPretty));
        File.Move(tmpJson, jsonPath, overwrite: true);
    }

    public (SKBitmap Master, ArtEditParameters Params)? TryLoadArtSidecar(string libraryRoot, string kind, string targetFilename)
    {
        if (string.IsNullOrWhiteSpace(targetFilename)) return null;
        var (pngPath, jsonPath) = GetArtSidecarPaths(libraryRoot, kind, targetFilename);
        if (!File.Exists(pngPath)) return null;

        SKBitmap? bmp = SKBitmap.Decode(pngPath);
        if (bmp is null) return null;

        ArtEditParameters editParams = new();
        if (File.Exists(jsonPath))
        {
            try
            {
                editParams = JsonSerializer.Deserialize<ArtEditParameters>(File.ReadAllText(jsonPath)) ?? new ArtEditParameters();
            }
            catch
            {
                editParams = new ArtEditParameters();
            }
        }
        return (bmp, editParams);
    }

    public void DeleteArtSidecar(string libraryRoot, string kind, string targetFilename)
    {
        if (string.IsNullOrWhiteSpace(targetFilename)) return;
        var (pngPath, jsonPath) = GetArtSidecarPaths(libraryRoot, kind, targetFilename);
        try { if (File.Exists(pngPath)) File.Delete(pngPath); } catch { }
        try { if (File.Exists(jsonPath)) File.Delete(jsonPath); } catch { }
    }

    public void RenameArtSidecar(string libraryRoot, string kind, string oldFilename, string newFilename)
    {
        if (string.IsNullOrWhiteSpace(oldFilename) || string.IsNullOrWhiteSpace(newFilename)) return;
        var (oldPng, oldJson) = GetArtSidecarPaths(libraryRoot, kind, oldFilename);
        var (newPng, newJson) = GetArtSidecarPaths(libraryRoot, kind, newFilename);
        if (string.Equals(oldPng, newPng, StringComparison.OrdinalIgnoreCase)) return;
        if (File.Exists(oldPng)) File.Move(oldPng, newPng, overwrite: true);
        if (File.Exists(oldJson)) File.Move(oldJson, newJson, overwrite: true);
    }
}
