using System.IO.Compression;
using System.Net;
using System.Text;
using SkiaSharp;

namespace PocketShelf.Services;

public sealed record GeneratedGameBook(
    string Filename,
    string OutputPath,
    string Title,
    string Author,
    string DeweyCode,
    string Category,
    List<string> Genres,
    OpubConvertResult Result,
    OpubValidationReport Validation
);

public static class PiccoGamesService
{
    private const int CoverW = 480;
    private const int CoverH = 720;
    private const int PageImgW = 400;
    private const int PageImgH = 560;

    private static SKTypeface BoldFont() =>
        SKTypeface.FromFamilyName("DejaVu Sans", SKFontStyle.Bold)
        ?? SKTypeface.FromFamilyName("Liberation Sans", SKFontStyle.Bold)
        ?? SKTypeface.FromFamilyName("Arial", SKFontStyle.Bold)
        ?? SKTypeface.Default;

    private static SKTypeface RegularFont() =>
        SKTypeface.FromFamilyName("DejaVu Sans", SKFontStyle.Normal)
        ?? SKTypeface.FromFamilyName("Liberation Sans", SKFontStyle.Normal)
        ?? SKTypeface.FromFamilyName("Arial", SKFontStyle.Normal)
        ?? SKTypeface.Default;

    private static SKTypeface SerifBoldFont() =>
        SKTypeface.FromFamilyName("DejaVu Serif", SKFontStyle.Bold)
        ?? SKTypeface.FromFamilyName("Liberation Serif", SKFontStyle.Bold)
        ?? SKTypeface.FromFamilyName("Georgia", SKFontStyle.Bold)
        ?? BoldFont();

