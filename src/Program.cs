using System.Text.Json;
using Avalonia;
using PocketShelf.Services;
using SkiaSharp;

namespace PocketShelf;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        bool selfTest = false;
        string? convertInput = null;
        string? convertOutput = null;
        string? reindexPath = null;
        bool generateGames = false;
        string? generateGamesLibDir = null;
        string? previewDir = null;
        string? importDir = null;
        bool justify = false;
        bool stripToc = false;
        var filteredArgs = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--self-test":
                    selfTest = true;
                    break;
                case "--convert-opub" when i + 1 < args.Length:
                    convertInput = args[++i];
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        convertOutput = args[++i];
                    break;
                case "--reindex-progress" when i + 1 < args.Length:
                    reindexPath = args[++i];
                    break;
                case "--generate-games":
                    generateGames = true;
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        generateGamesLibDir = args[++i];
                    break;
                case "--preview-dir" when i + 1 < args.Length:
                    previewDir = args[++i];
                    break;
                case "--import-dir" when i + 1 < args.Length:
                    importDir = args[++i];
                    break;
                case "--justify":
                    justify = true;
                    break;
                case "--strip-toc":
                    stripToc = true;
                    break;
                case "--root" when i + 1 < args.Length:
                    App.InitialRootArg = args[++i];
                    break;
                case "--library" when i + 1 < args.Length:
                    App.InitialLibraryArg = args[++i];
                    break;
                case "--initial-book" when i + 1 < args.Length:
                    App.InitialBookArg = args[++i];
                    break;
                case "--initial-view" when i + 1 < args.Length:
                    App.InitialViewArg = args[++i];
                    break;
                case "--theme" when i + 1 < args.Length:
                    App.InitialThemeArg = args[++i];
                    break;
                case "--render-png" when i + 1 < args.Length:
                    App.RenderPngPathArg = args[++i];
                    break;
                case "--width" when i + 1 < args.Length && int.TryParse(args[i + 1], out int rw):
                    App.RenderWidthArg = rw;
                    i++;
                    break;
                default:
                    filteredArgs.Add(args[i]);
                    break;
            }
        }

        if (convertInput is not null)
        {
            return RunCliConvert(convertInput, convertOutput, justify, stripToc);
        }

        if (reindexPath is not null)
        {
            return RunCliReindexProgress(reindexPath);
        }

        if (generateGames)
        {
            return RunCliGenerateGames(generateGamesLibDir, previewDir);
        }

        if (importDir is not null)
        {
            return RunCliImportDir(importDir, App.InitialLibraryArg);
        }

        if (selfTest)
        {
            return RunSelfTests();
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(filteredArgs.ToArray());
        return 0;
    }

    private static int RunCliImportDir(string sourceDir, string? libDirArg)
    {
        try
        {
            string srcFull = Path.GetFullPath(sourceDir);
            if (!Directory.Exists(srcFull))
            {
                Console.Error.WriteLine($"Source directory not found: {srcFull}");
                return 1;
            }

            string libRoot = string.IsNullOrWhiteSpace(libDirArg)
                ? PiccoAppSettings.ResolveLibraryPath(PiccoAppSettings.Load())
                : Path.GetFullPath(libDirArg);

            var lib = new PocketLibraryService();
            lib.EnsureLibraryStructure(libRoot);
            string booksDir = Path.Combine(libRoot, "books");
            LibraryCatalogData catalog = lib.LoadCatalog(libRoot);

            string[] supportedExts = { ".epub", ".md", ".markdown", ".txt", ".rtf", ".opub" };
            var files = Directory.EnumerateFiles(srcFull, "*", SearchOption.TopDirectoryOnly)
                .Where(f => supportedExts.Contains(Path.GetExtension(f).ToLowerInvariant()))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();

            Console.WriteLine($"Importing {files.Count} book(s) from {srcFull} -> {booksDir}");
            int okCount = 0;
            int failCount = 0;

            foreach (string file in files)
            {
                string ext = Path.GetExtension(file).ToLowerInvariant();
                string outFn = Path.GetFileNameWithoutExtension(file) + ".opub";
                string outPath = Path.Combine(booksDir, outFn);
                EpubMetaResult? em = null;
                SKBitmap? scrapedCover = null;

                try
                {
                    if (ext == ".epub")
                    {
                        em = PiccoFormatsService.ReadEpubMeta(file);
                        if (em.CoverBytes is null || em.CoverBytes.Length == 0)
                        {
                            try
                            {
                                string q = string.IsNullOrWhiteSpace(em.Author) || em.Author == "Unknown"
                                    ? em.Title
                                    : $"{em.Title} {em.Author}";
                                var hits = PiccoFormatsService.SearchCoversAsync(q, "auto", 6).GetAwaiter().GetResult();
                                if (hits.Count > 0)
                                    scrapedCover = PiccoFormatsService.FetchCoverBitmapAsync(hits[0]).GetAwaiter().GetResult();
                            }
                            catch { }
                        }
                    }

                    string title;
                    string author;
                    long outBytes;
                    OpubValidationReport val;

                    if (ext == ".opub")
                    {
                        File.Copy(file, outPath, overwrite: true);
                        outBytes = new FileInfo(outPath).Length;
                        val = OpubConverterService.ValidateOpub(outPath);
                        OpubMetaResult? om = OpubConverterService.ReadOpubMeta(outPath);
                        title = om?.Title ?? Path.GetFileNameWithoutExtension(file);
                        author = om?.Author ?? "Unknown";
                    }
                    else
                    {
                        var opts = new OpubConvertOptions(
                            AlignMode: "left",
                            TextIndentEm: 0f,
                            CoverStyle: "smart",
                            StripToc: false,
                            CustomCover: scrapedCover
                        );
                        OpubConvertResult res = OpubConverterService.ConvertDocumentToOpub(file, outPath, opts);
                        val = OpubConverterService.ValidateOpub(outPath);
                        title = res.Title;
                        author = res.Author;
                        outBytes = res.OutputBytes;
                    }

                    if (!val.Valid)
                    {
                        Console.Error.WriteLine($"FAIL {Path.GetFileName(file)}: validation failed ({val.Summary})");
                        failCount++;
                        continue;
                    }

                    BookMetaSuggestion? sug = null;
                    try
                    {
                        sug = PiccoFormatsService.SuggestBookMetadataAsync(
                            title, author, CancellationToken.None, isbn: em?.Isbn, localSubjects: em?.Subjects)
                            .GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"  (online lookup error for {outFn}: {ex.Message})");
                    }

                    if (sug is not null)
                    {
                        lib.SetBookMeta(libRoot, catalog, outFn, sug.Category, sug.Genres, sug.DeweyCode);
                    }

                    string coverSrc = (em?.CoverBytes?.Length ?? 0) > 0
                        ? "embedded"
                        : scrapedCover is not null ? "scraped" : "generated";
                    Console.WriteLine($"OK: {outFn} ({outBytes:N0} B | CoverDecoded={val.CoverDecoded} [{coverSrc}])");
                    Console.WriteLine($"    Title={title} | Author={author} | ISBN={(string.IsNullOrEmpty(em?.Isbn) ? "—" : em.Isbn)}");
                    if (sug is not null)
                        Console.WriteLine($"    Category={sug.Category} | Dewey={(string.IsNullOrEmpty(sug.DeweyCode) ? "—" : sug.DeweyCode)} | Genres=[{string.Join(", ", sug.Genres)}]");
                    else
                        Console.WriteLine("    Metadata=no online match");
                    okCount++;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"FAIL {Path.GetFileName(file)}: {ex.Message}");
                    failCount++;
                }
                finally
                {
                    scrapedCover?.Dispose();
                }
            }

            Console.WriteLine($"DONE: {okCount} imported, {failCount} failed.");
            return failCount == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"IMPORT DIR FAILED: {ex}");
            return 1;
        }
    }

    private static int RunCliGenerateGames(string? libDirArg, string? previewDir)
    {
        try
        {
            string libRoot = string.IsNullOrWhiteSpace(libDirArg)
                ? PiccoAppSettings.ResolveLibraryPath(PiccoAppSettings.Load())
                : Path.GetFullPath(libDirArg);
            string? fullPrev = string.IsNullOrWhiteSpace(previewDir) ? null : Path.GetFullPath(previewDir);

            var lib = new PocketLibraryService();
            List<GeneratedGameBook> books = PiccoGamesService.GenerateAllStarterGames(libRoot, lib, fullPrev);
            foreach (GeneratedGameBook gb in books)
            {
                Console.WriteLine($"OK: {gb.OutputPath}");
                Console.WriteLine($"  Title={gb.Title} | Dewey={gb.DeweyCode} | Valid={gb.Validation.Valid} | CoverDecoded={gb.Validation.CoverDecoded}");
                Console.WriteLine($"  Size={gb.Result.OutputBytes:N0} B | {gb.Result.ChapterCount} ch | {gb.Result.TocCount} toc | {gb.Result.ImageCount} res");
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"GENERATE GAMES FAILED: {ex}");
            return 1;
        }
    }

    private static int RunCliReindexProgress(string opubPath)
    {
        try
        {
            string full = Path.GetFullPath(opubPath);
            var (oldSlots, newSlots) = OpubConverterService.RebuildOpubProgressSlots(full);
            OpubValidationReport report = OpubConverterService.ValidateOpub(full);
            if (!report.Valid)
            {
                Console.Error.WriteLine($"VALIDATION FAILED: {report.Summary}");
                return 1;
            }
            Console.WriteLine($"OK: {full}");
            Console.WriteLine($"  ProgressSlots: {oldSlots} -> {newSlots} ({report.Summary})");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"REINDEX FAILED: {ex}");
            return 1;
        }
    }

    private static int RunCliConvert(string inputEpub, string? outputOpub, bool justify, bool stripToc)
    {
        try
        {
            string inFull = Path.GetFullPath(inputEpub);
            if (!File.Exists(inFull))
            {
                Console.Error.WriteLine($"Input file not found: {inFull}");
                return 1;
            }
            string outFull = string.IsNullOrWhiteSpace(outputOpub)
                ? Path.Combine(Path.GetDirectoryName(inFull) ?? ".", Path.GetFileNameWithoutExtension(inFull) + ".opub")
                : Path.GetFullPath(outputOpub);

            var opts = new OpubConvertOptions(
                AlignMode: justify ? "justify" : "left",
                TextIndentEm: justify ? 1.0f : 0.0f,
                CoverStyle: "smart",
                StripToc: stripToc
            );
            OpubConvertResult res = OpubConverterService.ConvertDocumentToOpub(inFull, outFull, opts);
            OpubValidationReport report = OpubConverterService.ValidateOpub(outFull);
            if (!report.Valid)
            {
                Console.Error.WriteLine($"VALIDATION FAILED: {report.Summary}");
                return 1;
            }
            Console.WriteLine($"OK: {res.OutputPath}");
            Console.WriteLine($"  Title={res.Title} | Author={res.Author} | BookId={res.BookId}");
            Console.WriteLine($"  Size={res.OutputBytes:N0} B (from {res.InputBytes:N0} B {Path.GetExtension(inFull).TrimStart('.').ToUpperInvariant()})");
            Console.WriteLine($"  BFPE: {res.ChapterCount} ch, {res.ParagraphCount} paras, {res.ElementCount} elems, {res.ImageCount} res, {res.StyleCount} styles, {res.TocCount} toc, {res.ProgressSlotCount} slots");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"CONVERSION FAILED: {ex}");
            return 1;
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static int RunSelfTests()
    {
        try
        {
            Console.WriteLine("[1/6] Testing LITE & .opg codecs...");
            using var src = new SKBitmap(480, 800, SKColorType.Gray8, SKAlphaType.Opaque);
            using (var c = new SKCanvas(src))
            {
                c.Clear(new SKColor(240, 240, 240));
                using var p = new SKPaint { Color = new SKColor(25, 25, 25), Style = SKPaintStyle.Stroke, StrokeWidth = 6 };
                c.DrawRect(40, 60, 400, 680, p);
                c.DrawCircle(240, 340, 110, p);
            }

            using SKBitmap styled = PiccoFormatsService.ProcessEinkImage(src, 480, 800, "cover", "dither", false, "Test Title", "Test Author", true);
            byte[] b128 = PiccoFormatsService.EncodeLiteThumb(styled, 128, 192);
            if (b128.Length != 3176) throw new Exception($"Expected 3176 B LITE thumb, got {b128.Length}");
            using SKBitmap d128 = PiccoFormatsService.DecodeLiteThumb(b128);
            if (d128.Width != 128 || d128.Height != 192) throw new Exception("LITE 128x192 decode mismatch");

            byte[] b252 = PiccoFormatsService.EncodeLiteThumb(styled, 252, 380);
            if (b252.Length != 12264) throw new Exception($"Expected 12264 B LITE thumb, got {b252.Length}");
            using SKBitmap d252 = PiccoFormatsService.DecodeLiteThumb(b252);
            if (d252.Width != 252 || d252.Height != 380) throw new Exception("LITE 252x380 decode mismatch");

            byte[] opg = PiccoFormatsService.EncodeOpg(styled);
            if (opg.Length != PiccoFormatsService.OpgTotalSize) throw new Exception($"Expected 502864 B .opg, got {opg.Length}");
            OpgDecoded dec = PiccoFormatsService.DecodeOpg(opg);
            if (dec.Origin.Width != 480 || dec.Origin.Height != 800) throw new Exception(".opg origin size mismatch");
            if (!dec.Origin.GetPixelSpan().SequenceEqual(styled.GetPixelSpan()))
                throw new Exception(".opg origin pixel round-trip mismatch");
            dec.Origin.Dispose();
            dec.Middle.Dispose();
            dec.Small.Dispose();
            dec.Tiny.Dispose();
            Console.WriteLine("  PASS codecs");

            var dev = new PiccoDeviceService();

            Console.WriteLine("[2/6] Testing drive detection & space helper...");
            var detectedDrives = dev.DetectPiccoDrives(700);
            var (tmpTotal, _) = dev.GetDriveSpace(Path.GetTempPath());
            if (tmpTotal < 0) throw new Exception("Unexpected negative drive space");
            Console.WriteLine($"  PASS drive probe ({detectedDrives.Count} device(s) detected)");

            Console.WriteLine("[3/6] Testing isolated temporary mock SD card operations...");
            string tmp = Path.Combine(Path.GetTempPath(), $"picco_cs_test_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(Path.Combine(tmp, "books"));
                Directory.CreateDirectory(Path.Combine(tmp, "images"));
                Directory.CreateDirectory(Path.Combine(tmp, "fonts"));
                Directory.CreateDirectory(Path.Combine(tmp, ".onyx", "u1", "local", "books", "bk1"));
                Directory.CreateDirectory(Path.Combine(tmp, ".onyx", "covers", "hash1"));

                string sampleEpub = Path.Combine(tmp, "synthetic_input.epub");
                WriteSyntheticSampleEpub(sampleEpub, styled);
                File.Copy(sampleEpub, Path.Combine(tmp, "books", "sample.epub"));
                File.WriteAllText(Path.Combine(tmp, ".onyx", "u1", "local", "books", "bk1", "state.json"),
                    JsonSerializer.Serialize(new { path = "/books/sample.epub", title = "Self Test Book", progressPercent = 5.0 }));
                File.WriteAllBytes(Path.Combine(tmp, ".onyx", "covers", "hash1", "book.bin"), "BFPE_bk1_Self Test Book"u8.ToArray());
                File.WriteAllBytes(Path.Combine(tmp, ".onyx", "covers", "hash1", "lite_cover_thumb-252x380.bin"), b252);

                var mockBooks = dev.ScanLibrary(tmp);
                var res = dev.ApplyCustomCover(tmp, mockBooks[0], styled);
                if (!res.UpdatedEpub || !res.UpdatedCache) throw new Exception("Cover update failed on mock SD");

                dev.UpdateBookMetadata(tmp, "sample.epub", "Sample Book Renamed", "Sample Author");
                if (PiccoFormatsService.ReadEpubMeta(Path.Combine(tmp, "books", "sample.epub")).Title != "Sample Book Renamed")
                    throw new Exception("Metadata update failed");

                var optStats = dev.ImportEpub(tmp, sampleEpub, optimize: true, new PiccoOptimizeOptions(true, true, true));
                if (optStats.OptimizedBytes <= 0) throw new Exception("EPUB optimize produced empty output");

                File.WriteAllText(Path.Combine(tmp, ".onyx", "settings.json"), "{\"refreshFrequency\":3}");
                string wpOut = dev.SaveWallpaperOpg(tmp, "test_wp", styled, setAsSleep: true);
                if (!File.Exists(Path.Combine(tmp, "images", wpOut))) throw new Exception("Missing saved .opg");
                if (!File.Exists(Path.Combine(tmp, ".onyx", "settings.json.bak"))) throw new Exception("Missing .bak backup");
                var afterBoth = dev.GetSettings(tmp);
                if (afterBoth.SleepScreenCoverMode != 1) throw new Exception("Sleep mode not updated");
                if (afterBoth.SleepWallpaperPath != $"/images/{wpOut}") throw new Exception("Menu sleep path not updated");
                if (afterBoth.PowerOffWallpaperPath != $"/images/{wpOut}") throw new Exception("Power-off sleep path not updated");
                if (afterBoth.ReaderSleepWallpaperPath != "") throw new Exception("Reader sleep path should remain blank for Book Cover mode");

                string wpMenu = dev.SaveWallpaperOpg(tmp, "menu_wp", styled, setAsSleep: false);
                string wpBook = dev.SaveWallpaperOpg(tmp, "book_wp", styled, setAsSleep: false);
                string wpPwr = dev.SaveWallpaperOpg(tmp, "pwr_wp", styled, setAsSleep: false);
                dev.SetSleepWallpaper(tmp, wpMenu, SleepWallpaperTarget.Menu);
                dev.SetSleepWallpaper(tmp, wpBook, SleepWallpaperTarget.Book);
                dev.SetSleepWallpaper(tmp, wpPwr, SleepWallpaperTarget.PowerOff);
                var splitCfg = dev.GetSettings(tmp);
                if (splitCfg.SleepWallpaperPath != $"/images/{wpMenu}" ||
                    splitCfg.ReaderSleepWallpaperPath != $"/images/{wpBook}" ||
                    splitCfg.PowerOffWallpaperPath != $"/images/{wpPwr}" ||
                    splitCfg.SleepScreenCoverMode != 1)
                    throw new Exception("Split sleep wallpaper settings mismatch");
                var listedWps = dev.ListWallpapers(tmp);
                if (!listedWps.First(w => w.Filename == wpMenu).IsActiveSleep) throw new Exception("Expected menu_wp IsActiveSleep");
                if (!listedWps.First(w => w.Filename == wpBook).IsActiveReaderSleep) throw new Exception("Expected book_wp IsActiveReaderSleep");
                if (!listedWps.First(w => w.Filename == wpPwr).IsActivePowerOff) throw new Exception("Expected pwr_wp IsActivePowerOff");
                dev.SetSleepWallpaper(tmp, wpOut, SleepWallpaperTarget.Both);
                var reboth = dev.GetSettings(tmp);
                if (reboth.SleepWallpaperPath != $"/images/{wpOut}" || reboth.ReaderSleepWallpaperPath != $"/images/{wpOut}")
                    throw new Exception("Both sleep wallpaper assignment mismatch");

                if (BundledFontsService.All.Count != 7 ||
                    !BundledFontsService.All.Any(f => f.Filename.Contains("OpenDyslexic", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new Exception("Expected 7 bundled E-Ink fonts including OpenDyslexic");
                }
                foreach (BundledFontInfo bf in BundledFontsService.All)
                {
                    byte[] fontBytes = BundledFontsService.LoadFontBytes(bf);
                    if (fontBytes.Length < 10_000) throw new Exception($"Bundled font {bf.Filename} unexpectedly small");
                    using var fontData = SKData.CreateCopy(fontBytes);
                    using SKTypeface? tf = SKTypeface.FromData(fontData);
                    if (tf is null || !string.Equals(tf.FamilyName, bf.FamilyName, StringComparison.OrdinalIgnoreCase))
                        throw new Exception($"Bundled font family mismatch for {bf.Filename}: expected '{bf.FamilyName}', got '{tf?.FamilyName}'");
                    dev.InstallFontBytes(tmp, bf.Filename, fontBytes);
                }
                var installedFonts = dev.ListFonts(tmp);
                if (installedFonts.Count != 7) throw new Exception($"Expected 7 installed bundled fonts, got {installedFonts.Count}");

                Console.WriteLine("  PASS mock SD operations");

                // Isolated mock Library <-> Device sync, transfer, progress backup/restore & capture archive tests
                string tmpLib = Path.Combine(Path.GetTempPath(), $"picco_lib_test_{Guid.NewGuid():N}");
                string tmpDev = Path.Combine(Path.GetTempPath(), $"picco_dev_test_{Guid.NewGuid():N}");
                try
                {
                    var libSvc = new PocketLibraryService();
                    libSvc.EnsureLibraryStructure(tmpLib);
                    Directory.CreateDirectory(Path.Combine(tmpDev, "books"));
                    Directory.CreateDirectory(Path.Combine(tmpDev, "images"));
                    Directory.CreateDirectory(Path.Combine(tmpDev, "fonts"));
                    Directory.CreateDirectory(Path.Combine(tmpDev, "screenshots"));
                    Directory.CreateDirectory(Path.Combine(tmpDev, ".onyx", "u1", "local", "books", "devbk1"));

                    // Seed a Library-only book, a Device-only book with reading progress, a wallpaper, and a screenshot
                    File.WriteAllText(Path.Combine(tmpLib, "books", "libonly.txt"), "Chapter 1\nHello local library.");
                    File.WriteAllText(Path.Combine(tmpDev, "books", "devonly.txt"), "Chapter 1\nHello picco device.");
                    File.WriteAllText(
                        Path.Combine(tmpDev, ".onyx", "u1", "local", "books", "devbk1", "state.json"),
                        JsonSerializer.Serialize(new { path = "/books/devonly.txt", title = "Dev Only", author = "Tester", progressPercent = 42.5, lastOpenedAt = 1700000000L })
                    );
                    File.WriteAllBytes(Path.Combine(tmpLib, "images", "libwall.opg"), opg);
                    File.WriteAllBytes(Path.Combine(tmpDev, "screenshots", "shot1.opg"), opg);

                    var localP = libSvc.LoadLocalLibrary(tmpLib, dev);
                    var devP = dev.LoadAllDeviceData(tmpDev);
                    var roster = libSvc.BuildSyncRoster(tmpLib, localP, tmpDev, devP);
                    if (roster.First(r => r.Filename == "libonly.txt").Status != SyncItemStatus.LibraryOnly)
                        throw new Exception("Expected libonly.txt to be LibraryOnly");
                    if (roster.First(r => r.Filename == "devonly.txt").Status != SyncItemStatus.DeviceOnly)
                        throw new Exception("Expected devonly.txt to be DeviceOnly");
                    if (roster.First(r => r.Filename == "libwall.opg").Status != SyncItemStatus.LibraryOnly)
                        throw new Exception("Expected libwall.opg to be LibraryOnly");

                    // Push libonly.txt + libwall.opg + a bundled font; Pull devonly.txt
                    var batch = libSvc.ExecuteTransfers(tmpLib, tmpDev, new[]
                    {
                        new TransferOperation(SyncItemKind.Book, "libonly.txt", TransferAction.Push),
                        new TransferOperation(SyncItemKind.Wallpaper, "libwall.opg", TransferAction.Push),
                        new TransferOperation(SyncItemKind.Font, BundledFontsService.All[0].Filename, TransferAction.Push, IsBundledFont: true),
                        new TransferOperation(SyncItemKind.Book, "devonly.txt", TransferAction.Pull),
                    }, dev);
                    if (batch.Errors.Count > 0 || batch.Pushed != 3 || batch.Pulled != 1 || batch.ProgressBackedUp != 1 || batch.FontsSynced != 1)
                        throw new Exception($"Unexpected initial transfer result: {batch}");

                    dev.SetActiveSleepWallpaper(tmpDev, "libwall.opg");
                    if (dev.GetSettings(tmpDev).SleepWallpaperPath != "/images/libwall.opg")
                        throw new Exception("SetActiveSleepWallpaper failed");

                    // Verify OnBoth status + Modified detection after changing libonly.txt
                    localP = libSvc.LoadLocalLibrary(tmpLib, dev);
                    devP = dev.LoadAllDeviceData(tmpDev);
                    roster = libSvc.BuildSyncRoster(tmpLib, localP, tmpDev, devP);
                    if (roster.First(r => r.Filename == "devonly.txt").Status != SyncItemStatus.OnBoth)
                        throw new Exception("Expected devonly.txt to be OnBoth after pull");
                    if (roster.First(r => r.Filename == BundledFontsService.All[0].Filename).Status != SyncItemStatus.OnBoth)
                        throw new Exception("Expected bundled font to be OnBoth after push");
                    File.WriteAllText(Path.Combine(tmpLib, "books", "libonly.txt"), "Chapter 1\nHello updated local library content!");
                    localP = libSvc.LoadLocalLibrary(tmpLib, dev);
                    roster = libSvc.BuildSyncRoster(tmpLib, localP, tmpDev, devP);
                    if (roster.First(r => r.Filename == "libonly.txt").Status != SyncItemStatus.Modified)
                        throw new Exception("Expected libonly.txt to be Modified after edit");

                    // Remove devonly.txt from device (simulate wiping state) -> verify backup -> re-Push -> verify restore
                    var remRes = libSvc.ExecuteTransfers(tmpLib, tmpDev, new[]
                    {
                        new TransferOperation(SyncItemKind.Book, "devonly.txt", TransferAction.RemoveFromDevice)
                    }, dev);
                    if (remRes.Removed != 1 || remRes.ProgressBackedUp != 1)
                        throw new Exception($"Expected progress backup on remove: {remRes}");
                    Directory.Delete(Path.Combine(tmpDev, ".onyx", "u1", "local", "books", "devbk1"), recursive: true);

                    var rePushRes = libSvc.ExecuteTransfers(tmpLib, tmpDev, new[]
                    {
                        new TransferOperation(SyncItemKind.Book, "devonly.txt", TransferAction.Push)
                    }, dev);
                    if (rePushRes.Pushed != 1 || rePushRes.ProgressRestored != 1)
                        throw new Exception($"Expected progress restore on re-push: {rePushRes}");
                    var restoredBook = dev.ScanLibrary(tmpDev).First(b => b.Filename == "devonly.txt");
                    if (Math.Abs(restoredBook.ProgressPercent - 42.5) > 0.1)
                        throw new Exception($"Expected restored progress 42.5%, got {restoredBook.ProgressPercent}");

                    // Capture archive test (.opg -> PNG in library/captures/)
                    string capOut = libSvc.ArchiveDeviceCapture(tmpDev, tmpLib, "shot1.opg", dev);
                    if (!File.Exists(Path.Combine(tmpLib, "captures", capOut)) || !capOut.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                        throw new Exception("Capture archive failed");

                    // Live progress sync test (device state -> library/progress/ -> LoadLocalLibrary)
                    string tmpProgSyncLib = Path.Combine(tmpLib, "sync_prog_check");
                    libSvc.EnsureLibraryStructure(tmpProgSyncLib);
                    File.WriteAllText(Path.Combine(tmpProgSyncLib, "books", "devonly.txt"), "Chapter 1\nHello picco device.");
                    int syncedProg = libSvc.SyncAllReadingProgressFromDevice(tmpDev, tmpProgSyncLib, dev);
                    if (syncedProg < 1)
                        throw new Exception($"Expected SyncAllReadingProgressFromDevice to copy >= 1 state, got {syncedProg}");
                    var syncedLocal = libSvc.LoadLocalLibrary(tmpProgSyncLib, dev);
                    var syncedBook = syncedLocal.Books.FirstOrDefault(b => b.Filename == "devonly.txt");
                    if (syncedBook is null || Math.Abs(syncedBook.ProgressPercent - 42.5) > 0.1)
                        throw new Exception($"Expected synced progress 42.5%, got {syncedBook?.ProgressPercent}");

                    // Persistent Books Finished log test (>= 98%, Latest order, survives file deletion)
                    string finLib = Path.Combine(tmpLib, "finished_check");
                    string finDev = Path.Combine(tmpDev, "finished_dev");
                    libSvc.EnsureLibraryStructure(finLib);
                    Directory.CreateDirectory(Path.Combine(finDev, ".onyx", "u1", "local", "books", "fin1"));
                    Directory.CreateDirectory(Path.Combine(finDev, ".onyx", "u1", "local", "books", "fin2"));
                    File.WriteAllText(Path.Combine(finDev, ".onyx", "u1", "local", "books", "fin1", "state.json"),
                        JsonSerializer.Serialize(new { path = "/books/Older Book.opub", title = "Older Book", author = "Author A", progressPercent = 100.0, finished = true, lastOpenedAt = 1790000000L, pageTurnsTotal = 250 }));
                    File.WriteAllText(Path.Combine(finDev, ".onyx", "u1", "local", "books", "fin2", "state.json"),
                        JsonSerializer.Serialize(new { path = "/books/Newer Book.opub", title = "Newer Book", author = "Author B", progressPercent = 98.5, finished = false, lastOpenedAt = 1798000000L, pageTurnsTotal = 180 }));
                    var finList = libSvc.SyncFinishedBooks(finLib, Array.Empty<PiccoBookEntry>(), finDev, dev);
                    if (finList.Count != 2 || finList[0].Title != "Newer Book" || finList[1].Title != "Older Book")
                        throw new Exception($"Unexpected finished books list/order: {string.Join(", ", finList.Select(f => f.Title))}");
                    Directory.Delete(finDev, recursive: true);
                    var persistedFin = libSvc.LoadFinishedBooks(finLib);
                    if (persistedFin.Count != 2 || persistedFin[0].Author != "Author B")
                        throw new Exception("Finished books log did not persist after device removal");

                    // Local Catalog (Metadata, Collections & Transfer Queue) + Subject Classifier tests
                    var cat = libSvc.LoadCatalog(finLib);
                    libSvc.SetBookMeta(finLib, cat, "Dracula.opub", "Fiction", new[] { "Horror", "Gothic", "horror" });
                    var col = libSvc.CreateCollection(finLib, cat, "Weekend Reads");
                    if (!libSvc.AddBookToCollection(finLib, cat, col.Id, "Dracula.opub"))
                        throw new Exception("Expected AddBookToCollection to return true");
                    if (!libSvc.SetBookQueued(finLib, cat, "Dracula.opub", true))
                        throw new Exception("Expected SetBookQueued(true) to return true");
                    libSvc.RenameCollection(finLib, cat, col.Id, "Late Night");

                    var reloadedCat = libSvc.LoadCatalog(finLib);
                    var dracMeta = libSvc.GetBookMeta(reloadedCat, "Dracula.opub");
                    if (dracMeta.Category != "Fiction" || (dracMeta.Genres?.Count ?? 0) != 2)
                        throw new Exception($"Catalog metadata round-trip failed: {dracMeta}");
                    if (reloadedCat.Collections.Count != 1 || reloadedCat.Collections[0].Name != "Late Night")
                        throw new Exception("Catalog collection rename/round-trip failed");
                    if (!libSvc.IsBookQueued(reloadedCat, "Dracula.opub"))
                        throw new Exception("Catalog transfer queue round-trip failed");
                    libSvc.ClearQueuedStems(finLib, reloadedCat, new[] { PocketLibraryService.SafeStem("Dracula.opub") });
                    if (libSvc.IsBookQueued(libSvc.LoadCatalog(finLib), "Dracula.opub"))
                        throw new Exception("Expected ClearQueuedStems to remove book from queue");
                    libSvc.RemoveBookFromCollection(finLib, reloadedCat, col.Id, "Dracula.opub");
                    libSvc.DeleteCollection(finLib, reloadedCat, col.Id);
                    if (libSvc.LoadCatalog(finLib).Collections.Count != 0)
                        throw new Exception("Expected DeleteCollection to remove collection");

                    var ficSug = PiccoFormatsService.ClassifySubjects(new[] { "Accessible book", "Protected DAISY", "Fiction", "Gothic horror", "Vampires" }, new[] { "823.8" });
                    if (ficSug.Category != "Fiction" || ficSug.DeweyCode != "823.8" || !ficSug.Genres.Any(g => g.Contains("Horror", StringComparison.OrdinalIgnoreCase)))
                        throw new Exception($"Unexpected fiction suggestion: {ficSug}");
                    var nfSug = PiccoFormatsService.ClassifySubjects(new[] { "Philosophy", "Game theory", "Internet Archive", "Non-Fiction" });
                    if (nfSug.Category != "Nonfiction" || nfSug.Genres.Count == 0 || DeweyDecimalCatalog.GetClassCode(nfSug.DeweyCode) != "100")
                        throw new Exception($"Unexpected nonfiction suggestion: {nfSug}");
                    if (DeweyDecimalCatalog.NormalizeDeweyCode("823.80") != "823.8" ||
                        DeweyDecimalCatalog.NormalizeDeweyCode("823/.8") != "823.8" ||
                        DeweyDecimalCatalog.GetClassCode("823.8") != "800" ||
                        DeweyDecimalCatalog.GetClassCode("128") != "100" ||
                        DeweyDecimalCatalog.GetClassCode("005.13") != "000" ||
                        DeweyDecimalCatalog.InferCategoryFromDewey("823.8") != "Fiction" ||
                        DeweyDecimalCatalog.InferCategoryFromDewey("128") != "Nonfiction")
                        throw new Exception("DeweyDecimalCatalog normalization/class/category lookup failed");
                    var sciFiSug = PiccoFormatsService.ClassifySubjects(new[] { "Fiction / Science Fiction / Space Opera" });
                    if (sciFiSug.Category != "Fiction" || sciFiSug.DeweyCode != "800")
                        throw new Exception($"Compound science fiction misclassified: {sciFiSug}");
                    var histFicSug = PiccoFormatsService.ClassifySubjects(new[] { "Historical fiction", "England", "19th century" });
                    if (histFicSug.Category != "Fiction" || histFicSug.Genres.Any(g => g.Contains("England", StringComparison.OrdinalIgnoreCase) || g.Contains("Century", StringComparison.OrdinalIgnoreCase)))
                        throw new Exception($"Historical fiction / noisy genre filter failed: {histFicSug}");
                    string falsePos = PiccoFormatsService.InferDeweyCode(new[] { "Earth", "Heart", "Forward", "Flaw", "Aftermath" }, null, "", "The Earth Moves Forward");
                    if (falsePos != "")
                        throw new Exception($"Word-boundary Dewey false positive: {falsePos}");
                    if (PiccoFormatsService.PickBestDdc(new[] { "028", "823.8", "823/.8", "100" }) != "823.8")
                        throw new Exception("PickBestDdc failed modal class selection");
                    var (cleanedT, shortT) = PiccoFormatsService.CleanSearchTitle("BW Awake_ The Practice of Critical Thinking (2nd Edition) - John Doe", "John Doe");
                    if (cleanedT.Contains('_') || cleanedT.StartsWith("BW ") || cleanedT.Contains("2nd Edition") || cleanedT.Contains("John Doe") || shortT.Length == 0)
                        throw new Exception($"CleanSearchTitle failed: ({cleanedT}, {shortT})");
                    if (PiccoFormatsService.ExtractIsbn(new[] { "urn:uuid:11111111-2222-3333-4444-555555555555", "urn:isbn:978-0-14-143960-0" }) != "9780141439600")
                        throw new Exception("ExtractIsbn failed");
                    libSvc.SetBookDewey(finLib, reloadedCat, "Dracula.opub", "823.8");
                    var deweyReloaded = libSvc.LoadCatalog(finLib);
                    if (libSvc.GetBookMeta(deweyReloaded, "Dracula.opub").DeweyCode != "823.8" ||
                        libSvc.GetBookDeweyClass(deweyReloaded, "Dracula.opub") != "800")
                        throw new Exception("Catalog DeweyCode round-trip failed");

                    // Smart device cache round-trip & auto-pruning tests
                    libSvc.SetBookQueued(finLib, deweyReloaded, "Dracula.opub", true);
                    libSvc.UpdateKnownDeviceBooks(finLib, deweyReloaded, new[] { "Dracula.opub" });
                    var cacheCat = libSvc.LoadCatalog(finLib);
                    if (!libSvc.IsBookKnownOnDevice(cacheCat, "Dracula.opub") || libSvc.IsBookQueued(cacheCat, "Dracula.opub") || cacheCat.LastDeviceSyncUtc is null)
                        throw new Exception("Smart device cache failed to record device book or prune queued stem");
                    libSvc.SetBookPendingRemoval(finLib, cacheCat, "Dracula.opub", true);
                    if (!libSvc.IsBookPendingRemoval(libSvc.LoadCatalog(finLib), "Dracula.opub"))
                        throw new Exception("Pending removal flag failed round-trip");
                    libSvc.UpdateKnownDeviceBooks(finLib, libSvc.LoadCatalog(finLib), Array.Empty<string>());
                    var afterRemCat = libSvc.LoadCatalog(finLib);
                    if (libSvc.IsBookKnownOnDevice(afterRemCat, "Dracula.opub") || libSvc.IsBookPendingRemoval(afterRemCat, "Dracula.opub"))
                        throw new Exception("Smart device cache failed to clear removed book / pending removal flag");

                    Console.WriteLine("  PASS mock Library <-> Device sync, progress backup/restore, catalog & capture archive");
                }
                finally
                {
                    if (Directory.Exists(tmpLib)) Directory.Delete(tmpLib, recursive: true);
                    if (Directory.Exists(tmpDev)) Directory.Delete(tmpDev, recursive: true);
                }
            }
            finally
            {
                if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
            }

            Console.WriteLine("[4/6] Testing EPUB -> OPUB converter & BFPE validator...");
            string convTmp = Path.Combine(Path.GetTempPath(), $"picco_opub_test_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(Path.Combine(convTmp, "books"));
                Directory.CreateDirectory(Path.Combine(convTmp, ".onyx"));

                string generatedSampleEpub = Path.Combine(convTmp, "sample_selftest.epub");
                WriteSyntheticSampleEpub(generatedSampleEpub, styled);

                var testEpubs = new List<string> { generatedSampleEpub };

                foreach (string srcEpubPath in testEpubs)
                {
                    OpubConvertResult res = dev.ImportEpubAsOpub(convTmp, srcEpubPath, new OpubConvertOptions());
                    OpubValidationReport rep = OpubConverterService.ValidateOpub(res.OutputPath);
                    if (!rep.Valid || !rep.CoverDecoded || rep.ChapterCount < 1 || rep.ParagraphCount < 1)
                        throw new Exception($"Generated .opub validation failed for {Path.GetFileName(srcEpubPath)}: {rep.Summary}");
                    OpubMetaResult? om = OpubConverterService.ReadOpubMeta(res.OutputPath);
                    if (om is null || string.IsNullOrWhiteSpace(om.Title))
                        throw new Exception($"Missing .opub metadata for {Path.GetFileName(srcEpubPath)}");
                    EpubMetaResult emCheck = PiccoFormatsService.ReadEpubMeta(srcEpubPath);
                    if (emCheck.Isbn != "9780141439600" || !(emCheck.Subjects?.Contains("Science fiction", StringComparer.OrdinalIgnoreCase) ?? false))
                        throw new Exception($"EPUB ISBN/subject extraction failed: isbn='{emCheck.Isbn}', subjects={string.Join(",", emCheck.Subjects ?? new List<string>())}");
                    Console.WriteLine($"  PASS convert {Path.GetFileName(srcEpubPath)} -> {res.OutputBytes:N0} B ({rep.ChapterCount} ch, {rep.ParagraphCount} paras)");
                    var (_, reindexedCount) = OpubConverterService.RebuildOpubProgressSlots(res.OutputPath);
                    OpubValidationReport reRep = OpubConverterService.ValidateOpub(res.OutputPath);
                    if (!reRep.Valid || reindexedCount < 1)
                        throw new Exception($"Re-indexed .opub validation failed for {Path.GetFileName(srcEpubPath)}: {reRep.Summary}");
                    OpubConverterService.UpdateOpubMetadata(res.OutputPath, "Edited Self Test Title", "Custom Author");
                    OpubValidationReport metaRep = OpubConverterService.ValidateOpub(res.OutputPath);
                    OpubMetaResult? metaAfter = OpubConverterService.ReadOpubMeta(res.OutputPath);
                    if (!metaRep.Valid || metaAfter is null || metaAfter.Title != "Edited Self Test Title" || metaAfter.Author != "Custom Author")
                        throw new Exception($"Updated .opub metadata check failed: {metaRep.Summary}, title={metaAfter?.Title}, author={metaAfter?.Author}");
                }

                // Deterministic OCR-scan test: 14 tiny front-matter paragraphs + 140 long body paragraphs
                var ocrParas = new List<(uint Ch, uint Para, long Weight)>();
                for (uint i = 0; i < 14; i++) ocrParas.Add((i, 0, 100));
                for (uint i = 0; i < 140; i++) ocrParas.Add((14 + i, 0, 1600));
                var ocrSlots = OpubConverterService.BuildWeightedProgressSlots(ocrParas);
                if (ocrSlots[0] != (0u, 0u) || ocrSlots[^1] != (153u, 0u))
                    throw new Exception("Weighted progress slots missing start/end boundary");
                for (int si = 1; si < ocrSlots.Count; si++)
                {
                    if (ocrSlots[si].Ch < ocrSlots[si - 1].Ch ||
                        (ocrSlots[si].Ch == ocrSlots[si - 1].Ch && ocrSlots[si].Para <= ocrSlots[si - 1].Para))
                        throw new Exception("Weighted progress slots not strictly increasing");
                }
                int fmSlots = ocrSlots.Count(s => s.Ch < 14);
                double fmPct = 100.0 * fmSlots / ocrSlots.Count;
                if (fmPct > 4.0)
                    throw new Exception($"Expected front-matter slots <= 4%, got {fmPct:0.0}% ({fmSlots}/{ocrSlots.Count})");
                Console.WriteLine($"  PASS weighted progress slots (OCR front-matter: {fmSlots}/{ocrSlots.Count} = {fmPct:0.0}%)");

                var scanned = dev.ScanLibrary(convTmp);
                if (scanned.Count != testEpubs.Count || scanned.Any(b => b.Format != "OPUB" || !b.HasCover))
                    throw new Exception("Mock SD scan did not recognize converted .opub books with covers.");
                foreach (var bk in scanned)
                {
                    using SKBitmap? cov = dev.LoadBookCoverBitmap(convTmp, bk);
                    if (cov is null || cov.Width < 100) throw new Exception($"Failed to load cover from generated {bk.Filename}");
                }
                Console.WriteLine("  PASS converter & validator");
            }
            finally
            {
                if (Directory.Exists(convTmp)) Directory.Delete(convTmp, recursive: true);
            }

            Console.WriteLine("[5/6] Testing AppSettings, OPUB->EPUB, and progress carry-over...");
            string carryTmp = Path.Combine(Path.GetTempPath(), $"picco_carry_test_{Guid.NewGuid():N}");
            try
            {
                string settingsJsonPath = Path.Combine(carryTmp, "app_settings.json");
                var defSettings = PiccoAppSettings.Load(settingsJsonPath);
                if (!defSettings.ConvertToOpubOnImport || !defSettings.CarryOverProgressOnConvert || !defSettings.CheckForUpdatesOnLaunch || !defSettings.AutoSyncFonts || defSettings.DisabledBundledFonts.Count != 0 || defSettings.CoverScraperSource != "auto" || defSettings.ThemeId != "cyber")
                    throw new Exception("AppSettings defaults mismatch");
                if (ThemeService.OrderedPalettes.Count != 14)
                    throw new Exception($"Expected 14 Cedar themes, got {ThemeService.OrderedPalettes.Count}");
                defSettings.CoverScraperSource = "applebooks";
                defSettings.ThemeId = "matcha_moss";
                defSettings.CheckForUpdatesOnLaunch = false;
                defSettings.AutoSyncFonts = false;
                defSettings.DisabledBundledFonts.Add("opendyslexic3");
                PiccoAppSettings.Save(defSettings, settingsJsonPath);
                var reloaded = PiccoAppSettings.Load(settingsJsonPath);
                if (reloaded.CoverScraperSource != "applebooks" || reloaded.ThemeId != "matcha_moss" || reloaded.CheckForUpdatesOnLaunch || reloaded.AutoSyncFonts || !reloaded.DisabledBundledFonts.Contains("opendyslexic3"))
                    throw new Exception("AppSettings Save/Load round-trip mismatch");

                if (AppVersionInfo.CompareVersions("1.0.1", "1.0.0") <= 0 ||
                    AppVersionInfo.CompareVersions("1.0.0", "1.0.0") != 0 ||
                    AppVersionInfo.CompareVersions("0.9.9", "1.0.0") >= 0)
                    throw new Exception("AppVersionInfo.CompareVersions check failed");
                var curBuild = new PocketBuildInfo { Version = "1.0.0", BuildId = "dev" };
                if (!AppUpdaterService.IsNewerBuild(new AppUpdateManifest { Version = "1.1.0", BuildId = "b2" }, curBuild) ||
                    AppUpdaterService.IsNewerBuild(new AppUpdateManifest { Version = "1.0.0", BuildId = "b1" }, curBuild) ||
                    AppUpdaterService.IsNewerBuild(new AppUpdateManifest { Version = "0.9.0", BuildId = "b0" }, curBuild))
                    throw new Exception("AppUpdaterService.IsNewerBuild check failed");

                string sampleSrc = Path.Combine(carryTmp, "synthetic_carry.epub");
                WriteSyntheticSampleEpub(sampleSrc, styled);
                {
                    Directory.CreateDirectory(Path.Combine(carryTmp, "books"));
                    string stateRoot = Path.Combine(carryTmp, ".onyx", "u1", "local", "books");
                    string oldBookKey = "deadbeef1234567890abcdef12345678";
                    Directory.CreateDirectory(Path.Combine(stateRoot, oldBookKey, "details"));
                    File.Copy(sampleSrc, Path.Combine(carryTmp, "books", "sample.epub"));
                    File.WriteAllText(
                        Path.Combine(stateRoot, oldBookKey, "state.json"),
                        "{\"version\":1,\"path\":\"/books/sample.epub\",\"title\":\"Self Test Book\",\"author\":\"Pocket Shelf\",\"lastOpenedAt\":1796760000,\"progressPercent\":42.5,\"finished\":false,\"pageTurnsTotal\":110}"
                    );
                    File.WriteAllText(Path.Combine(stateRoot, oldBookKey, "details", "2026-W50.json"), "{\"test\":true}");

                    OpubConvertResult opRes = dev.ConvertDeviceEpubToOpub(carryTmp, "sample.epub", new OpubConvertOptions(), deleteOriginalEpub: true, carryOverProgress: true);
                    string expectedKey = opRes.BookId.StartsWith("urn:uuid:", StringComparison.OrdinalIgnoreCase) ? opRes.BookId["urn:uuid:".Length..] : opRes.BookId;
                    string opStatePath = Path.Combine(stateRoot, expectedKey, "state.json");
                    if (!File.Exists(opStatePath) || !File.Exists(Path.Combine(stateRoot, expectedKey, "details", "2026-W50.json")))
                        throw new Exception("EPUB->OPUB state/details carry-over files missing");

                    var libAfterOpub = dev.ScanLibrary(carryTmp);
                    if (libAfterOpub.Count != 1 || Math.Abs(libAfterOpub[0].ProgressPercent - 42.5) > 0.01)
                        throw new Exception($"Expected 42.5% carried over to OPUB, got {libAfterOpub.FirstOrDefault()?.ProgressPercent}");

                    OpubConvertResult backRes = dev.ConvertDeviceOpubToEpub(carryTmp, "sample.opub", deleteOriginalOpub: true, carryOverProgress: true);
                    var libAfterEpub = dev.ScanLibrary(carryTmp);
                    if (libAfterEpub.Count != 1 || libAfterEpub[0].Format != "EPUB" || Math.Abs(libAfterEpub[0].ProgressPercent - 42.5) > 0.01)
                        throw new Exception($"Expected 42.5% carried over back to EPUB, got {libAfterEpub.FirstOrDefault()?.ProgressPercent}");
                    Console.WriteLine("  PASS bidirectional EPUB <-> OPUB progress carry-over (42.5%)");
                }
            }
            finally
            {
                if (Directory.Exists(carryTmp)) Directory.Delete(carryTmp, recursive: true);
            }

            Console.WriteLine("[6/6] Testing Markdown (.md), Plain Text (.txt), and RTF (.rtf) -> OPUB...");
            string docTmp = Path.Combine(Path.GetTempPath(), $"picco_doc_test_{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(docTmp);
                using (var imgBmp = new SKBitmap(120, 80, SKColorType.Gray8, SKAlphaType.Opaque))
                {
                    using (var ic = new SKCanvas(imgBmp)) ic.Clear(new SKColor(180, 180, 180));
                    File.WriteAllBytes(Path.Combine(docTmp, "diagram.png"), PiccoFormatsService.ToPngBytes(imgBmp));
                }

                string mdPath = Path.Combine(docTmp, "notes.md");
                File.WriteAllText(mdPath, """
                    ---
                    title: Field Notes on E-Ink
                    author: Ada Lovelace
                    ---

                    # Chapter One

                    This has **bold words**, *italic emphasis*, `inlineCode()`, and a [Reference Link](https://example.com).

                    > [!NOTE]
                    > Callouts should read cleanly on a tiny screen.

                    | Metric | Value |
                    | --- | --- |
                    | PPI | 235 |
                    | Size | 3.97in |

                    - [x] Done task
                    - [ ] Open item

                    1. First ordered step
                    2. Second ordered step

                    ```python
                    print("hello picco")
                    ```

                    ![Diagram](diagram.png)

                    # Chapter Two

                    Second chapter prose.
                    """);

                string mdOpub = Path.Combine(docTmp, "notes.opub");
                OpubConvertResult mdRes = OpubConverterService.ConvertDocumentToOpub(mdPath, mdOpub);
                OpubValidationReport mdRep = OpubConverterService.ValidateOpub(mdOpub);
                if (!mdRep.Valid || !mdRep.CoverDecoded || mdRes.Title != "Field Notes on E-Ink" || mdRes.Author != "Ada Lovelace" || mdRep.ChapterCount < 3)
                    throw new Exception($"Markdown conversion failed: valid={mdRep.Valid} {mdRep.Summary}, ch={mdRep.ChapterCount}, title={mdRes.Title}");

                // Roundtrip back to EPUB XML to confirm zero raw markdown syntax leaked and inline formatting rendered cleanly
                string mdRoundtripEpub = Path.Combine(docTmp, "notes_rt.epub");
                OpubConverterService.ConvertOpubToEpub(mdOpub, mdRoundtripEpub);
                using (var z = System.IO.Compression.ZipFile.OpenRead(mdRoundtripEpub))
                {
                    var allXhtml = new System.Text.StringBuilder();
                    foreach (var ent in z.Entries.Where(e => e.FullName.EndsWith(".xhtml")))
                    {
                        using var sr = new StreamReader(ent.Open());
                        allXhtml.Append(sr.ReadToEnd());
                    }
                    string txt = allXhtml.ToString();
                    if (txt.Contains("**bold") || txt.Contains("[!NOTE]") || txt.Contains("https://example.com") || txt.Contains("```") || txt.Contains("author: Ada"))
                        throw new Exception("Raw markdown syntax leaked into rendered OPUB output.");
                    if (!txt.Contains("<strong>bold words</strong>") || !txt.Contains("<em>italic emphasis</em>") || !txt.Contains("NOTE:") || !txt.Contains("235") || !txt.Contains("Reference Link"))
                        throw new Exception("Rendered Markdown formatting missing in OPUB output.");
                }
                Console.WriteLine($"  PASS Markdown -> OPUB ({mdRes.OutputBytes:N0} B, {mdRep.ChapterCount} ch, {mdRep.ResourceCount} res)");

                string txtPath = Path.Combine(docTmp, "Jules Verne - Short Tale.txt");
                File.WriteAllText(txtPath, "Chapter 1\n\nThis is a hard-wrapped\nparagraph of prose that\nshould flow smoothly.\n\nChapter 2\n\nFinal chapter line.");
                string txtOpub = Path.Combine(docTmp, "tale.opub");
                OpubConvertResult txtRes = OpubConverterService.ConvertDocumentToOpub(txtPath, txtOpub);
                OpubValidationReport txtRep = OpubConverterService.ValidateOpub(txtOpub);
                if (!txtRep.Valid || !txtRep.CoverDecoded || txtRes.Author != "Jules Verne" || txtRep.ChapterCount < 3)
                    throw new Exception($"TXT conversion failed: {txtRep.Summary}, ch={txtRep.ChapterCount}, author={txtRes.Author}");
                Console.WriteLine($"  PASS TXT -> OPUB ({txtRes.OutputBytes:N0} B, {txtRep.ChapterCount} ch)");

                string rtfPath = Path.Combine(docTmp, "essay.rtf");
                File.WriteAllText(rtfPath, @"{\rtf1\ansi{\info{\title Rich Essay}{\author M. Shelley}}{\fs36 Chapter I\par}\pard It was a {\b dark} and {\i stormy} night\emdash indeed.\par}");
                string rtfOpub = Path.Combine(docTmp, "essay.opub");
                OpubConvertResult rtfRes = OpubConverterService.ConvertDocumentToOpub(rtfPath, rtfOpub);
                OpubValidationReport rtfRep = OpubConverterService.ValidateOpub(rtfOpub);
                if (!rtfRep.Valid || !rtfRep.CoverDecoded || rtfRes.Title != "Rich Essay" || rtfRes.Author != "M. Shelley")
                    throw new Exception($"RTF conversion failed: {rtfRep.Summary}, title={rtfRes.Title}, author={rtfRes.Author}");
                Console.WriteLine($"  PASS RTF -> OPUB ({rtfRes.OutputBytes:N0} B, {rtfRep.ChapterCount} ch)");
            }
            finally
            {
                if (Directory.Exists(docTmp)) Directory.Delete(docTmp, recursive: true);
            }

                    if (DeweyDecimalCatalog.FindClass("800")?.ShortName != "Literature")
                        throw new Exception("Dewey 800 ShortName should be 'Literature'");
                    var vTop = PocketShelf.Controls.VirtualizedCardGrid.ComputeVisibleRange(
                        itemCount: 500,
                        viewportW: 900,
                        viewportH: 600,
                        scrollY: 0,
                        gridOriginY: 10,
                        cardW: 170,
                        cardH: 255,
                        gapX: 14,
                        gapY: 16,
                        padding: new Avalonia.Thickness(20, 10, 20, 24),
                        overscanRows: 2);
                    int vTopCount = vTop.LastIndex - vTop.FirstIndex + 1;
                    if (vTop.Columns != 4 || vTop.FirstIndex != 0 || vTopCount <= 0 || vTopCount > 24)
                        throw new Exception($"VirtualizedCardGrid top range unexpected: {vTop} (count={vTopCount})");
                    var vMid = PocketShelf.Controls.VirtualizedCardGrid.ComputeVisibleRange(
                        itemCount: 500,
                        viewportW: 900,
                        viewportH: 600,
                        scrollY: 10000,
                        gridOriginY: 10,
                        cardW: 170,
                        cardH: 255,
                        gapX: 14,
                        gapY: 16,
                        padding: new Avalonia.Thickness(20, 10, 20, 24),
                        overscanRows: 2);
                    int vMidCount = vMid.LastIndex - vMid.FirstIndex + 1;
                    if (vMid.FirstIndex <= 100 || vMid.LastIndex >= 300 || vMidCount <= 0 || vMidCount > 36)
                        throw new Exception($"VirtualizedCardGrid mid range unexpected: {vMid} (count={vMidCount})");
                    Console.WriteLine($"  PASS VirtualizedCardGrid range math (top={vTopCount}/500, mid={vMidCount}/500, cols={vTop.Columns})");

                    Console.WriteLine("ALL C# TESTS PASSED");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"SELF-TEST FAILED: {ex}");
            return 1;
        }
    }

    private static void WriteSyntheticSampleEpub(string path, SKBitmap coverBmp)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create);

        var mime = zip.CreateEntry("mimetype", System.IO.Compression.CompressionLevel.NoCompression);
        using (var sw = new StreamWriter(mime.Open(), new System.Text.UTF8Encoding(false)))
            sw.Write("application/epub+zip");

        var container = zip.CreateEntry("META-INF/container.xml");
        using (var sw = new StreamWriter(container.Open(), System.Text.Encoding.UTF8))
            sw.Write("""
                <?xml version="1.0" encoding="UTF-8"?>
                <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
                  <rootfiles>
                    <rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/>
                  </rootfiles>
                </container>
                """);

        var opf = zip.CreateEntry("OEBPS/content.opf");
        using (var sw = new StreamWriter(opf.Open(), System.Text.Encoding.UTF8))
            sw.Write("""
                <?xml version="1.0" encoding="UTF-8"?>
                <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="uid">
                  <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                    <dc:identifier id="uid">urn:uuid:11111111-2222-3333-4444-555555555555</dc:identifier>
                    <dc:identifier>urn:isbn:978-0-14-143960-0</dc:identifier>
                    <dc:subject>Fiction / Science fiction</dc:subject>
                    <dc:title>Self Test Book</dc:title>
                    <dc:creator>Pocket Shelf</dc:creator>
                    <dc:language>en</dc:language>
                    <meta name="cover" content="cover-img"/>
                  </metadata>
                  <manifest>
                    <item id="ch1" href="ch1.xhtml" media-type="application/xhtml+xml"/>
                    <item id="cover-img" href="cover.jpg" media-type="image/jpeg" properties="cover-image"/>
                  </manifest>
                  <spine>
                    <itemref idref="ch1"/>
                  </spine>
                </package>
                """);

        var ch1 = zip.CreateEntry("OEBPS/ch1.xhtml");
        using (var sw = new StreamWriter(ch1.Open(), System.Text.Encoding.UTF8))
            sw.Write("""
                <?xml version="1.0" encoding="UTF-8"?>
                <html xmlns="http://www.w3.org/1999/xhtml">
                  <head><title>Chapter 1</title></head>
                  <body><h1>Chapter 1</h1><p>Hello from Linux self-test.</p></body>
                </html>
                """);

        var cov = zip.CreateEntry("OEBPS/cover.jpg");
        using (var cs = cov.Open())
            cs.Write(PiccoFormatsService.ToJpegBytes(coverBmp, 85));
    }
}
