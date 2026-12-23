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
    byte[]? PreviewPng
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
    List<string> Errors
);

public sealed class PocketLibraryService
{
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
                PreviewPng: preview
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

            bool activeSleep = dw?.IsActiveSleep ?? false;
            byte[]? preview = null;
            if (local.WallpaperPngs.TryGetValue(fn, out byte[]? lp)) preview = lp;
            else if (devicePayload.WallpaperPngs.TryGetValue(fn, out byte[]? dp)) preview = dp;

            wpItems.Add(new DeviceSyncItem(
                SyncItemKind.Wallpaper,
                (lw ?? dw)!.Filename,
                Path.GetFileNameWithoutExtension(fn),
                activeSleep ? "OPG Sleep Screen · Active on Picco" : "OPG Sleep Screen (480×800)",
                libSize,
                devSize,
                status,
                IsBundledFont: false,
                IsActiveSleep: activeSleep,
                ProgressPercent: 0,
                PreviewPng: preview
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

    public bool RestoreBookProgressToDevice(string libraryRoot, string deviceRoot, string filename, PiccoDeviceService device)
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

        // Never overwrite newer reading progress on device
        if (File.Exists(dstState))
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
        int progBackedUp = 0, progRestored = 0;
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
                string verb = op.Action switch
                {
                    TransferAction.Push => "Sending",
                    TransferAction.UpdateOnDevice => "Updating",
                    TransferAction.Pull => "Pulling",
                    TransferAction.RemoveFromDevice => "Removing",
                    _ => "Skipping"
                };
                progress?.Invoke(i, ops.Count, $"{verb} {safeName}…");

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

        progress?.Invoke(ops.Count, ops.Count, "Done");
        return new TransferBatchResult(pushed, updated, pulled, removed, progBackedUp, progRestored, errors);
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