    private static byte[] EncodePng(SKBitmap bmp)
    {
        using SKImage img = SKImage.FromBitmap(bmp);
        using SKData data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static void DrawCenteredText(SKCanvas c, string text, float cx, float y, SKPaint paint)
    {
        float w = paint.MeasureText(text);
        c.DrawText(text, cx - w / 2f, y, paint);
    }

    private static void DrawDoubleFrame(SKCanvas c, int w, int h, int pad, SKColor color)
    {
        using var outer = new SKPaint { Color = color, Style = SKPaintStyle.Stroke, StrokeWidth = 4f, IsAntialias = true };
        using var inner = new SKPaint { Color = color, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true };
        c.DrawRect(pad, pad, w - pad * 2, h - pad * 2, outer);
        c.DrawRect(pad + 9, pad + 9, w - (pad + 9) * 2, h - (pad + 9) * 2, inner);
    }

    private static void DrawWrappedCentered(SKCanvas c, string text, float cx, float startY, float maxW, float lineStep, SKPaint paint)
    {
        string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var line = new StringBuilder();
        float y = startY;
        foreach (string w in words)
        {
            string cand = line.Length == 0 ? w : $"{line} {w}";
            if (paint.MeasureText(cand) > maxW && line.Length > 0)
            {
                DrawCenteredText(c, line.ToString(), cx, y, paint);
                y += lineStep;
                line.Clear().Append(w);
            }
            else
            {
                line.Clear().Append(cand);
            }
        }
        if (line.Length > 0)
            DrawCenteredText(c, line.ToString(), cx, y, paint);
    }

    // --- Minimal Self-Contained EPUB Packager ---

    private sealed record EpubPage(string Id, string Filename, string TocTitle, string BodyHtml);

    private static void BuildTempEpub(
        string outPath,
        string uid,
        string title,
        string author,
        string css,
        IReadOnlyList<EpubPage> pages,
        IReadOnlyDictionary<string, byte[]> images)
    {
        if (File.Exists(outPath)) File.Delete(outPath);
        using FileStream fs = File.Open(outPath, FileMode.Create, FileAccess.Write);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        var utf8 = new UTF8Encoding(false);

        void AddText(string entryName, string content, CompressionLevel level = CompressionLevel.Optimal)
        {
            ZipArchiveEntry e = zip.CreateEntry(entryName, level);
            using Stream s = e.Open();
            byte[] b = utf8.GetBytes(content);
            s.Write(b, 0, b.Length);
        }

        AddText("mimetype", "application/epub+zip", CompressionLevel.NoCompression);
        AddText("META-INF/container.xml",
            """
            <?xml version="1.0" encoding="UTF-8"?>
            <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
              <rootfiles>
                <rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/>
              </rootfiles>
            </container>
            """);
        AddText("OEBPS/style.css", css);

        var manifest = new StringBuilder();
        manifest.AppendLine("    <item id=\"ncx\" href=\"toc.ncx\" media-type=\"application/x-dtbncx+xml\"/>");
        manifest.AppendLine("    <item id=\"nav\" href=\"nav.xhtml\" media-type=\"application/xhtml+xml\" properties=\"nav\"/>");
        manifest.AppendLine("    <item id=\"css\" href=\"style.css\" media-type=\"text/css\"/>");

        int imgIdx = 0;
        foreach (var kv in images)
        {
            ZipArchiveEntry e = zip.CreateEntry($"OEBPS/{kv.Key}", CompressionLevel.NoCompression);
            using (Stream s = e.Open())
                s.Write(kv.Value, 0, kv.Value.Length);
            manifest.AppendLine($"    <item id=\"img{imgIdx++}\" href=\"{WebUtility.HtmlEncode(kv.Key)}\" media-type=\"image/png\"/>");
        }

        var spine = new StringBuilder();
        var ncxPoints = new StringBuilder();
        var navItems = new StringBuilder();

        for (int i = 0; i < pages.Count; i++)
        {
            EpubPage p = pages[i];
            manifest.AppendLine($"    <item id=\"{p.Id}\" href=\"{p.Filename}\" media-type=\"application/xhtml+xml\"/>");
            spine.AppendLine($"    <itemref idref=\"{p.Id}\"/>");
            ncxPoints.AppendLine($"    <navPoint id=\"np{i + 1}\" playOrder=\"{i + 1}\"><navLabel><text>{WebUtility.HtmlEncode(p.TocTitle)}</text></navLabel><content src=\"{p.Filename}\"/></navPoint>");
            navItems.AppendLine($"      <li><a href=\"{p.Filename}\">{WebUtility.HtmlEncode(p.TocTitle)}</a></li>");

            string xhtml =
                $"""
                 <?xml version="1.0" encoding="UTF-8"?>
                 <!DOCTYPE html>
                 <html xmlns="http://www.w3.org/1999/xhtml">
                 <head><title>{WebUtility.HtmlEncode(p.TocTitle)}</title><link rel="stylesheet" type="text/css" href="style.css"/></head>
                 <body>
                 {p.BodyHtml}
                 </body>
                 </html>
                 """;
            AddText($"OEBPS/{p.Filename}", xhtml);
        }

        string opf =
            $"""
             <?xml version="1.0" encoding="UTF-8"?>
             <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="uid">
               <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                 <dc:identifier id="uid">{WebUtility.HtmlEncode(uid)}</dc:identifier>
                 <dc:title>{WebUtility.HtmlEncode(title)}</dc:title>
                 <dc:creator>{WebUtility.HtmlEncode(author)}</dc:creator>
                 <dc:language>en</dc:language>
               </metadata>
               <manifest>
             {manifest}  </manifest>
               <spine toc="ncx">
             {spine}  </spine>
             </package>
             """;
        AddText("OEBPS/content.opf", opf);

        string ncx =
            $"""
             <?xml version="1.0" encoding="UTF-8"?>
             <ncx xmlns="http://www.daisy.org/z3986/2005/ncx/" version="2005-1">
               <head>
                 <meta name="dtb:uid" content="{WebUtility.HtmlEncode(uid)}"/>
                 <meta name="dtb:depth" content="1"/>
               </head>
               <docTitle><text>{WebUtility.HtmlEncode(title)}</text></docTitle>
               <navMap>
             {ncxPoints}  </navMap>
             </ncx>
             """;
        AddText("OEBPS/toc.ncx", ncx);

        string nav =
            $"""
             <?xml version="1.0" encoding="UTF-8"?>
             <!DOCTYPE html>
             <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops">
             <head><title>Contents</title></head>
             <body>
               <nav epub:type="toc" id="toc">
                 <h1>Contents</h1>
                 <ol>
             {navItems}    </ol>
               </nav>
             </body>
             </html>
             """;
        AddText("OEBPS/nav.xhtml", nav);
    }

    // --- Shared Public Entry Point ---

    public static List<GeneratedGameBook> GenerateAllStarterGames(
        string libraryRoot,
        PocketLibraryService library,
        string? previewDir = null)
    {
        library.EnsureLibraryStructure(libraryRoot);
        string booksDir = Path.Combine(libraryRoot, "books");
        Directory.CreateDirectory(booksDir);
        if (!string.IsNullOrWhiteSpace(previewDir))
            Directory.CreateDirectory(previewDir);

        string tmpDir = Path.Combine(Path.GetTempPath(), $"pocket_stacks_games_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);

        try
        {
            var results = new List<GeneratedGameBook>
            {
                BuildPuzzleZine(booksDir, tmpDir, previewDir),
                BuildClockworkLighthouse(booksDir, tmpDir, previewDir),
                BuildTriviaDeck(booksDir, tmpDir, previewDir),
            };

            LibraryCatalogData catalog = library.LoadCatalog(libraryRoot);
            foreach (GeneratedGameBook gb in results)
            {
                library.SetBookMeta(libraryRoot, catalog, gb.Filename, gb.Category, gb.Genres, gb.DeweyCode);
            }

            return results;
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static GeneratedGameBook CompileAndValidate(
        string booksDir,
        string filename,
        string epubPath,
        SKBitmap coverBmp,
        string title,
        string author,
        string deweyCode,
        string category,
        List<string> genres)
    {
        string outOpub = Path.Combine(booksDir, filename);
        var opts = new OpubConvertOptions(
            AlignMode: "left",
            TextIndentEm: 0f,
            CoverStyle: "smart",
            StripToc: false,
            CustomCover: coverBmp,
            TitleOverride: title,
            AuthorOverride: author
        );
        OpubConvertResult res = OpubConverterService.ConvertEpubToOpub(epubPath, outOpub, opts);
        OpubValidationReport val = OpubConverterService.ValidateOpub(outOpub);
        if (!val.Valid)
            throw new InvalidOperationException($"Validation failed for {filename}: {val.Summary}");

        return new GeneratedGameBook(filename, outOpub, title, author, deweyCode, category, genres, res, val);
    }

    // =========================================================================
    // BOOK 1: POCKET PUZZLE ZINE (Chess Mate-in-1/2 + Mazes + Riddles)
    // =========================================================================

    private sealed record ChessPiece(int File, int Rank, char Type, bool IsWhite);
    private sealed record ChessPuzzle(
        string Label,
        string Difficulty,
        string Prompt,
        string SolutionMove,
        string SolutionNote,
        ChessPiece[] Pieces,
        (int File, int Rank) MoveFrom,
        (int File, int Rank) MoveTo
    );

    private static readonly ChessPuzzle[] ChessPuzzles =
    {
        new(
            "CHESS PUZZLE 01", "MATE IN 1", "White to move",
            "1. Ra8#",
            "Back-rank mate! Black's king is trapped behind its own pawns.",
            new[]
            {
                new ChessPiece(6, 0, 'K', true), new ChessPiece(0, 0, 'R', true),
                new ChessPiece(6, 7, 'K', false),
                new ChessPiece(5, 6, 'P', false), new ChessPiece(6, 6, 'P', false), new ChessPiece(7, 6, 'P', false),
            },
            (0, 0), (0, 7)
        ),
        new(
            "CHESS PUZZLE 02", "MATE IN 1", "White to move",
            "1. Qxg7#",
            "Protected by the bishop on f6, the queen delivers mate right beside the king.",
            new[]
            {
                new ChessPiece(6, 0, 'K', true), new ChessPiece(6, 4, 'Q', true), new ChessPiece(5, 5, 'B', true),
                new ChessPiece(6, 7, 'K', false), new ChessPiece(5, 7, 'R', false),
                new ChessPiece(5, 6, 'P', false), new ChessPiece(6, 6, 'P', false), new ChessPiece(7, 6, 'P', false),
            },
            (6, 4), (6, 6)
        ),
        new(
            "CHESS PUZZLE 03", "MATE IN 1", "White to move",
            "1. Nf7#",
            "Smothered mate! Black's rook and pawns block every escape square.",
            new[]
            {
                new ChessPiece(6, 0, 'K', true), new ChessPiece(6, 4, 'N', true),
                new ChessPiece(7, 7, 'K', false), new ChessPiece(6, 7, 'R', false),
                new ChessPiece(6, 6, 'P', false), new ChessPiece(7, 6, 'P', false),
            },
            (6, 4), (5, 6)
        ),
        new(
            "CHESS PUZZLE 04", "MATE IN 1", "White to move",
            "1. Rb8#",
            "Ladder mate! The a7 rook guards rank 7 while Rb8 seals the back rank.",
            new[]
            {
                new ChessPiece(6, 0, 'K', true), new ChessPiece(0, 6, 'R', true), new ChessPiece(1, 0, 'R', true),
                new ChessPiece(4, 7, 'K', false),
            },
            (1, 0), (1, 7)
        ),
        new(
            "CHESS PUZZLE 05", "MATE IN 2", "White to move",
            "1. Qb8+! Nxb8  2. Rd8#",
            "Opera mate! Sacrifice the queen to clear the d-file; Bg5 protects Rd8.",
            new[]
            {
                new ChessPiece(6, 0, 'K', true), new ChessPiece(1, 2, 'Q', true),
                new ChessPiece(3, 0, 'R', true), new ChessPiece(6, 4, 'B', true),
                new ChessPiece(4, 7, 'K', false), new ChessPiece(3, 6, 'N', false),
                new ChessPiece(5, 6, 'P', false), new ChessPiece(6, 6, 'P', false), new ChessPiece(7, 6, 'P', false),
            },
            (1, 2), (1, 7)
        ),
        new(
            "CHESS PUZZLE 06", "MATE IN 2", "White to move",
            "1. Kf7! Kh7  2. Rh1#",
            "Seal the g-file with the king first — then slide the rook to h1 for mate.",
            new[]
            {
                new ChessPiece(5, 5, 'K', true), new ChessPiece(1, 0, 'R', true),
                new ChessPiece(7, 7, 'K', false),
            },
            (5, 5), (5, 6)
        ),
    };

    private static SKBitmap RenderPuzzleZineCover()
    {
        var bmp = new SKBitmap(CoverW, CoverH, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var c = new SKCanvas(bmp);
        SKColor bg = new(0xF6, 0xF5, 0xF0);
        SKColor ink = new(0x16, 0x16, 0x16);
        SKColor mid = new(0x88, 0x88, 0x88);
        c.Clear(bg);
        DrawDoubleFrame(c, CoverW, CoverH, 20, ink);

        using var tagP = new SKPaint { Typeface = BoldFont(), TextSize = 18, Color = ink, IsAntialias = true };
        DrawCenteredText(c, "VOLUME 1  ·  BOOX PICCO EDITION", CoverW / 2f, 84, tagP);

        using var ruleP = new SKPaint { Color = ink, StrokeWidth = 2.5f };
        c.DrawLine(64, 102, CoverW - 64, 102, ruleP);

        using var titleP = new SKPaint { Typeface = SerifBoldFont(), TextSize = 54, Color = ink, IsAntialias = true };
        DrawCenteredText(c, "POCKET", CoverW / 2f, 174, titleP);
        DrawCenteredText(c, "PUZZLE", CoverW / 2f, 232, titleP);
        DrawCenteredText(c, "ZINE", CoverW / 2f, 290, titleP);

        // Mini decorative checkerboard motif (center)
        int sq = 38;
        int gridX = (CoverW - sq * 4) / 2;
        int gridY = 330;
        using var fillDark = new SKPaint { Color = ink, Style = SKPaintStyle.Fill };
        using var fillMid = new SKPaint { Color = mid, Style = SKPaintStyle.Fill };
        using var strokeBox = new SKPaint { Color = ink, Style = SKPaintStyle.Stroke, StrokeWidth = 3f };
        for (int r = 0; r < 4; r++)
        {
            for (int f = 0; f < 4; f++)
            {
                if ((r + f) % 2 == 1)
                    c.DrawRect(gridX + f * sq, gridY + r * sq, sq, sq, fillMid);
            }
        }
        c.DrawRect(gridX, gridY, sq * 4, sq * 4, strokeBox);
        DrawChessPieceVector(c, gridX + sq * 1.5f, gridY + sq * 1.5f, sq * 0.85f, 'N', true);
        DrawChessPieceVector(c, gridX + sq * 2.5f, gridY + sq * 2.5f, sq * 0.85f, 'K', false);

        c.DrawLine(64, 526, CoverW - 64, 526, ruleP);
        using var subP = new SKPaint { Typeface = BoldFont(), TextSize = 18, Color = ink, IsAntialias = true };
        DrawCenteredText(c, "CHESS  ·  MAZES  ·  RIDDLES", CoverW / 2f, 566, subP);

        using var footP = new SKPaint { Typeface = RegularFont(), TextSize = 16, Color = new SKColor(0x44, 0x44, 0x44), IsAntialias = true };
        DrawCenteredText(c, "18 Screen-Sized Puzzles", CoverW / 2f, 608, footP);
        DrawCenteredText(c, "Flip forward one page for solutions", CoverW / 2f, 634, footP);

        using var brandP = new SKPaint { Typeface = BoldFont(), TextSize = 14, Color = new SKColor(0x55, 0x55, 0x55), IsAntialias = true };
        DrawCenteredText(c, "POCKET STACKS", CoverW / 2f, 672, brandP);
        return bmp;
    }

    private static void DrawChessPieceVector(SKCanvas c, float cx, float cy, float size, char type, bool isWhite)
    {
        float r = size * 0.42f;
        SKColor fill = isWhite ? SKColors.White : new SKColor(0x18, 0x18, 0x18);
        SKColor outline = isWhite ? new SKColor(0x12, 0x12, 0x12) : SKColors.White;
        SKColor outerRing = new(0x12, 0x12, 0x12);

        // Crisp circular medallion background on dark/light squares so every piece pops on E-Ink
        using var bgPaint = new SKPaint { Color = isWhite ? new SKColor(0xFF, 0xFF, 0xFF) : new SKColor(0x18, 0x18, 0x18), Style = SKPaintStyle.Fill, IsAntialias = true };
        using var ringPaint = new SKPaint { Color = outerRing, Style = SKPaintStyle.Stroke, StrokeWidth = 2.2f, IsAntialias = true };
        c.DrawCircle(cx, cy, r * 0.96f, bgPaint);
        c.DrawCircle(cx, cy, r * 0.96f, ringPaint);

        using var glyphFill = new SKPaint { Color = isWhite ? new SKColor(0x14, 0x14, 0x14) : SKColors.White, Style = SKPaintStyle.Fill, IsAntialias = true };
        using var glyphStroke = new SKPaint { Color = isWhite ? new SKColor(0x14, 0x14, 0x14) : SKColors.White, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(2f, size * 0.055f), IsAntialias = true };

        float s = r * 0.62f;
        switch (type)
        {
            case 'K': // Bold cross + base bar
                c.DrawLine(cx, cy - s * 1.05f, cx, cy + s * 0.55f, glyphStroke);
                c.DrawLine(cx - s * 0.58f, cy - s * 0.42f, cx + s * 0.58f, cy - s * 0.42f, glyphStroke);
                c.DrawRect(cx - s * 0.68f, cy + s * 0.52f, s * 1.36f, s * 0.3f, glyphFill);
                break;
            case 'Q': // 3-point crown + base
            {
                using var path = new SKPath();
                path.MoveTo(cx - s * 0.72f, cy + s * 0.55f);
                path.LineTo(cx - s * 0.85f, cy - s * 0.55f);
                path.LineTo(cx - s * 0.32f, cy - s * 0.05f);
                path.LineTo(cx, cy - s * 0.82f);
                path.LineTo(cx + s * 0.32f, cy - s * 0.05f);
                path.LineTo(cx + s * 0.85f, cy - s * 0.55f);
                path.LineTo(cx + s * 0.72f, cy + s * 0.55f);
                path.Close();
                c.DrawPath(path, glyphFill);
                c.DrawRect(cx - s * 0.72f, cy + s * 0.62f, s * 1.44f, s * 0.24f, glyphFill);
                break;
            }
            case 'R': // Castle battlements
            {
                c.DrawRect(cx - s * 0.72f, cy - s * 0.72f, s * 0.34f, s * 0.42f, glyphFill);
                c.DrawRect(cx - s * 0.17f, cy - s * 0.72f, s * 0.34f, s * 0.42f, glyphFill);
                c.DrawRect(cx + s * 0.38f, cy - s * 0.72f, s * 0.34f, s * 0.42f, glyphFill);
                c.DrawRect(cx - s * 0.62f, cy - s * 0.34f, s * 1.24f, s * 0.82f, glyphFill);
                c.DrawRect(cx - s * 0.76f, cy + s * 0.52f, s * 1.52f, s * 0.32f, glyphFill);
                break;
            }
            case 'B': // Pointed mitre + cross dot
            {
                using var path = new SKPath();
                path.MoveTo(cx, cy - s * 0.8f);
                path.CubicTo(cx + s * 0.72f, cy - s * 0.22f, cx + s * 0.65f, cy + s * 0.35f, cx + s * 0.45f, cy + s * 0.55f);
                path.LineTo(cx - s * 0.45f, cy + s * 0.55f);
                path.CubicTo(cx - s * 0.65f, cy + s * 0.35f, cx - s * 0.72f, cy - s * 0.22f, cx, cy - s * 0.8f);
                path.Close();
                c.DrawPath(path, glyphFill);
                c.DrawCircle(cx, cy - s * 0.92f, s * 0.18f, glyphFill);
                c.DrawRect(cx - s * 0.68f, cy + s * 0.58f, s * 1.36f, s * 0.26f, glyphFill);
                // Diagonal slash across mitre
                using var slash = new SKPaint { Color = fill, Style = SKPaintStyle.Stroke, StrokeWidth = Math.Max(1.6f, size * 0.045f), IsAntialias = true };
                c.DrawLine(cx - s * 0.28f, cy - s * 0.28f, cx + s * 0.24f, cy + s * 0.12f, slash);
                break;
            }
            case 'N': // Crisp geometric horse-head knight profile
            {
                using var path = new SKPath();
                path.MoveTo(cx - s * 0.65f, cy + s * 0.72f);
                path.LineTo(cx - s * 0.5f, cy - s * 0.1f);
                path.LineTo(cx - s * 0.22f, cy - s * 0.88f);
                path.LineTo(cx + s * 0.1f, cy - s * 0.68f);
                path.LineTo(cx + s * 0.75f, cy - s * 0.3f);
                path.LineTo(cx + s * 0.6f, cy + s * 0.06f);
                path.LineTo(cx + s * 0.14f, cy - s * 0.08f);
                path.LineTo(cx + s * 0.52f, cy + s * 0.72f);
                path.Close();
                c.DrawPath(path, glyphFill);
                using var eye = new SKPaint { Color = fill, Style = SKPaintStyle.Fill, IsAntialias = true };
                c.DrawCircle(cx + s * 0.08f, cy - s * 0.4f, s * 0.11f, eye);
                break;
            }
            default: // Pawn
                c.DrawCircle(cx, cy - s * 0.46f, s * 0.36f, glyphFill);
                c.DrawRect(cx - s * 0.26f, cy - s * 0.16f, s * 0.52f, s * 0.65f, glyphFill);
                c.DrawRect(cx - s * 0.62f, cy + s * 0.5f, s * 1.24f, s * 0.3f, glyphFill);
                break;
        }
    }

    private static byte[] RenderChessPuzzlePng(ChessPuzzle p, bool showSolution)
    {
        using var bmp = new SKBitmap(PageImgW, PageImgH, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var c = new SKCanvas(bmp);
        SKColor bg = SKColors.White;
        SKColor ink = new(0x14, 0x14, 0x14);
        SKColor darkSq = new(0xB8, 0xB8, 0xB8);
        SKColor lightSq = new(0xF8, 0xF8, 0xF5);
        c.Clear(bg);

        using var hdrPaint = new SKPaint { Typeface = BoldFont(), TextSize = 18, Color = ink, IsAntialias = true };
        DrawCenteredText(c, showSolution ? $"{p.Label} · SOLUTION" : p.Label, PageImgW / 2f, 34, hdrPaint);

        using var badgePaint = new SKPaint { Typeface = BoldFont(), TextSize = 15, Color = new SKColor(0x44, 0x44, 0x44), IsAntialias = true };
        DrawCenteredText(c, showSolution ? p.SolutionMove : $"{p.Difficulty}  ·  {p.Prompt.ToUpperInvariant()}", PageImgW / 2f, 60, badgePaint);

        const int sq = 44;
        const int boardSize = sq * 8;
        const int bx = (PageImgW - boardSize) / 2 + 8;
        const int by = 78;

        using var sqLightP = new SKPaint { Color = lightSq, Style = SKPaintStyle.Fill };
        using var sqDarkP = new SKPaint { Color = darkSq, Style = SKPaintStyle.Fill };
        using var borderP = new SKPaint { Color = ink, Style = SKPaintStyle.Stroke, StrokeWidth = 2.5f };

        for (int rank = 0; rank < 8; rank++)
        {
            for (int file = 0; file < 8; file++)
            {
                int drawX = bx + file * sq;
                int drawY = by + (7 - rank) * sq;
                bool isLight = (file + rank) % 2 == 1;
                c.DrawRect(drawX, drawY, sq, sq, isLight ? sqLightP : sqDarkP);
            }
        }
        c.DrawRect(bx, by, boardSize, boardSize, borderP);

        // Coordinates
        using var coordP = new SKPaint { Typeface = BoldFont(), TextSize = 12, Color = new SKColor(0x44, 0x44, 0x44), IsAntialias = true };
        for (int r = 0; r < 8; r++)
            c.DrawText((r + 1).ToString(), bx - 16, by + (7 - r) * sq + sq * 0.62f, coordP);
        for (int f = 0; f < 8; f++)
            DrawCenteredText(c, ((char)('a' + f)).ToString(), bx + f * sq + sq / 2f, by + boardSize + 17, coordP);

        // Draw pieces
        foreach (ChessPiece pc in p.Pieces)
        {
            float cx = bx + pc.File * sq + sq / 2f;
            float cy = by + (7 - pc.Rank) * sq + sq / 2f;
            DrawChessPieceVector(c, cx, cy, sq, pc.Type, pc.IsWhite);
        }

        // Draw crisp move arrow on solution page
        if (showSolution)
        {
            float x1 = bx + p.MoveFrom.File * sq + sq / 2f;
            float y1 = by + (7 - p.MoveFrom.Rank) * sq + sq / 2f;
            float x2 = bx + p.MoveTo.File * sq + sq / 2f;
            float y2 = by + (7 - p.MoveTo.Rank) * sq + sq / 2f;
            float dx = x2 - x1;
            float dy = y2 - y1;
            float len = MathF.Sqrt(dx * dx + dy * dy);
            if (len > 1f)
            {
                float ux = dx / len, uy = dy / len;
                float ex = x2 - ux * 10f, ey = y2 - uy * 10f;
                using var arrowHalo = new SKPaint { Color = SKColors.White, StrokeWidth = 8.5f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
                using var arrowInk = new SKPaint { Color = ink, StrokeWidth = 4.5f, StrokeCap = SKStrokeCap.Round, IsAntialias = true };
                c.DrawLine(x1, y1, ex, ey, arrowHalo);
                c.DrawLine(x1, y1, ex, ey, arrowInk);

                using var head = new SKPath();
                head.MoveTo(x2, y2);
                head.LineTo(x2 - ux * 15f - uy * 8f, y2 - uy * 15f + ux * 8f);
                head.LineTo(x2 - ux * 15f + uy * 8f, y2 - uy * 15f - ux * 8f);
                head.Close();
                using var headFill = new SKPaint { Color = ink, Style = SKPaintStyle.Fill, IsAntialias = true };
                c.DrawPath(head, headFill);
            }
        }

        // Bottom caption box
        using var ruleP = new SKPaint { Color = ink, StrokeWidth = 1.5f };
        c.DrawLine(28, 466, PageImgW - 28, 466, ruleP);

        if (showSolution)
        {
            using var solMoveP = new SKPaint { Typeface = BoldFont(), TextSize = 20, Color = ink, IsAntialias = true };
            DrawCenteredText(c, p.SolutionMove, PageImgW / 2f, 495, solMoveP);
            using var noteP = new SKPaint { Typeface = RegularFont(), TextSize = 14, Color = new SKColor(0x33, 0x33, 0x33), IsAntialias = true };
            DrawWrappedCentered(c, p.SolutionNote, PageImgW / 2f, 520, PageImgW - 54, 19, noteP);
        }
        else
        {
            using var hintP = new SKPaint { Typeface = RegularFont(), TextSize = 15, Color = new SKColor(0x33, 0x33, 0x33), IsAntialias = true };
            DrawCenteredText(c, "Find White's forced winning sequence.", PageImgW / 2f, 498, hintP);
            using var flipP = new SKPaint { Typeface = BoldFont(), TextSize = 13, Color = new SKColor(0x55, 0x55, 0x55), IsAntialias = true };
            DrawCenteredText(c, "FLIP FORWARD FOR SOLUTION →", PageImgW / 2f, 530, flipP);
        }

        return EncodePng(bmp);
    }

    private static byte[] RenderMazePng(int number, int cols, int rows, int seed, bool showSolution)
    {
        var rng = new Random(seed);
        // Bitmask walls: 1=Top, 2=Right, 4=Bottom, 8=Left
        byte[,] walls = new byte[rows, cols];
        for (int r = 0; r < rows; r++)
            for (int f = 0; f < cols; f++)
                walls[r, f] = 15;

        bool[,] visited = new bool[rows, cols];
        var stack = new Stack<(int r, int c)>();
        visited[0, 0] = true;
        stack.Push((0, 0));
        int[] dr = { -1, 0, 1, 0 };
        int[] dc = { 0, 1, 0, -1 };
        byte[] bit = { 1, 2, 4, 8 };
        byte[] opp = { 4, 8, 1, 2 };

        while (stack.Count > 0)
        {
            var (cr, cc) = stack.Peek();
            var nbrs = new List<int>(4);
            for (int d = 0; d < 4; d++)
            {
                int nr = cr + dr[d], nc = cc + dc[d];
                if (nr >= 0 && nr < rows && nc >= 0 && nc < cols && !visited[nr, nc])
                    nbrs.Add(d);
            }
            if (nbrs.Count == 0)
            {
                stack.Pop();
                continue;
            }
            int pick = nbrs[rng.Next(nbrs.Count)];
            int tr = cr + dr[pick], tc = cc + dc[pick];
            walls[cr, cc] &= (byte)~bit[pick];
            walls[tr, tc] &= (byte)~bit[(pick + 2) % 4];
            visited[tr, tc] = true;
            stack.Push((tr, tc));
        }

        // Open entrance (top of 0,0) and exit (bottom of rows-1, cols-1)
        walls[0, 0] &= unchecked((byte)~1);
        walls[rows - 1, cols - 1] &= unchecked((byte)~4);

        // BFS shortest path for guaranteed solvable solution overlay
        var path = new List<(int r, int c)>();
        if (showSolution)
        {
            var prev = new Dictionary<(int, int), (int, int)>();
            var q = new Queue<(int r, int c)>();
            q.Enqueue((0, 0));
            prev[(0, 0)] = (-1, -1);
            while (q.Count > 0)
            {
                var cur = q.Dequeue();
                if (cur == (rows - 1, cols - 1)) break;
                for (int d = 0; d < 4; d++)
                {
                    if ((walls[cur.r, cur.c] & bit[d]) != 0) continue;
                    int nr = cur.r + dr[d], nc = cur.c + dc[d];
                    if (nr < 0 || nr >= rows || nc < 0 || nc >= cols) continue;
                    if (prev.ContainsKey((nr, nc))) continue;
                    prev[(nr, nc)] = cur;
                    q.Enqueue((nr, nc));
                }
            }
            var step = (rows - 1, cols - 1);
            while (step != (-1, -1))
            {
                path.Add(step);
                step = prev[step];
            }
            path.Reverse();
        }

        using var bmp = new SKBitmap(PageImgW, PageImgH, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var c = new SKCanvas(bmp);
        SKColor ink = new(0x14, 0x14, 0x14);
        c.Clear(SKColors.White);

        using var hdrPaint = new SKPaint { Typeface = BoldFont(), TextSize = 18, Color = ink, IsAntialias = true };
        DrawCenteredText(c, showSolution ? $"MAZE {number:00} · SOLUTION" : $"MAZE {number:00}", PageImgW / 2f, 34, hdrPaint);
        using var subPaint = new SKPaint { Typeface = BoldFont(), TextSize = 12.5f, Color = new SKColor(0x55, 0x55, 0x55), IsAntialias = true };
        DrawCenteredText(c, $"{cols} × {rows}  ·  TOP-LEFT → BOTTOM-RIGHT", PageImgW / 2f, 58, subPaint);

        float maxW = PageImgW - 44f;
        float maxH = 386f;
        float cell = MathF.Min(maxW / cols, maxH / rows);
        float mw = cell * cols;
        float mh = cell * rows;
        float ox = (PageImgW - mw) / 2f;
        float oy = 92f + (maxH - mh) / 2f;

        // Solution path drawn underneath walls with crisp thick gray stroke
        if (showSolution && path.Count > 1)
        {
            using var solPath = new SKPath();
            solPath.MoveTo(ox + cell * 0.5f, oy + 1f);
            foreach (var (pr, pc) in path)
                solPath.LineTo(ox + (pc + 0.5f) * cell, oy + (pr + 0.5f) * cell);
            solPath.LineTo(ox + (cols - 0.5f) * cell, oy + mh - 1f);

            using var solPaint = new SKPaint
            {
                Color = new SKColor(0x66, 0x66, 0x66),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = Math.Max(3.5f, cell * 0.34f),
                StrokeJoin = SKStrokeJoin.Round,
                StrokeCap = SKStrokeCap.Round,
                IsAntialias = true
            };
            c.DrawPath(solPath, solPaint);
        }

        // Walls
        using var wallPaint = new SKPaint
        {
            Color = ink,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = cols >= 17 ? 2.2f : 2.8f,
            StrokeCap = SKStrokeCap.Square,
            IsAntialias = false
        };
        for (int r = 0; r < rows; r++)
        {
            for (int f = 0; f < cols; f++)
            {
                float x = ox + f * cell;
                float y = oy + r * cell;
                if ((walls[r, f] & 1) != 0) c.DrawLine(x, y, x + cell, y, wallPaint);
                if ((walls[r, f] & 8) != 0) c.DrawLine(x, y, x, y + cell, wallPaint);
                if (f == cols - 1 && (walls[r, f] & 2) != 0) c.DrawLine(x + cell, y, x + cell, y + cell, wallPaint);
                if (r == rows - 1 && (walls[r, f] & 4) != 0) c.DrawLine(x, y + cell, x + cell, y + cell, wallPaint);
            }
        }

        // Start & Goal markers (cleanly outside maze walls and solution stroke)
        using var markP = new SKPaint { Typeface = BoldFont(), TextSize = 12, Color = ink, IsAntialias = true };
        c.DrawText("IN ↓", ox + 2, oy - 9, markP);
        DrawCenteredText(c, "↓ OUT", ox + (cols - 0.5f) * cell, oy + mh + 18, markP);

        using var flipP = new SKPaint { Typeface = BoldFont(), TextSize = 13, Color = new SKColor(0x55, 0x55, 0x55), IsAntialias = true };
        DrawCenteredText(c, showSolution ? $"Shortest path: {path.Count} steps" : "FLIP FORWARD FOR SOLUTION →", PageImgW / 2f, 534, flipP);

        return EncodePng(bmp);
    }

    private static GeneratedGameBook BuildPuzzleZine(string booksDir, string tmpDir, string? previewDir)
    {
        const string filename = "Pocket_Puzzle_Zine.opub";
        const string title = "Pocket Puzzle Zine · Vol. 1";
        const string author = "Pocket Stacks";
        const string css =
            "body { font-family: sans-serif; line-height: 1.45; margin: 0.4em; }" +
            "h1 { font-size: 1.15em; margin: 0.2em 0 0.5em 0; }" +
            "p { margin: 0.45em 0; font-size: 0.96em; }" +
            "img { display: block; margin: 0 auto; max-width: 100%; }" +
            ".tag { font-size: 0.8em; font-weight: bold; letter-spacing: 0.08em; }" +
            ".ans { font-size: 1.12em; font-weight: bold; margin-top: 0.6em; }";

        var images = new Dictionary<string, byte[]>();
        var pages = new List<EpubPage>
        {
            new("p_intro", "p00_intro.xhtml", "00. How to Use",
                """
                <h1>Pocket Puzzle Zine</h1>
                <p><strong>Formatted for BOOX Picco (480×800)</strong></p>
                <p>Every puzzle occupies exactly one screen. Solve it in your head or trace it with your eye, then flip forward one page for the verified solution.</p>
                <p><strong>Inside Vol. 1:</strong></p>
                <p>• 6 Chess Tactics (Mate in 1 &amp; Mate in 2)<br/>
                   • 6 Solvable Mazes (11×13 up to 19×23)<br/>
                   • 6 Lateral-Thinking Riddles &amp; Ciphers</p>
                <p>Flip forward to begin Chess Puzzle 01 →</p>
                """)
        };

        // 6 Chess Puzzles + Solutions
        for (int i = 0; i < ChessPuzzles.Length; i++)
        {
            ChessPuzzle p = ChessPuzzles[i];
            byte[] qPng = RenderChessPuzzlePng(p, showSolution: false);
            byte[] aPng = RenderChessPuzzlePng(p, showSolution: true);
            string qImg = $"images/chess_{i + 1:00}_q.png";
            string aImg = $"images/chess_{i + 1:00}_a.png";
            images[qImg] = qPng;
            images[aImg] = aPng;

            if (!string.IsNullOrWhiteSpace(previewDir) && i == 0)
            {
                File.WriteAllBytes(Path.Combine(previewDir, "chess_01_puzzle.png"), qPng);
                File.WriteAllBytes(Path.Combine(previewDir, "chess_01_solution.png"), aPng);
            }

            pages.Add(new EpubPage($"c{i + 1}q", $"c{i + 1:00}q.xhtml", $"Chess {i + 1:00} ({p.Difficulty})",
                $"<p><img src=\"{qImg}\" alt=\"{WebUtility.HtmlEncode(p.Label)}\"/></p>"));
            pages.Add(new EpubPage($"c{i + 1}a", $"c{i + 1:00}a.xhtml", $"Chess {i + 1:00} — Solution",
                $"<p><img src=\"{aImg}\" alt=\"{WebUtility.HtmlEncode(p.Label)} Solution\"/></p>"));
        }

        // 6 Escalating Mazes + Solutions
        (int cols, int rows, int seed)[] mazeSpecs =
        {
            (11, 13, 1001), (13, 15, 2002), (15, 17, 3003),
            (15, 19, 4004), (17, 21, 5005), (19, 23, 6006),
        };
        for (int i = 0; i < mazeSpecs.Length; i++)
        {
            var (cols, rows, seed) = mazeSpecs[i];
            byte[] qPng = RenderMazePng(i + 1, cols, rows, seed, showSolution: false);
            byte[] aPng = RenderMazePng(i + 1, cols, rows, seed, showSolution: true);
            string qImg = $"images/maze_{i + 1:00}_q.png";
            string aImg = $"images/maze_{i + 1:00}_a.png";
            images[qImg] = qPng;
            images[aImg] = aPng;

            if (!string.IsNullOrWhiteSpace(previewDir) && i == 0)
            {
                File.WriteAllBytes(Path.Combine(previewDir, "maze_01_puzzle.png"), qPng);
                File.WriteAllBytes(Path.Combine(previewDir, "maze_01_solution.png"), aPng);
            }

            pages.Add(new EpubPage($"m{i + 1}q", $"m{i + 1:00}q.xhtml", $"Maze {i + 1:00} ({cols}×{rows})",
                $"<p><img src=\"{qImg}\" alt=\"Maze {i + 1:00}\"/></p>"));
            pages.Add(new EpubPage($"m{i + 1}a", $"m{i + 1:00}a.xhtml", $"Maze {i + 1:00} — Solution",
                $"<p><img src=\"{aImg}\" alt=\"Maze {i + 1:00} Solution\"/></p>"));
        }

        // 6 Riddles & Ciphers
        (string Tag, string Prompt, string Answer, string Explain)[] riddles =
        {
            ("RIDDLE 01 · LOGIC",
                "You see a boat filled with people. It has not sunk, yet when you look again you do not see a single person on board. Why?",
                "All the people were married.",
                "Not a single (unmarried) person was aboard."),
            ("RIDDLE 02 · CIPHER (CAESAR +3)",
                "Shift each letter backward by 3 to decode this secret message:\n\nSLFFR  UHDGV",
                "PICCO READS",
                "S→P, L→I, F→C, F→C, R→O  |  U→R, H→E, D→A, G→D, V→S."),
            ("RIDDLE 03 · WORDPLAY",
                "I have cities, but no houses. I have mountains, but no trees. I have water, but no fish. What am I?",
                "A map.",
                "Every feature appears on paper, never in flesh or stone."),
            ("RIDDLE 04 · LATERAL",
                "A man pushes his car to a hotel and immediately tells the owner he is bankrupt. What happened?",
                "He is playing Monopoly.",
                "His token landed on another player's hotel space."),
            ("RIDDLE 05 · NUMBER SEQUENCE",
                "What single letter comes next in this sequence?\n\nO  T  T  F  F  S  S  E  N  ?",
                "T (for Ten).",
                "One, Two, Three, Four, Five, Six, Seven, Eight, Nine, Ten."),
            ("RIDDLE 06 · ANAGRAM",
                "Rearrange all 12 letters of these two words into a matching phrase:\n\nSLOT MACHINES",
                "CASH LOST IN 'EM",
                "Every single letter matches exactly! Bonus: ASTRONOMER → MOON STARER."),
        };
        for (int i = 0; i < riddles.Length; i++)
        {
            var r = riddles[i];
            pages.Add(new EpubPage($"r{i + 1}q", $"r{i + 1:00}q.xhtml", $"Riddle {i + 1:00}",
                $"<p class=\"tag\">{WebUtility.HtmlEncode(r.Tag)}</p>" +
                $"<p style=\"margin-top:0.8em;\">{WebUtility.HtmlEncode(r.Prompt).Replace("\n", "<br/>")}</p>" +
                "<p style=\"margin-top:1.4em;\"><em>Flip forward for answer →</em></p>"));
            pages.Add(new EpubPage($"r{i + 1}a", $"r{i + 1:00}a.xhtml", $"Riddle {i + 1:00} — Answer",
                $"<p class=\"tag\">{WebUtility.HtmlEncode(r.Tag)} · ANSWER</p>" +
                $"<p class=\"ans\">{WebUtility.HtmlEncode(r.Answer)}</p>" +
                $"<p>{WebUtility.HtmlEncode(r.Explain)}</p>"));
        }

        string epubPath = Path.Combine(tmpDir, "puzzle_zine.epub");
        BuildTempEpub(epubPath, "urn:uuid:7e301001-4400-4a11-8888-000000000001", title, author, css, pages, images);

        using SKBitmap cover = RenderPuzzleZineCover();
        if (!string.IsNullOrWhiteSpace(previewDir))
            File.WriteAllBytes(Path.Combine(previewDir, "cover_puzzle_zine.png"), EncodePng(cover));

        return CompileAndValidate(
            booksDir, filename, epubPath, cover, title, author,
            deweyCode: "793.7", category: "nonfiction",
            genres: new List<string> { "Puzzles", "Games", "Brain Teasers" });
    }

    // =========================================================================
    // BOOK 2: THE CLOCKWORK LIGHTHOUSE (TOC-Powered Interactive Fiction)
    // =========================================================================

    private static SKBitmap RenderLighthouseCover()
    {
        var bmp = new SKBitmap(CoverW, CoverH, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var c = new SKCanvas(bmp);
        SKColor sky = new(0x18, 0x1A, 0x1F);
        SKColor cream = new(0xF4, 0xF3, 0xEE);
        SKColor beam = new(0xDC, 0xDB, 0xD4);
        c.Clear(sky);
        DrawDoubleFrame(c, CoverW, CoverH, 20, cream);

        // Sweeping lighthouse beam triangle
        using (var beamPath = new SKPath())
        {
            beamPath.MoveTo(240, 290);
            beamPath.LineTo(44, 175);
            beamPath.LineTo(44, 345);
            beamPath.Close();
            using var beamPaint = new SKPaint { Color = beam.WithAlpha(115), Style = SKPaintStyle.Fill, IsAntialias = true };
            c.DrawPath(beamPath, beamPaint);
        }
        using (var beamPath2 = new SKPath())
        {
            beamPath2.MoveTo(240, 290);
            beamPath2.LineTo(436, 175);
            beamPath2.LineTo(436, 345);
            beamPath2.Close();
            using var beamPaint2 = new SKPaint { Color = beam.WithAlpha(115), Style = SKPaintStyle.Fill, IsAntialias = true };
            c.DrawPath(beamPath2, beamPaint2);
        }

        // Lighthouse silhouette
        using var towerPaint = new SKPaint { Color = cream, Style = SKPaintStyle.Fill, IsAntialias = true };
        using var darkPaint = new SKPaint { Color = sky, Style = SKPaintStyle.Fill, IsAntialias = true };
        using (var tower = new SKPath())
        {
            tower.MoveTo(204, 488);
            tower.LineTo(219, 306);
            tower.LineTo(261, 306);
            tower.LineTo(276, 488);
            tower.Close();
            c.DrawPath(tower, towerPaint);
        }
        // Horizontal tower stripes
        c.DrawRect(212, 354, 56, 26, darkPaint);
        c.DrawRect(208, 416, 64, 26, darkPaint);
        // Lantern room
        c.DrawRect(214, 272, 52, 34, towerPaint);
        c.DrawRect(222, 278, 36, 22, darkPaint);
        c.DrawCircle(240, 289, 8, towerPaint);
        // Cap roof
        using (var cap = new SKPath())
        {
            cap.MoveTo(208, 272);
            cap.LineTo(240, 240);
            cap.LineTo(272, 272);
            cap.Close();
            c.DrawPath(cap, towerPaint);
        }
        // Waves
        using var waveP = new SKPaint { Color = cream, Style = SKPaintStyle.Stroke, StrokeWidth = 4f, IsAntialias = true };
        for (int row = 0; row < 3; row++)
        {
            float wy = 492 + row * 18;
            using var wp = new SKPath();
            wp.MoveTo(52, wy);
            for (int x = 52; x < 428; x += 44)
                wp.QuadTo(x + 11, wy - 9, x + 22, wy);
            c.DrawPath(wp, waveP);
        }

        using var tagP = new SKPaint { Typeface = BoldFont(), TextSize = 15, Color = cream, IsAntialias = true };
        DrawCenteredText(c, "AN INTERACTIVE TOC ADVENTURE", CoverW / 2f, 82, tagP);

        using var titleP = new SKPaint { Typeface = SerifBoldFont(), TextSize = 35, Color = cream, IsAntialias = true };
        DrawCenteredText(c, "THE CLOCKWORK", CoverW / 2f, 136, titleP);
        DrawCenteredText(c, "LIGHTHOUSE", CoverW / 2f, 180, titleP);

        using var subP = new SKPaint { Typeface = RegularFont(), TextSize = 17, Color = cream, IsAntialias = true };
        DrawCenteredText(c, "24 Passages  ·  4 Endings", CoverW / 2f, 594, subP);
        DrawCenteredText(c, "One passage per Picco screen", CoverW / 2f, 622, subP);
        using var brandP = new SKPaint { Typeface = BoldFont(), TextSize = 14, Color = beam, IsAntialias = true };
        DrawCenteredText(c, "POCKET STACKS", CoverW / 2f, 668, brandP);
        return bmp;
    }

    private static GeneratedGameBook BuildClockworkLighthouse(string booksDir, string tmpDir, string? previewDir)
    {
        const string filename = "The_Clockwork_Lighthouse.opub";
        const string title = "The Clockwork Lighthouse";
        const string author = "Pocket Stacks";
        const string css =
            "body { font-family: serif; line-height: 1.42; margin: 0.4em; }" +
            "h1 { font-size: 1.1em; margin: 0.1em 0 0.45em 0; }" +
            "p { margin: 0.42em 0; font-size: 0.94em; }" +
            ".choices { margin-top: 0.85em; padding-top: 0.55em; border-top: 1px solid #000; font-family: sans-serif; font-size: 0.88em; }" +
            ".end { font-family: sans-serif; font-weight: bold; margin-top: 0.9em; }";

        var pages = new List<EpubPage>
        {
            new("p00", "p00.xhtml", "00. How to Play",
                """
                <h1>How to Play on BOOX Picco</h1>
                <p>This story is built specifically for the Picco's static reader — every passage fits on one screen, and choices use the built-in Table of Contents.</p>
                <p><strong>1.</strong> Read the passage.<br/>
                   <strong>2.</strong> Tap the center to open the menu → <strong>Contents</strong>.<br/>
                   <strong>3.</strong> Tap the passage number listed beside your choice (for example, <strong>04</strong>).</p>
                <p>There are 24 passages and 4 different endings. Flip forward to begin Passage 01 →</p>
                """),
            new("p01", "p01.xhtml", "01. The Storm Pier",
                """
                <h1>01 · The Storm Pier</h1>
                <p>Salt spray lashes your coat as the mail ferry vanishes into fog. Above the jagged breakwater, the Clockwork Lighthouse stands completely dark.</p>
                <p>Its automated Fresnel beam has not missed a single rotation in forty years. Tonight a freighter crosses the reef at midnight — forty minutes away.</p>
                <p class="choices">• Climb to the front door → <strong>TOC: 02</strong><br/>• Check the iron boathouse → <strong>TOC: 03</strong><br/>• Inspect the seawall cable → <strong>TOC: 04</strong></p>
                """),
            new("p02", "p02.xhtml", "02. The Oak Door",
                """
                <h1>02 · The Oak Door</h1>
                <p>The lighthouse entrance is bolted from within. Beside the frame hangs a tarnished brass mailbox stuffed with a single folded note: <em>"WIND BEFORE DAWN. SECOND DIGIT: SEVEN."</em></p>
                <p>A narrow service window glows faintly around the side of the tower, just wide enough to pry open with a heavy tool.</p>
                <p class="choices">• Try the boathouse for tools → <strong>TOC: 03</strong><br/>• Follow the seawall cable → <strong>TOC: 04</strong><br/>• Force the service window → <strong>TOC: 05</strong></p>
                """),
            new("p03", "p03.xhtml", "03. The Boathouse",
                """
                <h1>03 · The Boathouse</h1>
                <p>Inside smells of tar and cedar. A brass key hangs beside the tide chart, tagged <strong>LOWER HATCH</strong>. Scratched into the bench beneath it is a tiny drawing of three gears and the words: <em>"FIRST DIGIT: THREE."</em></p>
                <p>A heavy iron crowbar rests neatly against the oar rack.</p>
                <p class="choices">• Take the key &amp; crowbar to the door → <strong>TOC: 06</strong><br/>• Check the seawall cable first → <strong>TOC: 04</strong></p>
                """),
            new("p04", "p04.xhtml", "04. The Seawall Cable",
                """
                <h1>04 · The Seawall Cable</h1>
                <p>You crouch near the foaming breakwater. The copper grounding cable is warm, humming softly against the stone. Somebody clipped the backup storm bell wire deliberately — cleanly, with bolt cutters.</p>
                <p>Stamped on the junction box in raised steel: <em>"UNIT 002 · LAST DIGIT: TWO."</em></p>
                <p class="choices">• Climb back to the oak door → <strong>TOC: 02</strong><br/>• Enter the boathouse → <strong>TOC: 03</strong><br/>• Follow the hum to the hatch → <strong>TOC: 07</strong></p>
                """),
            new("p05", "p05.xhtml", "05. The Service Window",
                """
                <h1>05 · The Service Window</h1>
                <p>The rusted latch refuses to budge bare-handed. You wedge your boot heel against the sill — a sudden swell erupts over the ledge and drenches you to the bone. Your coat grows heavy in the gale.</p>
                <p>You slip back onto the gravel, shivering, realizing you need proper leverage.</p>
                <p class="choices">• Head down to the boathouse → <strong>TOC: 03</strong><br/>• Check the humming cable → <strong>TOC: 04</strong></p>
                """),
            new("p06", "p06.xhtml", "06. Breaking the Seal",
                """
                <h1>06 · Breaking the Seal</h1>
                <p>The brass key slides into the lower side hatch with a crisp click. Warm oil-scented air rushes out, carrying the steady <em>tick-tock</em> of an enormous pendulum buried somewhere overhead.</p>
                <p>Inside, the stone base forks: iron stairs spiral upward, while a flooded corridor leads toward the turbine vault.</p>
                <p class="choices">• Climb the spiral staircase → <strong>TOC: 08</strong><br/>• Wade into the turbine vault → <strong>TOC: 09</strong></p>
                """),
            new("p07", "p07.xhtml", "07. The Storm Hatch",
                """
                <h1>07 · The Storm Hatch</h1>
                <p>The lower hatch stands slightly ajar, propped open by a broken lantern glass. Sea water trickles down the steps into the dark basement below.</p>
                <p>Above, you hear the rhythmic metallic groan of a stalled counterweight.</p>
                <p class="choices">• Step carefully inside → <strong>TOC: 09</strong><br/>• Climb straight to the main stairs → <strong>TOC: 08</strong></p>
                """),
            new("p08", "p08.xhtml", "08. The Watch Room",
                """
                <h1>08 · The Watch Room</h1>
                <p>Halfway up the tower sits a tidy round room. Charts curl beneath brass paperweights. On the central desk, a leather logbook lies open to tonight's date:</p>
                <p><em>"Mainspring jammed intentionally. Do NOT spin the beam until the sea-valve in the vault is shut — or the whole lens shatters."</em></p>
                <p class="choices">• Go back down to the vault → <strong>TOC: 09</strong><br/>• Ignore it &amp; race to the lantern → <strong>TOC: 12</strong><br/>• Search the desk drawer → <strong>TOC: 10</strong></p>
                """),
            new("p09", "p09.xhtml", "09. The Flooded Vault",
                """
                <h1>09 · The Flooded Vault</h1>
                <p>Knee-deep seawater swirls around a brass turbine. Beside the wall wheel stands a small locked panel with three rotating dials.</p>
                <p>Above it, a plate reads: <em>"EMERGENCY SHUTOFF — ENTER MAKER'S CODE."</em> If you found all three clues outside, you know the number.</p>
                <p class="choices">• Dial 3-7-2 → <strong>TOC: 11</strong><br/>• Force the rusty wheel directly → <strong>TOC: 13</strong><br/>• Leave and climb the stairs → <strong>TOC: 08</strong></p>
                """),
            new("p10", "p10.xhtml", "10. The Maker's Drawer",
                """
                <h1>10 · The Maker's Drawer</h1>
                <p>Inside lies a tarnished pocket watch frozen at 11:48, alongside a small vial of whale oil and a crisp card: <em>"CODE: 3-7-2. My lighthouse remembers kindness."</em></p>
                <p>Now you have both the warning and the exact shutoff code.</p>
                <p class="choices">• Head down to the turbine vault → <strong>TOC: 09</strong><br/>• Carry the vial up to the lantern → <strong>TOC: 14</strong></p>
                """),
            new("p11", "p11.xhtml", "11. Silence in the Deep",
                """
                <h1>11 · Silence in the Deep</h1>
                <p>The brass dials click into <strong>3-7-2</strong>. A heavy spring releases inside the wall, the sea-valve slams shut, and the swirling water stops rising immediately.</p>
                <p>With the pressure cleared, a warm lamp flickers on above the iron stairs, guiding you upward to the heart of the mechanism.</p>
                <p class="choices">• Climb to the gear chamber → <strong>TOC: 14</strong><br/>• Peek behind the dry panel → <strong>TOC: 15</strong></p>
                """),
            new("p12", "p12.xhtml", "12. The Lantern Rush",
                """
                <h1>12 · The Lantern Rush</h1>
                <p>You burst into the glass dome. A towering clockwork figure — brass joints gleaming behind a linen apron — spins wildly away from the stalled Fresnel lens as you reach for the crank.</p>
                <p>Without closing the sea-valve first, the tower shudders violently beneath your boots!</p>
                <p class="choices">• Pull the lever anyway → <strong>TOC: 21</strong><br/>• Sprint back down to the vault → <strong>TOC: 09</strong></p>
                """),
            new("p13", "p13.xhtml", "13. The Rusted Wheel",
                """
                <h1>13 · The Rusted Wheel</h1>
                <p>You brace both shoulders and wrench the wheel. It shrieks, cracks free a quarter-turn, and suddenly blasts a jet of freezing brine across your lantern.</p>
                <p>Darkness swallows the vault as the tide surges higher around your knees.</p>
                <p class="choices">• Feel along the wall for stairs → <strong>TOC: 08</strong><br/>• Gamble on the cold breakwater → <strong>TOC: 20</strong></p>
                """),
            new("p14", "p14.xhtml", "14. The Gear Chamber",
                """
                <h1>14 · The Gear Chamber</h1>
                <p>Three-story brass gears wait motionless like a sleeping whale. A tiny golden wedge is jammed squarely between the escapement teeth — someone stopped the clock on purpose.</p>
                <p>From the top platform above, a polite mechanical voice echoes down: <em>"State your errand, night visitor."</em></p>
                <p class="choices">• Remove the wedge gently → <strong>TOC: 16</strong><br/>• Answer the voice honestly → <strong>TOC: 17</strong></p>
                """),
            new("p15", "p15.xhtml", "15. Behind the Panel",
                """
                <h1>15 · Behind the Panel</h1>
                <p>Inside sits a sealed copper cylinder engraved with a clockmaker's crest and a silver crank handle wrapped in velvet.</p>
                <p>A ribbon tied to the handle reads: <em>"Only for the keeper who checked the foundation before the flame."</em></p>
                <p class="choices">• Take the silver crank upward → <strong>TOC: 18</strong></p>
                """),
            new("p16", "p16.xhtml", "16. The Freed Escapement",
                """
                <h1>16 · The Freed Escapement</h1>
                <p>The golden wedge slips free. With a resonant bell-chime, the massive counterweight begins to fall. Teeth mesh softly; oil gleams along the shaft.</p>
                <p>Only ten minutes remain until the freighter rounds the reef.</p>
                <p class="choices">• Race into the lantern room → <strong>TOC: 19</strong></p>
                """),
            new("p17", "p17.xhtml", "17. The Brass Keeper",
                """
                <h1>17 · The Brass Keeper</h1>
                <p>The clockwork keeper steps down, gears humming softly inside its chest. <em>"The company ordered me dark forever,"</em> it whispers. <em>"To sell the reef to salvagers. Will you keep the wedge — or wake the beam?"</em></p>
                <p class="choices">• Wake the beam and save the ship → <strong>TOC: 19</strong><br/>• Ask how the keeper was built → <strong>TOC: 15</strong></p>
                """),
            new("p18", "p18.xhtml", "18. The Velvet Crank",
                """
                <h1>18 · The Velvet Crank</h1>
                <p>You ascend past the watch room directly into the gleaming lantern dome. At the base of the brass pedestal waits a hexagonal keyhole shaped exactly for your silver crank.</p>
                <p>Outside, two distant red mast-lights blink blindly through the storm.</p>
                <p class="choices">• Fit the silver crank &amp; wind → <strong>TOC: 23</strong></p>
                """),
            new("p19", "p19.xhtml", "19. The Lantern Dome",
                """
                <h1>19 · The Lantern Dome</h1>
                <p>Rain hammers the curved glass. The great Fresnel lens turns smoothly now, needing only its starter spark from the manual striker on the rail.</p>
                <p>Through the spray, the freighter's horn groans dangerously close to the rocks.</p>
                <p class="choices">• Strike the main lamp → <strong>TOC: 22</strong></p>
                """),
            new("p20", "p20.xhtml", "20. Ending I — Lost to the Tide",
                """
                <h1>20 · Lost to the Tide</h1>
                <p>You stumble blindly onto the flooded pier just as the storm's tallest wave folds over the breakwater. When morning breaks, the reef is silent beneath gray gulls — and the clockwork lantern remains unlit.</p>
                <p class="end">ENDING 1 OF 4 · LOST TO THE TIDE</p>
                <p class="choices">• Restart from the Storm Pier → <strong>TOC: 01</strong></p>
                """),
            new("p21", "p21.xhtml", "21. Ending II — Flickering Beam",
                """
                <h1>21 · Flickering Beam</h1>
                <p>The lamp ignites in a blinding flash, cracking one pane of the outer glass before settling into a weak amber pulse. The freighter spots the warning just in time and veers safely past the reef — though the tower will need months to mend.</p>
                <p class="end">ENDING 2 OF 4 · FLICKERING BEAM</p>
                <p class="choices">• Replay for a better ending → <strong>TOC: 01</strong></p>
                """),
            new("p22", "p22.xhtml", "22. Ending III — Keeper of the Light",
                """
                <h1>22 · Keeper of the Light</h1>
                <p>A brilliant white blade of light sweeps clean across the midnight Atlantic. Seconds later, the freighter answers with three grateful horn blasts. Beside you, the Brass Keeper bows silently — and hands you the oak door key.</p>
                <p class="end">ENDING 3 OF 4 · KEEPER OF THE LIGHT</p>
                <p class="choices">• Replay to find the secret ending → <strong>TOC: 01</strong></p>
                """),
            new("p23", "p23.xhtml", "23. Ending IV — The Secret Clockmaker",
                """
                <h1>23 · The Secret Clockmaker</h1>
                <p>The silver crank glides home. Not only does the great beam blaze to life across ten miles of storm, but hidden chimes echo down the stone shaft as every backup lamp ignites in harmony. The Brass Keeper unlocks its chest panel and presents the master blueprint.</p>
                <p class="end">ENDING 4 OF 4 · SECRET ENDING</p>
                <p class="choices">• Return to epilogue → <strong>TOC: 24</strong></p>
                """),
            new("p24", "p24.xhtml", "24. Epilogue",
                """
                <h1>24 · Epilogue</h1>
                <p>Dawn arrives bright and glassy. On the pier, the morning mail ferry slows beside the freshly lit tower, its captain squinting up at the steady golden rotation that saved every soul on the reef.</p>
                <p><em>Thank you for playing The Clockwork Lighthouse on your BOOX Picco!</em></p>
                <p class="choices">• Start a new voyage → <strong>TOC: 01</strong></p>
                """),
        };

        string epubPath = Path.Combine(tmpDir, "lighthouse.epub");
        BuildTempEpub(epubPath, "urn:uuid:7e301002-4400-4a11-8888-000000000002", title, author, css, pages, new Dictionary<string, byte[]>());

        using SKBitmap cover = RenderLighthouseCover();
        if (!string.IsNullOrWhiteSpace(previewDir))
            File.WriteAllBytes(Path.Combine(previewDir, "cover_lighthouse.png"), EncodePng(cover));

        return CompileAndValidate(
            booksDir, filename, epubPath, cover, title, author,
            deweyCode: "813.6", category: "fiction",
            genres: new List<string> { "Interactive Fiction", "Adventure", "Mystery" });
    }

    // =========================================================================
    // BOOK 3: POCKET TRIVIA & RIDDLE DECK (30 Flashcards)
    // =========================================================================

    private static SKBitmap RenderTriviaDeckCover()
    {
        var bmp = new SKBitmap(CoverW, CoverH, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var c = new SKCanvas(bmp);
        SKColor bg = new(0xF6, 0xF5, 0xF0);
        SKColor ink = new(0x14, 0x14, 0x14);
        c.Clear(bg);
        DrawDoubleFrame(c, CoverW, CoverH, 20, ink);

        // Stacked index-card graphic
        using var cardFill = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
        using var cardStroke = new SKPaint { Color = ink, Style = SKPaintStyle.Stroke, StrokeWidth = 3f };
        for (int s = 2; s >= 0; s--)
        {
            float off = s * 10;
            c.DrawRect(72 + off, 250 - off, 316, 210, cardFill);
            c.DrawRect(72 + off, 250 - off, 316, 210, cardStroke);
        }

        // Ruled lines on top card
        using var lineP = new SKPaint { Color = new SKColor(0xBB, 0xBB, 0xBB), StrokeWidth = 1.6f };
        c.DrawLine(92, 304, 368, 304, new SKPaint { Color = ink, StrokeWidth = 2f });
        for (int li = 0; li < 4; li++)
            c.DrawLine(92, 338 + li * 26, 368, 338 + li * 26, lineP);

        using var qMark = new SKPaint { Typeface = SerifBoldFont(), TextSize = 68, Color = ink, IsAntialias = true };
        DrawCenteredText(c, "?", 230, 412, qMark);

        using var tagP = new SKPaint { Typeface = BoldFont(), TextSize = 17, Color = ink, IsAntialias = true };
        DrawCenteredText(c, "30 FLASHCARDS  ·  6 TOPICS", CoverW / 2f, 84, tagP);

        using var titleP = new SKPaint { Typeface = SerifBoldFont(), TextSize = 48, Color = ink, IsAntialias = true };
        DrawCenteredText(c, "POCKET", CoverW / 2f, 146, titleP);
        DrawCenteredText(c, "TRIVIA DECK", CoverW / 2f, 198, titleP);

        using var subP = new SKPaint { Typeface = RegularFont(), TextSize = 17, Color = new SKColor(0x33, 0x33, 0x33), IsAntialias = true };
        DrawCenteredText(c, "Space · History · Nature", CoverW / 2f, 540, subP);
        DrawCenteredText(c, "Words · Paradoxes · Tech", CoverW / 2f, 568, subP);

        using var flipP = new SKPaint { Typeface = BoldFont(), TextSize = 15, Color = ink, IsAntialias = true };
        DrawCenteredText(c, "FLIP FORWARD FOR ANSWERS", CoverW / 2f, 616, flipP);

        using var brandP = new SKPaint { Typeface = BoldFont(), TextSize = 14, Color = new SKColor(0x55, 0x55, 0x55), IsAntialias = true };
        DrawCenteredText(c, "POCKET STACKS", CoverW / 2f, 668, brandP);
        return bmp;
    }

    private static GeneratedGameBook BuildTriviaDeck(string booksDir, string tmpDir, string? previewDir)
    {
        const string filename = "Pocket_Trivia_Deck.opub";
        const string title = "Pocket Trivia Deck";
        const string author = "Pocket Stacks";
        const string css =
            "body { font-family: sans-serif; line-height: 1.48; margin: 0.55em; }" +
            ".cat { font-size: 0.78em; font-weight: bold; letter-spacing: 0.08em; border-bottom: 1px solid #000; padding-bottom: 0.35em; }" +
            ".q { font-family: serif; font-size: 1.12em; font-weight: bold; margin-top: 1.0em; }" +
            ".hint { font-size: 0.86em; margin-top: 1.2em; }" +
            ".ans { font-family: serif; font-size: 1.2em; font-weight: bold; margin-top: 0.9em; }" +
            ".exp { font-size: 0.94em; margin-top: 0.65em; }";

        (string Cat, string Q, string Hint, string A, string Exp)[] cards =
        {
            ("SPACE & PHYSICS", "Which planet in our solar system spins backward compared to most others — rotating clockwise?", "Hint: It is also the hottest planet.", "Venus", "Venus has a retrograde rotation so slow that one Venusian day is actually longer than its entire year."),
            ("WEIRD HISTORY", "What everyday condiment was sold in the 1830s as a patented medicine to cure diarrhea?", "Hint: Nowadays it goes on fries.", "Ketchup", "Dr. John Cook Bennett marketed tomato ketchup pills before Heinz turned it into a pantry staple."),
            ("NATURE", "How many hearts does an octopus have?", "Hint: Two pump to the gills.", "Three hearts", "Two branchial hearts push blood through the gills, and one systemic heart pumps it around the body — stopping when it swims."),
            ("WORD ORIGINS", "What is the dot over a lowercase letter 'i' or 'j' officially called?", "Hint: It shares part of a word with a small detail.", "A tittle", "That's where the phrase 'to a jot or tittle' comes from — referring to tiny marks in ink."),
            ("LOGIC PARADOX", "A barber shaves every man in town who does not shave himself. Who shaves the barber?", "Hint: Think Russell's Paradox.", "It's impossible!", "If he shaves himself, he shouldn't; if he doesn't, he must. The rule itself is self-contradictory."),
            ("CULTURE & TECH", "What was the very first object ever scanned with a supermarket barcode?", "Hint: June 26, 1974 in Ohio.", "A 10-pack of Wrigley's Juicy Fruit gum", "A replica of the pack and scanner now sit inside the Smithsonian."),

            ("SPACE & PHYSICS", "What is the only metal that is liquid at standard room temperature and pressure?", "Hint: Once used in thermometers.", "Mercury", "Mercury freezes at -38.8°C. Gallium melts in your palm too, though it's solid at room temperature."),
            ("WEIRD HISTORY", "Which animal did Napoleon's army famously retreat from during a 1807 hunting party?", "Hint: Not a bear or wolf.", "Rabbits", "His chief of staff bought tame bunnies instead of wild hares — hundreds swarmed Napoleon expecting food."),
            ("NATURE", "Are bananas botanically berries, and are strawberries berries?", "Hint: It's the opposite of what you expect.", "Bananas YES, strawberries NO", "Strawberries are accessory fruits whose 'seeds' are actually tiny individual fruits on the outside."),
            ("WORD ORIGINS", "Which common kitchen appliance takes its name from a French phrase meaning 'to heat up'?", "Hint: Originally a brazier pan.", "Chafing dish", "From Old French 'chaufer' (to warm), the same root as 'chauffeur' — originally a steam-engine stoker."),
            ("LOGIC PARADOX", "In the Monty Hall problem, you pick Door 1, the host opens a goat behind Door 3. Should you switch to Door 2?", "Hint: Think of 100 doors instead of 3.", "Yes — switching doubles your odds", "Staying wins 1/3 of the time; switching wins 2/3 because the host uses knowledge to avoid the car."),
            ("CULTURE & TECH", "Where did the term 'computer bug' get popularized in 1947?", "Hint: Admiral Grace Hopper logged it.", "A real moth stuck in a relay", "Operators taped the moth directly into the Harvard Mark II logbook: 'First actual case of bug being found.'"),

            ("SPACE & PHYSICS", "Roughly how long does sunlight take to travel from the Sun to Earth?", "Hint: About 93 million miles away.", "8 minutes and 20 seconds", "When you look at the Sun safely, you're seeing where it was eight minutes in the past."),
            ("WEIRD HISTORY", "In 1932, Australia famously fought — and lost — a brief military campaign against which bird?", "Hint: Flightless and very fast.", "Emus", "During the Great Emu War, soldiers struggled to hit agile flocks of 20,000 birds across Western Australia."),
            ("NATURE", "Which creature can sleep for up to three years straight in extreme dry weather?", "Hint: It carries its shell.", "A snail", "Desert and garden snails seal themselves inside their shell with dried mucus to survive drought."),
            ("WORD ORIGINS", "What does the Japanese word 'tsundoku' describe?", "Hint: Pocket Stacks users know this well.", "Buying books and letting them pile up unread", "A lovingly specific term for the ever-growing stack beside your bed."),
            ("LOGIC PARADOX", "In a room of just 23 random people, what is the chance two share the exact same birthday?", "Hint: Higher than intuition suggests.", "About 50.7%", "With 23 people there are 253 distinct pairs to compare — not just 22!"),
            ("CULTURE & TECH", "Why is the QWERTY keyboard layout arranged the way it is?", "Hint: Early 1870s mechanical constraint.", "To prevent typewriter arms from jamming", "Christopher Sholes separated common adjacent letter pairs so metal typebars wouldn't collide."),

            ("SPACE & PHYSICS", "If you stood on the Moon, what color would the daytime sky appear?", "Hint: No atmosphere to scatter blue light.", "Pitch black", "Without air molecules causing Rayleigh scattering, the Sun blazes against pure star-speckled blackness."),
            ("WEIRD HISTORY", "Which ancient library was famously rivaled by Pergamum — inspiring the invention of parchment?", "Hint: Egypt cut off papyrus exports.", "The Library of Alexandria", "Pergamum turned animal skins into durable 'parchment' when papyrus supplies were blocked."),
            ("NATURE", "What is a group of crows called?", "Hint: Straight out of a thriller.", "A murder", "While a group of owls is called a parliament, and flamingos form a flamboyance."),
            ("WORD ORIGINS", "What is a word called that reads identically forward and backward?", "Hint: Like 'radar' or 'kayak'.", "A palindrome", "From the Greek roots meaning 'running back again'."),
            ("LOGIC PARADOX", "If you replace every single wooden plank on a ship one by one, is it still the same ship?", "Hint: Famous Greek thought experiment.", "The Ship of Theseus", "It asks whether identity lives in physical matter, continuous form, or shared memory."),
            ("CULTURE & TECH", "What does the 'E' in 'E-Ink' stand for?", "Hint: Microcapsules of black and white pigment.", "Electronic", "Electronic Ink moves physically charged pigment particles inside tiny capsules, using zero power to hold an image."),

            ("SPACE & PHYSICS", "Which moon in our solar system has thick orange clouds and lakes of liquid methane?", "Hint: Orbits Saturn.", "Titan", "Titan is the only moon known to have a dense atmosphere and stable liquid seas on its surface."),
            ("WEIRD HISTORY", "What ancient Roman concrete ingredient lets 2,000-year-old harbors actually grow stronger in seawater?", "Hint: Found near volcanoes.", "Volcanic ash (pozzolana) & lime clasts", "Hot-mixed lime reacts with seawater to self-heal cracks over centuries."),
            ("NATURE", "About how many times a minute does a resting adult blue whale's heart beat?", "Hint: Single digits!", "2 to 8 times per minute", "When diving deep, a blue whale's heart can slow all the way down to two beats per minute."),
            ("WORD ORIGINS", "What English word contains all five standard vowels (A, E, I, O, U) in exact alphabetical order?", "Hint: Playfully unserious.", "Facetious", "Add 'Y' at the end ('facetiously') and all six vowels appear in order!"),
            ("LOGIC PARADOX", "A bat and a ball cost $1.10 total. The bat costs $1.00 more than the ball. How much does the ball cost?", "Hint: Not 10 cents!", "5 cents ($0.05)", "If the ball is $0.05, the bat is $1.05 — $1.00 more — and together they total $1.10."),
            ("CULTURE & TECH", "Approximately how many pixels wide and tall is your BOOX Picco's screen?", "Hint: Checked every day in Pocket Stacks!", "480 × 800 pixels", "A 3.97-inch pocket E-Ink display — sharp, lightweight, and built for pure distraction-free reading."),
        };

        var pages = new List<EpubPage>
        {
            new("t_intro", "t00_intro.xhtml", "00. How to Use",
                """
                <p class="cat">POCKET TRIVIA DECK · 30 CARDS</p>
                <p class="q">Read. Guess. Flip once.</p>
                <p class="exp">Every question sits cleanly on one Picco screen. Flip forward one page to check the answer and explanation, then flip forward again for the next card.</p>
                <p class="hint">Topics: Space &amp; Physics · Weird History · Nature · Word Origins · Logic Paradoxes · Culture &amp; Tech</p>
                """)
        };

        for (int i = 0; i < cards.Length; i++)
        {
            var c = cards[i];
            pages.Add(new EpubPage($"t{i + 1}q", $"t{i + 1:00}q.xhtml", $"Card {i + 1:00} · {c.Cat}",
                $"<p class=\"cat\">CARD {i + 1:00} / {cards.Length}  ·  {WebUtility.HtmlEncode(c.Cat)}</p>" +
                $"<p class=\"q\">{WebUtility.HtmlEncode(c.Q)}</p>" +
                $"<p class=\"hint\"><em>{WebUtility.HtmlEncode(c.Hint)}</em></p>" +
                "<p class=\"hint\">Flip forward for answer →</p>"));
            pages.Add(new EpubPage($"t{i + 1}a", $"t{i + 1:00}a.xhtml", $"Answer {i + 1:00}",
                $"<p class=\"cat\">CARD {i + 1:00} · ANSWER</p>" +
                $"<p class=\"ans\">{WebUtility.HtmlEncode(c.A)}</p>" +
                $"<p class=\"exp\">{WebUtility.HtmlEncode(c.Exp)}</p>"));
        }

        string epubPath = Path.Combine(tmpDir, "trivia_deck.epub");
        BuildTempEpub(epubPath, "urn:uuid:7e301003-4400-4a11-8888-000000000003", title, author, css, pages, new Dictionary<string, byte[]>());

        using SKBitmap cover = RenderTriviaDeckCover();
        if (!string.IsNullOrWhiteSpace(previewDir))
            File.WriteAllBytes(Path.Combine(previewDir, "cover_trivia_deck.png"), EncodePng(cover));

        return CompileAndValidate(
            booksDir, filename, epubPath, cover, title, author,
            deweyCode: "793.73", category: "nonfiction",
            genres: new List<string> { "Trivia", "Flashcards", "Games" });
    }
}
