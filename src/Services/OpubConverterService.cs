using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SkiaSharp;

namespace PocketShelf.Services;

public sealed record OpubConvertOptions(
    string AlignMode = "left",
    float TextIndentEm = 0f,
    string CoverStyle = "smart",
    bool StripToc = false,
    SKBitmap? CustomCover = null,
    string? TitleOverride = null,
    string? AuthorOverride = null
);

public sealed record OpubConvertResult(
    string OutputPath,
    long InputBytes,
    long OutputBytes,
    int ChapterCount,
    int ParagraphCount,
    int ElementCount,
    int ImageCount,
    int StyleCount,
    int TocCount,
    int ProgressSlotCount,
    string Title,
    string Author,
    string BookId
);

public sealed record OpubMetaResult(
    string Title,
    string Author,
    string Language,
    string BookId,
    string Md5Sum,
    string Isbn,
    int CoverOriginIdx
);

public sealed record OpubValidationReport(
    bool Valid,
    string Summary,
    int FileSize,
    int ChapterCount,
    int ParagraphCount,
    int ElementCount,
    int StyleCount,
    int ResourceCount,
    int TocCount,
    int ProgressCount,
    bool CoverDecoded
);

public static class OpubConverterService
{
    //Exact 72-byte BFPE resource FlatBuffer header template verified from official Dracula.opub
    private static readonly byte[] ResourceHeaderTemplate72 =
    {
        0x1C, 0x00, 0x00, 0x00, 0x00, 0x00, 0x16, 0x00, 0x1A, 0x00, 0x06, 0x00, 0x0C, 0x00, 0x07, 0x00,
        0x08, 0x00, 0x10, 0x00, 0x14, 0x00, 0x09, 0x00, 0x0A, 0x00, 0x0B, 0x00, 0x16, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x02, 0x01, 0x01, 0x01, 0x04, 0x01, 0x14, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x06, 0x00, 0x08, 0x00, 0x04, 0x00, 0x06, 0x00, 0x00, 0x00,
        0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
    };

    private sealed record StyleSpec(
        bool IsBlock,
        float FontSize,
        uint FontSizeUnit,
        byte FontWeight,
        byte FontStyle,
        byte TextAlign,
        float TextIndent,
        uint TextIndentUnit,
        float MarginTop,
        uint MarginTopUnit,
        float MarginBottom,
        uint MarginBottomUnit,
        float MarginLeft,
        uint MarginLeftUnit,
        bool HasWidth = false,
        float Width = 0f,
        uint WidthUnit = 2,
        bool HasHeight = false,
        float Height = 0f,
        uint HeightUnit = 2
    );

    private sealed record CssLen(float Value, uint Unit);

    private sealed record ParsedElement(byte UnionType, string Text, uint ResourceId, uint StyleId);

    private sealed record ParsedParagraph(uint ParaType, uint StyleId, uint BoxIdx, int FirstElemIdx, int ElemCount);

    private sealed record ParsedChapter(
        string Id,
        string Title,
        string SourceZipPath,
        List<ParsedParagraph> Paragraphs,
        List<ParsedElement> Elements,
        List<(uint StyleId, uint ParentBoxIdx)> Boxes,
        Dictionary<string, int> AnchorToParaIdx
    );

    private sealed record TocItem(string Title, string Href, ushort Level, ushort ChapterIdx, ushort? ParaIdx);

    private sealed class ResourceBlob
    {
        public required byte SizeTier { get; init; }
        public required byte BppFlag { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }
        public required byte[] Pixels { get; init; }
    }

    // --- Public Metadata & Validation ---

    public static OpubMetaResult? ReadOpubMeta(string opubPath)
    {
        try
        {
            if (!File.Exists(opubPath)) return null;
            using var fs = new FileStream(opubPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 0x64) return null;

            int hdrLen = (int)Math.Min(512, fs.Length);
            byte[] hdr = new byte[hdrLen];
            fs.ReadExactly(hdr);

            if (!TryParseRootHeader(hdr, out int metaOff, out int metaLen, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _))
                return null;
            if (metaOff <= 0 || metaLen <= 0 || metaLen > 4 * 1024 * 1024 || (long)metaOff + metaLen > fs.Length)
                return null;

            fs.Seek(metaOff, SeekOrigin.Begin);
            byte[] metaBuf = new byte[metaLen];
            fs.ReadExactly(metaBuf);

            Dictionary<string, string> kv = ParseMetadataKv(metaBuf);
            string title = kv.GetValueOrDefault("title", "");
            if (string.IsNullOrWhiteSpace(title)) title = Path.GetFileNameWithoutExtension(opubPath);
            string author = kv.GetValueOrDefault("creator", "Unknown");
            if (string.IsNullOrWhiteSpace(author)) author = "Unknown";
            string lang = kv.GetValueOrDefault("language", "en");
            string bookId = kv.GetValueOrDefault("bookId", "");
            string md5 = kv.GetValueOrDefault("md5sum", "");
            string isbn = kv.GetValueOrDefault("isbn", "");
            int covOrigin = int.TryParse(kv.GetValueOrDefault("cover-origin", "-1"), out int ci) ? ci : -1;
            return new OpubMetaResult(title, author, lang, bookId, md5, isbn, covOrigin);
        }
        catch
        {
            return null;
        }
    }

    public static void UpdateOpubMetadata(string opubPath, string? title, string? author)
    {
        if (!File.Exists(opubPath))
            throw new FileNotFoundException("OPUB file not found.", opubPath);

        byte[] data = File.ReadAllBytes(opubPath);
        if (!TryParseRootHeader(
            data,
            out int metaOff, out int metaLen,
            out _, out _,
            out _, out _,
            out _, out _,
            out _, out _,
            out _, out _,
            out _, out string rootErr))
        {
            throw new InvalidDataException(rootErr);
        }

        if (!TryReadVtable(data, out int rootOff, out int[] rf) || rf.Length < 5 || rf[4] == 0)
            throw new InvalidDataException("Invalid root FlatBuffer header.");

        Dictionary<string, string> meta = ParseMetadataKv(data.AsSpan(metaOff, metaLen));
        if (!string.IsNullOrWhiteSpace(title))
            meta["title"] = title.Trim();
        if (author is not null)
            meta["creator"] = string.IsNullOrWhiteSpace(author) ? "Unknown" : author.Trim();

        byte[] newMeta = BuildMetadataFlatBuffer(meta.Select(kv => (kv.Key, kv.Value)).ToList());
        string tmp = opubPath + ".meta.tmp";
        try
        {
            if (newMeta.Length <= metaLen)
            {
                byte[] patched = (byte[])data.Clone();
                newMeta.CopyTo(patched, metaOff);
                if (newMeta.Length < metaLen)
                    Array.Clear(patched, metaOff + newMeta.Length, metaLen - newMeta.Length);
                BinaryPrimitives.WriteInt32LittleEndian(patched.AsSpan(rootOff + rf[4] + 4, 4), newMeta.Length);
                File.WriteAllBytes(tmp, patched);
            }
            else
            {
                using var ms = new MemoryStream(data.Length + newMeta.Length + 16);
                ms.Write(data, 0, data.Length);
                Align8(ms);
                int newMetaOff = (int)ms.Position;
                ms.Write(newMeta, 0, newMeta.Length);
                int newTotalSize = (int)ms.Length;

                byte[] patched = ms.ToArray();
                BinaryPrimitives.WriteInt32LittleEndian(patched.AsSpan(rootOff + rf[4], 4), newMetaOff);
                BinaryPrimitives.WriteInt32LittleEndian(patched.AsSpan(rootOff + rf[4] + 4, 4), newMeta.Length);
                if (rf[2] != 0)
                    BinaryPrimitives.WriteInt32LittleEndian(patched.AsSpan(rootOff + rf[2], 4), newTotalSize);
                File.WriteAllBytes(tmp, patched);
            }

            OpubValidationReport report = ValidateOpub(tmp);
            if (!report.Valid)
                throw new InvalidDataException($"Updated OPUB failed validation: {report.Summary}");

            File.Move(tmp, opubPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tmp)) File.Delete(tmp);
            throw;
        }
    }

    public static OpubValidationReport ValidateOpub(string opubPath)
    {
        OpubValidationReport Fail(string reason, int size = 0)
            => new(false, reason, size, 0, 0, 0, 0, 0, 0, 0, false);

        try
        {
            if (!File.Exists(opubPath)) return Fail("File does not exist.");
            byte[] data = File.ReadAllBytes(opubPath);
            int size = data.Length;
            if (size < 0x100) return Fail($"File too small ({size} B).", size);
            if (Encoding.ASCII.GetString(data, 0x2C, 4) != "BFPE") return Fail("Missing BFPE magic at 0x2C.", size);

            if (!TryParseRootHeader(
                data,
                out int metaOff, out int metaLen,
                out int tocOff, out int tocLen,
                out int chapOff, out int chapLen,
                out int styleOff, out int styleLen,
                out int resOff, out int resLen,
                out int progOff, out int progLen,
                out int declaredSize, out string rootErr))
            {
                return Fail(rootErr, size);
            }

            if (declaredSize != size)
                return Fail($"Header fileSize {declaredSize} != actual {size}.", size);

            if (!CheckRange(metaOff, metaLen, size)) return Fail("Metadata out of bounds.", size);
            if (tocLen % 8 != 0 || !CheckRange(tocOff, tocLen, size)) return Fail("TOC table invalid bounds.", size);
            if (chapLen % 8 != 0 || !CheckRange(chapOff, chapLen, size)) return Fail("Chapter table invalid bounds.", size);
            if (styleLen % 8 != 0 || !CheckRange(styleOff, styleLen, size)) return Fail("Style table invalid bounds.", size);
            if (resLen % 8 != 0 || !CheckRange(resOff, resLen, size)) return Fail("Resource table invalid bounds.", size);
            if (progLen % 8 != 0 || !CheckRange(progOff, progLen, size)) return Fail("Progress table invalid bounds.", size);

            int chapCount = chapLen / 8;
            int styleCount = styleLen / 8;
            int resCount = resLen / 8;
            int tocCount = tocLen / 8;
            int progCount = progLen / 8;

            if (chapCount == 0) return Fail("Book has 0 chapters.", size);
            if (styleCount == 0) return Fail("Book has 0 styles.", size);

            // Validate metadata KV entries
            Dictionary<string, string> meta = ParseMetadataKv(data.AsSpan(metaOff, metaLen));
            if (!meta.ContainsKey("title") || !meta.ContainsKey("bookId"))
                return Fail("Metadata missing title or bookId.", size);

            foreach (string covKey in new[] { "cover-origin", "cover-middle", "cover-small", "cover-tiny", "external-cover-origin", "external-cover-middle", "external-cover-small", "external-cover-tiny" })
            {
                if (meta.TryGetValue(covKey, out string? idxStr) && int.TryParse(idxStr, out int rIdx))
                {
                    if (rIdx < 0 || rIdx >= resCount)
                        return Fail($"Metadata {covKey}={rIdx} out of range [0..{resCount - 1}].", size);
                }
            }

            // Validate styles
            for (int si = 0; si < styleCount; si++)
            {
                int off = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(styleOff + si * 8, 4));
                int len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(styleOff + si * 8 + 4, 4));
                if (!CheckRange(off, len, size) || len < 16)
                    return Fail($"Style[{si}] out of bounds.", size);
                if (!ValidateFlatBufferTable(data.AsSpan(off, len)))
                    return Fail($"Style[{si}] invalid FlatBuffer vtable.", size);
            }

            // Validate resources
            for (int ri = 0; ri < resCount; ri++)
            {
                int off = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(resOff + ri * 8, 4));
                int len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(resOff + ri * 8 + 4, 4));
                if (!CheckRange(off, len, size) || len < 72)
                    return Fail($"Resource[{ri}] out of bounds.", size);
                byte bpp = data[off + 0x26];
                int w = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(off + 0x2C, 4));
                int h = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(off + 0x30, 4));
                int dlen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(off + 0x44, 4));
                if (w <= 0 || h <= 0 || 72 + dlen > len)
                    return Fail($"Resource[{ri}] invalid dimensions/data length ({w}x{h}, {dlen}).", size);
                int expected = bpp == 4 ? w * h : ((w + 7) / 8) * h;
                if (dlen != expected)
                    return Fail($"Resource[{ri}] pixel byte count {dlen} != expected {expected} (bpp={bpp}).", size);
            }

            // Validate TOC entries
            for (int ti = 0; ti < tocCount; ti++)
            {
                int off = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(tocOff + ti * 8, 4));
                int len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(tocOff + ti * 8 + 4, 4));
                if (!CheckRange(off, len, size) || len < 12)
                    return Fail($"TOC[{ti}] out of bounds.", size);
                ReadOnlySpan<byte> tbuf = data.AsSpan(off, len);
                if (!TryReadVtable(tbuf, out int tr, out int[] tf))
                    return Fail($"TOC[{ti}] invalid vtable.", size);
                if (ti > 0 && tf.Length > 3 && tf[3] != 0)
                {
                    ushort chRef = BinaryPrimitives.ReadUInt16LittleEndian(tbuf.Slice(tr + tf[3], 2));
                    if (chRef >= chapCount)
                        return Fail($"TOC[{ti}] chapterIdx {chRef} >= {chapCount}.", size);
                }
            }

            // Validate Chapters & accumulate paragraph counts
            int totalParas = 0;
            int totalElems = 0;
            var paraCountsPerChap = new int[chapCount];

            for (int ci = 0; ci < chapCount; ci++)
            {
                int off = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(chapOff + ci * 8, 4));
                int len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(chapOff + ci * 8 + 4, 4));
                if (!CheckRange(off, len, size) || len < 32)
                    return Fail($"Chapter[{ci}] header out of bounds.", size);

                ReadOnlySpan<byte> chBuf = data.AsSpan(off, len);
                if (!TryReadVtable(chBuf, out int cr, out int[] cf) || cf.Length < 10)
                    return Fail($"Chapter[{ci}] header invalid vtable.", size);

                int bodyOff = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[3], 4));
                int bodyLen = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[3] + 4, 4));
                if (!CheckRange(bodyOff, bodyLen, size))
                    return Fail($"Chapter[{ci}] body out of bounds.", size);

                int f4Rel = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[4], 4));
                int f4Len = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[4] + 4, 4));
                int f7Rel = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[7], 4));
                int f7Len = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[7] + 4, 4));
                int paraCount = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[8], 4));
                int elemCount = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[9], 4));
                int boxCount = (cf.Length > 11 && cf[11] != 0)
                    ? BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[11], 4))
                    : 0;

                paraCountsPerChap[ci] = paraCount;
                totalParas += paraCount;
                totalElems += elemCount;

                if (f4Len != paraCount * 20 || !CheckRange(f4Rel, f4Len, bodyLen))
                    return Fail($"Chapter[{ci}] paragraph slice invalid.", size);
                if (f7Len != (elemCount + boxCount) * 8 || !CheckRange(f7Rel, f7Len, bodyLen))
                    return Fail($"Chapter[{ci}] element/box slice invalid.", size);

                ReadOnlySpan<byte> body = data.AsSpan(bodyOff, bodyLen);

                for (int p = 0; p < paraCount; p++)
                {
                    int pOff = f4Rel + p * 20;
                    uint pStyle = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(pOff + 4, 4));
                    uint boxIdx = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(pOff + 8, 4));
                    uint firstEl = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(pOff + 12, 4));
                    uint elCnt = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(pOff + 16, 4));
                    if (pStyle == 0 || pStyle > (uint)styleCount)
                        return Fail($"Chapter[{ci}] para[{p}] styleId {pStyle} out of [1..{styleCount}].", size);
                    if (boxIdx > (uint)boxCount)
                        return Fail($"Chapter[{ci}] para[{p}] boxIdx {boxIdx} > {boxCount}.", size);
                    if ((ulong)firstEl + elCnt > (ulong)elemCount)
                        return Fail($"Chapter[{ci}] para[{p}] elem span out of range.", size);
                }

                for (int e = 0; e < elemCount; e++)
                {
                    int eOff = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(f7Rel + e * 8, 4));
                    int eLen = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(f7Rel + e * 8 + 4, 4));
                    if (!CheckRange(eOff, eLen, bodyLen) || eLen < 20)
                        return Fail($"Chapter[{ci}] elem[{e}] out of bounds.", size);
                    ReadOnlySpan<byte> el = body.Slice(eOff, eLen);
                    if (!TryReadVtable(el, out int er, out int[] ef) || ef.Length < 2 || ef[0] == 0 || ef[1] == 0)
                        return Fail($"Chapter[{ci}] elem[{e}] invalid outer table.", size);

                    byte ut = el[er + ef[0]];
                    if (ut is < 1 or > 4)
                        return Fail($"Chapter[{ci}] elem[{e}] invalid union type {ut}.", size);

                    int relInner = BinaryPrimitives.ReadInt32LittleEndian(el.Slice(er + ef[1], 4));
                    int innerOff = er + ef[1] + relInner;
                    if (innerOff < 0 || innerOff + 4 > el.Length)
                        return Fail($"Chapter[{ci}] elem[{e}] inner offset invalid.", size);
                    if (!TryReadVtable(el, innerOff, out int[] inf))
                        return Fail($"Chapter[{ci}] elem[{e}] inner vtable invalid.", size);

                    if (ut == 1 && inf.Length >= 2 && inf[1] != 0)
                    {
                        uint st = BinaryPrimitives.ReadUInt32LittleEndian(el.Slice(innerOff + inf[1], 4));
                        if (st == 0 || st > (uint)styleCount)
                            return Fail($"Chapter[{ci}] elem[{e}] text styleId {st} out of range.", size);
                    }
                    else if (ut == 2 && inf.Length >= 2)
                    {
                        uint rid = BinaryPrimitives.ReadUInt32LittleEndian(el.Slice(innerOff + inf[0], 4));
                        uint st = BinaryPrimitives.ReadUInt32LittleEndian(el.Slice(innerOff + inf[1], 4));
                        if (rid >= (uint)resCount)
                            return Fail($"Chapter[{ci}] elem[{e}] resourceId {rid} >= {resCount}.", size);
                        if (st == 0 || st > (uint)styleCount)
                            return Fail($"Chapter[{ci}] elem[{e}] img styleId {st} out of range.", size);
                    }
                }

                for (int b = 0; b < boxCount; b++)
                {
                    int bSlot = f7Rel + (elemCount + b) * 8;
                    uint bStyle = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(bSlot, 4));
                    uint bParent = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(bSlot + 4, 4));
                    if (bStyle == 0 || bStyle > (uint)styleCount)
                        return Fail($"Chapter[{ci}] box[{b}] styleId {bStyle} out of range.", size);
                    if (bParent > (uint)boxCount)
                        return Fail($"Chapter[{ci}] box[{b}] parentBoxIdx {bParent} > {boxCount}.", size);
                }
            }

            // Validate progress slots
            for (int pi = 0; pi < progCount; pi++)
            {
                uint cIdx = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(progOff + pi * 8, 4));
                uint pIdx = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(progOff + pi * 8 + 4, 4));
                if (cIdx >= (uint)chapCount || pIdx >= (uint)paraCountsPerChap[cIdx])
                    return Fail($"Progress[{pi}] ({cIdx}, {pIdx}) out of bounds.", size);
            }

            bool coverDecoded = false;
            using (SKBitmap? cov = PiccoFormatsService.ReadOpubCover(opubPath))
            {
                coverDecoded = cov is { Width: > 0, Height: > 0 };
            }

            return new OpubValidationReport(
                true,
                $"Valid BFPE ({chapCount} chapters, {totalParas} paragraphs, {totalElems} elements, {resCount} resources)",
                size,
                chapCount,
                totalParas,
                totalElems,
                styleCount,
                resCount,
                tocCount,
                progCount,
                coverDecoded
            );
        }
        catch (Exception ex)
        {
            return Fail($"Validation exception: {ex.Message}");
        }
    }

    // --- EPUB -> OPUB Conversion ---

    // --- Unified Multi-Format Document -> OPUB Entry & Compiler Context ---

    public static (string Title, string Author, byte[]? CoverBytes, string FormatTag) ReadSourcePreviewMeta(string srcPath)
    {
        string ext = Path.GetExtension(srcPath).ToLowerInvariant();
        if (ext == ".epub")
        {
            EpubMetaResult em = PiccoFormatsService.ReadEpubMeta(srcPath);
            return (em.Title, em.Author, em.CoverBytes, "EPUB");
        }
        if (DocumentImportService.IsDocumentFormat(srcPath))
        {
            ParsedDocumentInput doc = DocumentImportService.ParseDocument(srcPath);
            string tag = ext.TrimStart('.').ToUpperInvariant() switch
            {
                "MARKDOWN" => "MD",
                var x => x
            };
            return (doc.Title, doc.Author, doc.CoverBytes, tag);
        }
        return (Path.GetFileNameWithoutExtension(srcPath), "Unknown", null, ext.TrimStart('.').ToUpperInvariant());
    }

    public static OpubConvertResult ConvertDocumentToOpub(
        string srcPath,
        string opubPath,
        OpubConvertOptions? options = null,
        Action<int, string>? progress = null)
    {
        if (Path.GetExtension(srcPath).Equals(".epub", StringComparison.OrdinalIgnoreCase))
            return ConvertEpubToOpub(srcPath, opubPath, options, progress);

        options ??= new OpubConvertOptions();
        progress?.Invoke(5, $"Parsing {Path.GetExtension(srcPath).ToUpperInvariant()} document…");

        long inputBytes = new FileInfo(srcPath).Length;
        string md5Hex;
        using (FileStream fs = File.OpenRead(srcPath))
            md5Hex = Convert.ToHexString(MD5.HashData(fs)).ToLowerInvariant();

        ParsedDocumentInput doc = DocumentImportService.ParseDocument(srcPath);
        string title = !string.IsNullOrWhiteSpace(options.TitleOverride) ? options.TitleOverride!.Trim() : doc.Title;
        string author = !string.IsNullOrWhiteSpace(options.AuthorOverride) ? options.AuthorOverride!.Trim() : doc.Author;
        string bookId = NormalizeBookId(doc.Uid, title, author);
        string isbn = bookId;

        var ctx = new OpubCompilerContext(options);

        (uint ResId, uint StyleId)? RegisterDiskImage(string baseDir, string rawSrc)
        {
            try
            {
                string clean = Uri.UnescapeDataString(rawSrc.Split('#')[0]).Trim();
                if (string.IsNullOrEmpty(clean)) return null;
                string full = Path.GetFullPath(Path.IsPathRooted(clean) ? clean : Path.Combine(baseDir, clean));
                if (!File.Exists(full)) return null;
                return ctx.TryRegisterInlineImageFromBytes(full, File.ReadAllBytes(full));
            }
            catch
            {
                return null;
            }
        }

        SKBitmap? coverSource = ResolveCoverSource(options, doc.CoverBytes, title, author, out bool disposeCover);
        try
        {
            var chapters = new List<ParsedChapter>();
            ctx.PrependCoverChapter(coverSource, chapters);

            int total = Math.Max(1, doc.Chapters.Count);
            for (int ci = 0; ci < doc.Chapters.Count; ci++)
            {
                DocChapterInput chIn = doc.Chapters[ci];
                progress?.Invoke(22 + (ci * 52) / total, $"Compiling section {ci + 1}/{total}…");
                ParsedChapter parsed = ParseHtmlChapter(
                    chIn.Id,
                    $"{chIn.Id}.xhtml",
                    chIn.BaseDir,
                    chIn.Html,
                    ctx,
                    imgSrc => RegisterDiskImage(chIn.BaseDir, imgSrc),
                    overrideTitle: chIn.Title
                );
                if (parsed.Paragraphs.Count > 0) chapters.Add(parsed);
            }

            if (chapters.Count <= 1)
                chapters.Add(ctx.CreateFallbackChapter(title, author));

            var tocItems = new List<TocItem> { new(title, "toc.ncx", 0, 0, null) };
            for (int i = 0; i < chapters.Count; i++)
            {
                if (i == 0 && chapters[i].Id == "coverpage-wrapper") continue;
                tocItems.Add(new TocItem(chapters[i].Title, $"{chapters[i].Id}.xhtml", 1, (ushort)i, null));
            }

            return ctx.FinalizeOpub(opubPath, inputBytes, md5Hex, bookId, isbn, title, author, doc.Language, coverSource, chapters, tocItems, progress);
        }
        finally
        {
            if (disposeCover) coverSource.Dispose();
        }
    }

    private sealed class OpubCompilerContext
    {
        public readonly OpubConvertOptions Options;
        public readonly Dictionary<StyleSpec, uint> StyleMap = new();
        public readonly List<StyleSpec> StyleList = new();
        public readonly List<ResourceBlob> Resources = new();
        public readonly Dictionary<string, (uint ResId, uint StyleId)> ImageCache = new(StringComparer.OrdinalIgnoreCase);

        public readonly byte BodyAlign;
        public readonly float BodyIndent;
        public readonly uint BodyBoxStyleId;
        public readonly uint BodyParaStyleId;
        public readonly uint QuoteParaStyleId;
        public readonly uint H1ParaStyleId;
        public readonly uint H2ParaStyleId;
        public readonly uint H3ParaStyleId;
        public readonly uint HrParaStyleId;
        public readonly uint SpanNormalId;
        public readonly uint SpanBoldId;
        public readonly uint SpanItalicId;
        public readonly uint SpanBoldItalicId;
        public readonly uint SpanH1Id;
        public readonly uint SpanH2Id;
        public readonly uint SpanH3Id;
        public readonly uint SpanSmallId;
        public readonly uint CoverBoxParaStyleId;
        public readonly uint CoverImgStyleId;

        public OpubCompilerContext(OpubConvertOptions options)
        {
            Options = options;
            BodyAlign = options.AlignMode.Equals("justify", StringComparison.OrdinalIgnoreCase) ? (byte)4 : (byte)1;
            BodyIndent = Math.Clamp(options.TextIndentEm, 0f, 3f);

            BodyBoxStyleId = GetStyleId(new StyleSpec(true, 1f, 3, 1, 1, BodyAlign, 0f, 5, 0f, 3, 0f, 3, 0f, 3));
            BodyParaStyleId = GetStyleId(new StyleSpec(true, 1f, 3, 1, 1, BodyAlign, BodyIndent, 3, 0.25f, 3, 0.25f, 3, 0f, 2));
            QuoteParaStyleId = GetStyleId(new StyleSpec(true, 1f, 3, 1, 1, BodyAlign, 0f, 5, 0.35f, 3, 0.35f, 3, 1.5f, 3));
            H1ParaStyleId = GetStyleId(new StyleSpec(true, 1.4f, 3, 2, 1, 3, 0f, 3, 0.6f, 3, 0.4f, 3, 0f, 3));
            H2ParaStyleId = GetStyleId(new StyleSpec(true, 1.2f, 3, 2, 1, 3, 0f, 3, 0.5f, 3, 0.3f, 3, 0f, 3));
            H3ParaStyleId = GetStyleId(new StyleSpec(true, 1.08f, 3, 2, 1, BodyAlign, 0f, 3, 0.4f, 3, 0.25f, 3, 0f, 3));
            HrParaStyleId = GetStyleId(new StyleSpec(false, 0.8f, 5, 1, 1, 3, 0f, 3, 0f, 3, 0f, 3, 0f, 3));

            SpanNormalId = GetStyleId(new StyleSpec(false, 1f, 3, 1, 1, BodyAlign, 0f, 3, 0f, 3, 0f, 3, 0f, 3));
            SpanBoldId = GetStyleId(new StyleSpec(false, 1f, 3, 2, 1, BodyAlign, 0f, 3, 0f, 3, 0f, 3, 0f, 3));
            SpanItalicId = GetStyleId(new StyleSpec(false, 1f, 3, 1, 2, BodyAlign, 0f, 3, 0f, 3, 0f, 3, 0f, 3));
            SpanBoldItalicId = GetStyleId(new StyleSpec(false, 1f, 3, 2, 2, BodyAlign, 0f, 3, 0f, 3, 0f, 3, 0f, 3));
            SpanH1Id = GetStyleId(new StyleSpec(false, 1.4f, 3, 2, 1, 3, 0f, 3, 0f, 3, 0f, 3, 0f, 3));
            SpanH2Id = GetStyleId(new StyleSpec(false, 1.2f, 3, 2, 1, 3, 0f, 3, 0f, 3, 0f, 3, 0f, 3));
            SpanH3Id = GetStyleId(new StyleSpec(false, 1.08f, 3, 2, 1, BodyAlign, 0f, 3, 0f, 3, 0f, 3, 0f, 3));
            SpanSmallId = GetStyleId(new StyleSpec(false, 0.85f, 3, 1, 1, BodyAlign, 0f, 3, 0f, 3, 0f, 3, 0f, 3));

            CoverBoxParaStyleId = GetStyleId(new StyleSpec(true, 1f, 3, 1, 1, 3, 0f, 3, 0f, 3, 0f, 3, 0f, 3, HasHeight: true, Height: 100f, HeightUnit: 5));
            CoverImgStyleId = GetStyleId(new StyleSpec(false, 1f, 3, 1, 1, 3, 0f, 3, 0f, 3, 0f, 3, 0f, 3, HasHeight: true, Height: 100f, HeightUnit: 5));
        }

        public uint GetStyleId(StyleSpec spec)
        {
            if (StyleMap.TryGetValue(spec, out uint id)) return id;
            StyleList.Add(spec);
            uint newId = (uint)StyleList.Count;
            StyleMap[spec] = newId;
            return newId;
        }

        public uint GetAlignedParaStyle(byte align, uint fallbackStyleId)
        {
            if (align == 0 || align == BodyAlign) return fallbackStyleId;
            return GetStyleId(new StyleSpec(true, 1f, 3, 1, 1, align, align == 3 ? 0f : BodyIndent, 3, 0.25f, 3, 0.25f, 3, 0f, 2));
        }

        public uint GetSpanStyle(bool bold, bool italic, bool small, int headingLevel, byte align)
        {
            if (headingLevel == 1) return SpanH1Id;
            if (headingLevel == 2) return SpanH2Id;
            if (headingLevel >= 3) return SpanH3Id;
            if (small && !bold && !italic && align == 0) return SpanSmallId;
            byte a = align == 0 ? BodyAlign : align;
            if (a == BodyAlign && !small)
            {
                if (bold && italic) return SpanBoldItalicId;
                if (bold) return SpanBoldId;
                if (italic) return SpanItalicId;
                return SpanNormalId;
            }
            return GetStyleId(new StyleSpec(
                false,
                small ? 0.85f : 1f,
                3,
                bold ? (byte)2 : (byte)1,
                italic ? (byte)2 : (byte)1,
                a,
                0f, 3, 0f, 3, 0f, 3, 0f, 3
            ));
        }

        public uint AddGrayResource(SKBitmap bmp, byte sizeTier)
        {
            using SKBitmap? grayOwned = bmp.ColorType == SKColorType.Gray8 ? null : ToGray8(bmp);
            SKBitmap g = grayOwned ?? bmp;
            Resources.Add(new ResourceBlob
            {
                SizeTier = sizeTier,
                BppFlag = 4,
                Width = g.Width,
                Height = g.Height,
                Pixels = CopyGrayRowBytes(g)
            });
            return (uint)(Resources.Count - 1);
        }

        public uint Add1BitResource(SKBitmap bmp, int w, int h, byte sizeTier)
        {
            using SKBitmap fitted = FitCoverGray(bmp, w, h);
            byte[] bw = PiccoFormatsService.SmartDither1Bit(CopyGrayRowBytes(fitted), w, h);
            int stride = (w + 7) / 8;
            Resources.Add(new ResourceBlob
            {
                SizeTier = sizeTier,
                BppFlag = 1,
                Width = w,
                Height = h,
                Pixels = Pack1BitMsb(bw, w, h, stride)
            });
            return (uint)(Resources.Count - 1);
        }

        public (uint ResId, uint StyleId)? TryRegisterInlineImageFromBytes(string key, byte[] raw)
        {
            if (ImageCache.TryGetValue(key, out var cached)) return cached;
            using SKBitmap? decoded = SKBitmap.Decode(raw);
            if (decoded is null || decoded.Width <= 0 || decoded.Height <= 0) return null;

            double scale = Math.Min(1.0, Math.Min(480.0 / decoded.Width, 720.0 / decoded.Height));
            int nw = Math.Max(1, (int)Math.Round(decoded.Width * scale));
            int nh = Math.Max(1, (int)Math.Round(decoded.Height * scale));

            using SKBitmap? resized = (nw != decoded.Width || nh != decoded.Height)
                ? decoded.Resize(new SKImageInfo(nw, nh, decoded.ColorType, decoded.AlphaType), SKFilterQuality.High)
                : null;
            SKBitmap target = resized ?? decoded;

            uint rid = AddGrayResource(target, 1);
            uint stId = GetStyleId(new StyleSpec(
                false, 1f, 3, 1, 1, 3, 0f, 5, 0f, 3, 0f, 3, 0f, 3,
                HasWidth: true, Width: nw, WidthUnit: 2,
                HasHeight: true, Height: nh, HeightUnit: 2
            ));

            var tuple = (rid, stId);
            ImageCache[key] = tuple;
            return tuple;
        }

        public void PrependCoverChapter(SKBitmap coverSource, List<ParsedChapter> chapters)
        {
            string coverStyle = string.IsNullOrWhiteSpace(Options.CoverStyle) ? "smart" : Options.CoverStyle;
            using SKBitmap cov480x720 = PiccoFormatsService.ProcessEinkImage(coverSource, 480, 720, fit: "cover", style: coverStyle);
            uint inlineCoverResId = AddGrayResource(cov480x720, 1);
            chapters.Add(new ParsedChapter(
                "coverpage-wrapper",
                "Cover",
                "",
                new List<ParsedParagraph> { new(2, CoverBoxParaStyleId, 0, 0, 1) },
                new List<ParsedElement> { new(2, "", inlineCoverResId, CoverImgStyleId) },
                new List<(uint, uint)>(),
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            ));
        }

        public ParsedChapter CreateFallbackChapter(string title, string author)
            => new(
                "ch_body_fallback",
                title,
                "",
                new List<ParsedParagraph> { new(1, BodyParaStyleId, 1, 0, 1) },
                new List<ParsedElement> { new(1, $"{title} — {author}", 0, SpanNormalId) },
                new List<(uint, uint)> { (BodyBoxStyleId, 0) },
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            );

        public OpubConvertResult FinalizeOpub(
            string opubPath,
            long inputBytes,
            string md5Hex,
            string bookId,
            string isbn,
            string title,
            string author,
            string language,
            SKBitmap coverSource,
            List<ParsedChapter> chapters,
            List<TocItem> tocItems,
            Action<int, string>? progress)
        {
            string coverStyle = string.IsNullOrWhiteSpace(Options.CoverStyle) ? "smart" : Options.CoverStyle;
            using SKBitmap cov480x720 = PiccoFormatsService.ProcessEinkImage(coverSource, 480, 720, fit: "cover", style: coverStyle);
            uint covOrigin = AddGrayResource(cov480x720, 1);
            uint covMid = Add1BitResource(cov480x720, 256, 384, 2);
            uint covSmall = Add1BitResource(cov480x720, 176, 264, 3);
            uint covTiny = Add1BitResource(cov480x720, 128, 192, 4);

            using SKBitmap ext264x396 = PiccoFormatsService.ProcessEinkImage(coverSource, 264, 396, fit: "cover", style: coverStyle);
            uint extOrigin = AddGrayResource(ext264x396, 1);
            uint extMid = Add1BitResource(ext264x396, 256, 384, 2);
            uint extSmall = Add1BitResource(ext264x396, 176, 264, 3);
            uint extTiny = Add1BitResource(ext264x396, 128, 192, 4);

            var metaKv = new List<(string K, string V)>
            {
                ("bookId", bookId),
                ("md5sum", md5Hex),
                ("isbn", isbn),
                ("creator", author),
                ("title", title),
                ("language", language),
                ("cover-origin", covOrigin.ToString()),
                ("cover-middle", covMid.ToString()),
                ("cover-small", covSmall.ToString()),
                ("cover-tiny", covTiny.ToString()),
                ("external-cover-origin", extOrigin.ToString()),
                ("external-cover-middle", extMid.ToString()),
                ("external-cover-small", extSmall.ToString()),
                ("external-cover-tiny", extTiny.ToString()),
            };

            var weightedParas = new List<(uint Ch, uint Para, long Weight)>();
            for (int ci = 0; ci < chapters.Count; ci++)
            {
                ParsedChapter ch = chapters[ci];
                for (int pi = 0; pi < ch.Paragraphs.Count; pi++)
                {
                    ParsedParagraph p = ch.Paragraphs[pi];
                    long weight = 0;
                    for (int ei = 0; ei < p.ElemCount && p.FirstElemIdx + ei < ch.Elements.Count; ei++)
                    {
                        ParsedElement elem = ch.Elements[p.FirstElemIdx + ei];
                        if (elem.UnionType == 1) weight += elem.Text.Length;
                        else if (elem.UnionType == 2) weight += 450;
                    }
                    weightedParas.Add(((uint)ci, (uint)pi, Math.Max(16L, weight)));
                }
            }
            List<(uint Ch, uint Para)> progSlots = BuildWeightedProgressSlots(weightedParas);

            progress?.Invoke(88, "Serializing BFPE binary…");
            WriteOpubBinary(opubPath, chapters, tocItems, StyleList, Resources, metaKv, progSlots);

            int totalParas = chapters.Sum(c => c.Paragraphs.Count);
            int totalElems = chapters.Sum(c => c.Elements.Count);
            long outputBytes = new FileInfo(opubPath).Length;
            progress?.Invoke(100, "Conversion complete.");

            return new OpubConvertResult(
                opubPath,
                inputBytes,
                outputBytes,
                chapters.Count,
                totalParas,
                totalElems,
                Resources.Count,
                StyleList.Count,
                tocItems.Count,
                progSlots.Count,
                title,
                author,
                bookId
            );
        }
    }

    private static SKBitmap ResolveCoverSource(OpubConvertOptions options, byte[]? rawCoverBytes, string title, string author, out bool shouldDispose)
    {
        shouldDispose = false;
        if (options.CustomCover is not null) return options.CustomCover;
        if (rawCoverBytes is { Length: > 0 })
        {
            SKBitmap? bmp = SKBitmap.Decode(rawCoverBytes);
            if (bmp is not null)
            {
                shouldDispose = true;
                return bmp;
            }
        }
        shouldDispose = true;
        return GenerateFallbackCover(title, author);
    }

    public static List<(uint Ch, uint Para)> BuildWeightedProgressSlots(
        IReadOnlyList<(uint Ch, uint Para, long Weight)> weightedParas)
    {
        var slots = new List<(uint Ch, uint Para)>();
        int count = weightedParas.Count;
        if (count == 0) return slots;
        if (count == 1)
        {
            slots.Add((weightedParas[0].Ch, weightedParas[0].Para));
            return slots;
        }

        var cumEnd = new double[count];
        double total = 0.0;
        for (int i = 0; i < count; i++)
        {
            total += Math.Max(16.0, weightedParas[i].Weight);
            cumEnd[i] = total;
        }

        int targetSlots = Math.Min(999, count);
        for (int i = 0; i < targetSlots; i++)
        {
            double target = targetSlots == 1 ? 0.0 : i * total / (targetSlots - 1.0);
            int lo = 0, hi = count - 1;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (cumEnd[mid] < target) lo = mid + 1;
                else hi = mid;
            }
            var candidate = (weightedParas[lo].Ch, weightedParas[lo].Para);
            if (slots.Count == 0 || slots[^1] != candidate)
                slots.Add(candidate);
        }

        var last = (weightedParas[^1].Ch, weightedParas[^1].Para);
        if (slots[^1] != last)
        {
            if (slots.Count >= 999) slots[^1] = last;
            else slots.Add(last);
        }
        return slots;
    }

    public static (int OldSlots, int NewSlots) RebuildOpubProgressSlots(string opubPath)
    {
        if (!File.Exists(opubPath))
            throw new FileNotFoundException("OPUB file not found.", opubPath);

        byte[] data = File.ReadAllBytes(opubPath);
        if (!TryParseRootHeader(
            data,
            out _, out _,
            out _, out _,
            out int chapOff, out int chapLen,
            out _, out _,
            out _, out _,
            out int progOff, out int progLen,
            out _, out string rootErr))
        {
            throw new InvalidDataException(rootErr);
        }

        if (!TryReadVtable(data, out int rootOff, out int[] rf) || rf.Length < 12 || rf[11] == 0)
            throw new InvalidDataException("Invalid root FlatBuffer header.");

        int chapCount = chapLen / 8;
        int oldSlots = progLen / 8;
        var weighted = new List<(uint Ch, uint Para, long Weight)>();

        for (int ci = 0; ci < chapCount; ci++)
        {
            int off = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(chapOff + ci * 8, 4));
            int len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(chapOff + ci * 8 + 4, 4));
            ReadOnlySpan<byte> chBuf = data.AsSpan(off, len);
            if (!TryReadVtable(chBuf, out int cr, out int[] cf) || cf.Length < 10)
                throw new InvalidDataException($"Chapter[{ci}] invalid vtable.");

            int bodyOff = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[3], 4));
            int bodyLen = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[3] + 4, 4));
            int f4Rel = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[4], 4));
            int f7Rel = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[7], 4));
            int paraCount = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[8], 4));
            int elemCount = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[9], 4));

            ReadOnlySpan<byte> body = data.AsSpan(bodyOff, bodyLen);
            var elemWeights = new long[elemCount];
            for (int e = 0; e < elemCount; e++)
            {
                int eOff = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(f7Rel + e * 8, 4));
                int eLen = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(f7Rel + e * 8 + 4, 4));
                ReadOnlySpan<byte> el = body.Slice(eOff, eLen);
                if (!TryReadVtable(el, out int er, out int[] ef) || ef.Length < 2 || ef[0] == 0 || ef[1] == 0)
                    continue;
                byte ut = el[er + ef[0]];
                int innerOff = er + ef[1] + BinaryPrimitives.ReadInt32LittleEndian(el.Slice(er + ef[1], 4));
                if (!TryReadVtable(el, innerOff, out int[] inf)) continue;

                if (ut == 1 && inf.Length > 0 && inf[0] != 0)
                    elemWeights[e] = ReadFbString(el, innerOff + inf[0]).Length;
                else if (ut == 2)
                    elemWeights[e] = 450;
            }

            for (int p = 0; p < paraCount; p++)
            {
                int pOff = f4Rel + p * 20;
                uint firstEl = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(pOff + 12, 4));
                uint elCnt = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(pOff + 16, 4));
                long weight = 0;
                for (uint j = 0; j < elCnt && firstEl + j < (uint)elemCount; j++)
                    weight += elemWeights[firstEl + j];
                weighted.Add(((uint)ci, (uint)p, Math.Max(16L, weight)));
            }
        }

        List<(uint Ch, uint Para)> newSlots = BuildWeightedProgressSlots(weighted);
        byte[] newProgBytes = new byte[newSlots.Count * 8];
        for (int i = 0; i < newSlots.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(newProgBytes.AsSpan(i * 8, 4), newSlots[i].Ch);
            BinaryPrimitives.WriteUInt32LittleEndian(newProgBytes.AsSpan(i * 8 + 4, 4), newSlots[i].Para);
        }

        string tmp = opubPath + ".prog.tmp";
        try
        {
            if (newProgBytes.Length <= progLen)
            {
                byte[] patched = (byte[])data.Clone();
                newProgBytes.CopyTo(patched, progOff);
                if (newProgBytes.Length < progLen)
                    Array.Clear(patched, progOff + newProgBytes.Length, progLen - newProgBytes.Length);
                BinaryPrimitives.WriteInt32LittleEndian(patched.AsSpan(rootOff + rf[11] + 4, 4), newProgBytes.Length);
                File.WriteAllBytes(tmp, patched);
            }
            else
            {
                using var ms = new MemoryStream(data.Length + newProgBytes.Length + 16);
                ms.Write(data, 0, data.Length);
                Align8(ms);
                int newProgOff = (int)ms.Position;
                ms.Write(newProgBytes, 0, newProgBytes.Length);
                int newTotalSize = (int)ms.Length;

                byte[] patched = ms.ToArray();
                BinaryPrimitives.WriteInt32LittleEndian(patched.AsSpan(rootOff + rf[11], 4), newProgOff);
                BinaryPrimitives.WriteInt32LittleEndian(patched.AsSpan(rootOff + rf[11] + 4, 4), newProgBytes.Length);
                if (rf[2] != 0)
                    BinaryPrimitives.WriteInt32LittleEndian(patched.AsSpan(rootOff + rf[2], 4), newTotalSize);
                File.WriteAllBytes(tmp, patched);
            }

            OpubValidationReport report = ValidateOpub(tmp);
            if (!report.Valid)
                throw new InvalidDataException($"Re-indexed OPUB failed validation: {report.Summary}");

            File.Move(tmp, opubPath, overwrite: true);
            return (oldSlots, newSlots.Count);
        }
        catch
        {
            if (File.Exists(tmp)) File.Delete(tmp);
            throw;
        }
    }

    public static OpubConvertResult ConvertEpubToOpub(
        string epubPath,
        string opubPath,
        OpubConvertOptions? options = null,
        Action<int, string>? progress = null)
    {
        options ??= new OpubConvertOptions();
        progress?.Invoke(5, "Reading EPUB package…");

        long inputBytes = new FileInfo(epubPath).Length;
        string md5Hex;
        using (FileStream fs = File.OpenRead(epubPath))
            md5Hex = Convert.ToHexString(MD5.HashData(fs)).ToLowerInvariant();

        EpubMetaResult epubMeta = PiccoFormatsService.ReadEpubMeta(epubPath);
        string title = !string.IsNullOrWhiteSpace(options.TitleOverride) ? options.TitleOverride!.Trim() : epubMeta.Title;
        string author = !string.IsNullOrWhiteSpace(options.AuthorOverride) ? options.AuthorOverride!.Trim() : epubMeta.Author;
        string bookId = NormalizeBookId(epubMeta.Uid, title, author);

        using ZipArchive zip = ZipFile.OpenRead(epubPath);
        string opfPath = epubMeta.OpfPath;
        int opfSlash = opfPath.LastIndexOf('/');
        string opfDir = opfSlash >= 0 ? opfPath[..opfSlash] : "";

        XDocument opf;
        using (Stream s = zip.GetEntry(opfPath)!.Open())
            opf = XDocument.Load(s);

        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        XNamespace opfNs = "http://www.idpf.org/2007/opf";

        string language = (opf.Descendants(dc + "language").FirstOrDefault()?.Value ?? "en").Trim();
        if (string.IsNullOrWhiteSpace(language)) language = "en";
        string isbn = ExtractIsbn(opf, dc, bookId);

        var manifestById = new Dictionary<string, (string Href, string MediaType, string Props)>(StringComparer.Ordinal);
        foreach (XElement it in opf.Descendants(opfNs + "item"))
        {
            string? id = it.Attribute("id")?.Value;
            string? href = it.Attribute("href")?.Value;
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(href)) continue;
            manifestById[id] = (href, it.Attribute("media-type")?.Value ?? "", it.Attribute("properties")?.Value ?? "");
        }

        var tocHrefBlacklist = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (options.StripToc)
        {
            foreach (var kv in manifestById)
            {
                string hl = kv.Value.Href.ToLowerInvariant();
                bool isNav = kv.Value.Props.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("nav");
                if (!isNav && (hl.Contains("toc") || hl.Contains("contents")) && (hl.EndsWith(".xhtml") || hl.EndsWith(".html")))
                    tocHrefBlacklist.Add(PosixJoin(opfDir, Uri.UnescapeDataString(kv.Value.Href)));
            }
            foreach (XElement gref in opf.Descendants(opfNs + "reference"))
            {
                if (gref.Attribute("type")?.Value == "toc")
                {
                    string? ghref = gref.Attribute("href")?.Value;
                    if (!string.IsNullOrEmpty(ghref))
                        tocHrefBlacklist.Add(PosixJoin(opfDir, Uri.UnescapeDataString(ghref.Split('#')[0])));
                }
            }
        }

        var ctx = new OpubCompilerContext(options);

        (uint ResId, uint StyleId)? RegisterZipImage(string docDir, string rawSrc)
        {
            string imgZipPath = PosixJoin(docDir, Uri.UnescapeDataString(rawSrc.Split('#')[0]));
            if (ctx.ImageCache.TryGetValue(imgZipPath, out var cached)) return cached;
            ZipArchiveEntry? entry = zip.GetEntry(imgZipPath);
            if (entry is null) return null;
            using Stream es = entry.Open();
            using var ms = new MemoryStream();
            es.CopyTo(ms);
            return ctx.TryRegisterInlineImageFromBytes(imgZipPath, ms.ToArray());
        }

        var chapters = new List<ParsedChapter>();
        var spineItems = new List<(string Id, string ZipPath)>();
        foreach (XElement itemRef in opf.Descendants(opfNs + "itemref"))
        {
            string? idref = itemRef.Attribute("idref")?.Value;
            if (idref is null || !manifestById.TryGetValue(idref, out var item)) continue;
            string zipPath = PosixJoin(opfDir, Uri.UnescapeDataString(item.Href));
            if (tocHrefBlacklist.Contains(zipPath)) continue;
            spineItems.Add((idref, zipPath));
        }

        progress?.Invoke(18, "Encoding cover images…");
        SKBitmap coverSource = ResolveCoverSource(options, epubMeta.CoverBytes, title, author, out bool disposeCoverSource);

        try
        {
            ctx.PrependCoverChapter(coverSource, chapters);

            int totalSpine = Math.Max(1, spineItems.Count);
            for (int si = 0; si < spineItems.Count; si++)
            {
                (string itemId, string zipPath) = spineItems[si];
                progress?.Invoke(25 + (si * 48) / totalSpine, $"Parsing chapter {si + 1}/{totalSpine}…");

                ZipArchiveEntry? entry = zip.GetEntry(zipPath);
                if (entry is null) continue;

                if (si == 0 && (itemId.Contains("cover", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(zipPath).Contains("cover", StringComparison.OrdinalIgnoreCase)))
                {
                    if (IsPureCoverHtml(entry)) continue;
                }

                string rawHtml;
                using (Stream s = entry.Open())
                using (var sr = new StreamReader(s, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                    rawHtml = sr.ReadToEnd();

                int slash = zipPath.LastIndexOf('/');
                string docDir = slash >= 0 ? zipPath[..slash] : "";

                ParsedChapter parsed = ParseHtmlChapter(
                    itemId,
                    zipPath,
                    docDir,
                    rawHtml,
                    ctx,
                    imgSrc => RegisterZipImage(docDir, imgSrc)
                );

                if (parsed.Paragraphs.Count > 0)
                    chapters.Add(parsed);
            }

            if (chapters.Count <= 1)
                chapters.Add(ctx.CreateFallbackChapter(title, author));

            progress?.Invoke(78, "Building Table of Contents & FlatBuffers…");
            List<TocItem> tocItems = BuildToc(zip, opf, opfNs, opfDir, manifestById, chapters, title);
            return ctx.FinalizeOpub(opubPath, inputBytes, md5Hex, bookId, isbn, title, author, language, coverSource, chapters, tocItems, progress);
        }
        finally
        {
            if (disposeCoverSource) coverSource.Dispose();
        }
    }

    // --- Progress Mapping & OPUB -> EPUB Conversion ---

    public static (uint ChapterIdx, uint ParaIdx) MapProgressPercentToOpubPosition(string opubPath, double progressPercent)
    {
        if (!File.Exists(opubPath)) return (0u, 0u);
        byte[] data = File.ReadAllBytes(opubPath);
        if (!TryParseRootHeader(data, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _, out int progOff, out int progLen, out _, out _))
            return (0u, 0u);
        if (progOff <= 0 || progLen < 8 || progOff + progLen > data.Length)
            return (0u, 0u);

        int count = progLen / 8;
        double clamped = Math.Clamp(progressPercent, 0.0, 100.0);
        int slotIdx = count <= 1
            ? 0
            : Math.Clamp((int)Math.Round(clamped / 100.0 * (count - 1)), 0, count - 1);

        uint ch = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(progOff + slotIdx * 8, 4));
        uint para = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(progOff + slotIdx * 8 + 4, 4));
        return (ch, para);
    }

    public static OpubConvertResult ConvertOpubToEpub(
        string opubPath,
        string epubPath,
        Action<int, string>? progress = null)
    {
        progress?.Invoke(5, "Reading .opub (BFPE) package…");
        long inputBytes = new FileInfo(opubPath).Length;
        byte[] data = File.ReadAllBytes(opubPath);
        if (!TryParseRootHeader(
            data,
            out int metaOff, out int metaLen,
            out int tocOff, out int tocLen,
            out int chapOff, out int chapLen,
            out int styleOff, out int styleLen,
            out int resOff, out int resLen,
            out int progOff, out int progLen,
            out _, out string rootErr))
        {
            throw new InvalidDataException($"Invalid .opub header: {rootErr}");
        }

        Dictionary<string, string> meta = ParseMetadataKv(data.AsSpan(metaOff, metaLen));
        string title = meta.GetValueOrDefault("title", Path.GetFileNameWithoutExtension(opubPath));
        if (string.IsNullOrWhiteSpace(title)) title = Path.GetFileNameWithoutExtension(opubPath);
        string author = meta.GetValueOrDefault("creator", "Unknown");
        if (string.IsNullOrWhiteSpace(author)) author = "Unknown";
        string lang = meta.GetValueOrDefault("language", "en");
        if (string.IsNullOrWhiteSpace(lang)) lang = "en";
        string bookId = meta.GetValueOrDefault("bookId", $"urn:uuid:{Guid.NewGuid():D}");

        int styleCount = styleLen / 8;
        int resCount = resLen / 8;
        int chapCount = chapLen / 8;
        int tocCount = tocLen / 8;
        int progCount = progLen / 8;

        // Decode 1-based styles: (bold, italic, align)
        var styleProps = new (bool Bold, bool Italic, byte Align)[styleCount + 1];
        for (int si = 0; si < styleCount; si++)
        {
            int sOff = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(styleOff + si * 8, 4));
            int sLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(styleOff + si * 8 + 4, 4));
            if (!CheckRange(sOff, sLen, data.Length)) continue;
            ReadOnlySpan<byte> sbuf = data.AsSpan(sOff, sLen);
            if (!TryReadVtable(sbuf, out int sr, out int[] sf)) continue;
            bool bold = sf.Length > 7 && sf[7] != 0 && sbuf[sr + sf[7]] >= 2;
            bool italic = sf.Length > 9 && sf[9] != 0 && sbuf[sr + sf[9]] == 2;
            byte align = sf.Length > 19 && sf[19] != 0 ? sbuf[sr + sf[19]] : (byte)1;
            styleProps[si + 1] = (bold, italic, align);
        }

        SKBitmap? DecodeResourceBitmap(uint resId)
        {
            if (resId >= (uint)resCount) return null;
            int rOff = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(resOff + (int)resId * 8, 4));
            int rLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(resOff + (int)resId * 8 + 4, 4));
            if (!CheckRange(rOff, rLen, data.Length) || rLen < 72) return null;
            byte bpp = data[rOff + 0x26];
            int w = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(rOff + 0x2C, 4));
            int h = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(rOff + 0x30, 4));
            int dlen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(rOff + 0x44, 4));
            if (w <= 0 || h <= 0 || rOff + 72 + dlen > data.Length) return null;

            ReadOnlySpan<byte> px = data.AsSpan(rOff + 72, dlen);
            byte[] gray;
            if (bpp == 4 && dlen == w * h)
            {
                gray = px.ToArray();
            }
            else if (dlen % h == 0)
            {
                int stride = dlen / h;
                gray = new byte[w * h];
                for (int y = 0; y < h; y++)
                {
                    int srcRow = y * stride;
                    int dstRow = y * w;
                    for (int x = 0; x < w; x++)
                        gray[dstRow + x] = (px[srcRow + (x >> 3)] & (0x80 >> (x & 7))) != 0 ? (byte)255 : (byte)0;
                }
            }
            else
            {
                return null;
            }

            var bmp = new SKBitmap(w, h, SKColorType.Gray8, SKAlphaType.Opaque);
            IntPtr ptr = bmp.GetPixels();
            int rb = bmp.RowBytes;
            for (int y = 0; y < h; y++)
                System.Runtime.InteropServices.Marshal.Copy(gray, y * w, ptr + y * rb, w);
            return bmp;
        }

        var zipEntries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        zipEntries["mimetype"] = Encoding.ASCII.GetBytes("application/epub+zip");
        zipEntries["META-INF/container.xml"] = Encoding.UTF8.GetBytes(
            """
            <?xml version="1.0" encoding="utf-8"?>
            <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
              <rootfiles>
                <rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/>
              </rootfiles>
            </container>
            """
        );
        zipEntries["OEBPS/style.css"] = Encoding.UTF8.GetBytes(
            """
            body { font-family: serif; line-height: 1.45; margin: 4%; }
            h1, h2, h3 { text-align: center; margin: 0.7em 0 0.4em; line-height: 1.25; }
            p { margin: 0.3em 0; text-align: left; }
            p.c { text-align: center; }
            p.r { text-align: right; }
            img { max-width: 100%; height: auto; display: block; margin: 0.5em auto; }
            """
        );

        // Extract cover image
        progress?.Invoke(20, "Extracting cover art…");
        bool hasCover = false;
        using (SKBitmap? covBmp = PiccoFormatsService.ReadOpubCover(opubPath))
        {
            if (covBmp is not null)
            {
                zipEntries["OEBPS/images/cover.jpg"] = PiccoFormatsService.ToJpegBytes(covBmp, 90);
                zipEntries["OEBPS/cover.xhtml"] = Encoding.UTF8.GetBytes(
                    $"""
                    <?xml version="1.0" encoding="utf-8"?>
                    <!DOCTYPE html>
                    <html xmlns="http://www.w3.org/1999/xhtml" xml:lang="{WebUtility.HtmlEncode(lang)}">
                    <head><title>Cover</title><link rel="stylesheet" type="text/css" href="style.css"/></head>
                    <body style="margin:0;padding:0;text-align:center;"><img src="images/cover.jpg" alt="Cover"/></body>
                    </html>
                    """
                );
                hasCover = true;
            }
        }

        // Read TOC labels indexed by chapter
        var chapTocTitle = new Dictionary<int, string>();
        for (int ti = 1; ti < tocCount; ti++)
        {
            int tOff = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(tocOff + ti * 8, 4));
            int tLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(tocOff + ti * 8 + 4, 4));
            if (!CheckRange(tOff, tLen, data.Length)) continue;
            ReadOnlySpan<byte> tbuf = data.AsSpan(tOff, tLen);
            if (!TryReadVtable(tbuf, out int tr, out int[] tf)) continue;
            string tLabel = tf.Length > 0 && tf[0] != 0 ? ReadFbString(tbuf, tr + tf[0]) : "";
            int cRef = tf.Length > 3 && tf[3] != 0 ? BinaryPrimitives.ReadUInt16LittleEndian(tbuf.Slice(tr + tf[3], 2)) : -1;
            if (cRef >= 0 && !string.IsNullOrWhiteSpace(tLabel) && !chapTocTitle.ContainsKey(cRef))
                chapTocTitle[cRef] = tLabel;
        }

        var inlineImages = new Dictionary<uint, string>();
        var epubChapters = new List<(string Id, string Href, string Title)>();
        int totalParas = 0, totalElems = 0;

        for (int ci = 0; ci < chapCount; ci++)
        {
            progress?.Invoke(28 + (ci * 56) / Math.Max(1, chapCount), $"Converting chapter {ci + 1}/{chapCount}…");
            int cOff = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(chapOff + ci * 8, 4));
            int cLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(chapOff + ci * 8 + 4, 4));
            if (!CheckRange(cOff, cLen, data.Length)) continue;
            ReadOnlySpan<byte> chBuf = data.AsSpan(cOff, cLen);
            if (!TryReadVtable(chBuf, out int cr, out int[] cf) || cf.Length < 10) continue;

            string chId = cf[0] != 0 ? ReadFbString(chBuf, cr + cf[0]) : $"ch_{ci}";
            string chTitle = cf[1] != 0 ? ReadFbString(chBuf, cr + cf[1]) : "";
            if (string.IsNullOrWhiteSpace(chTitle) && chapTocTitle.TryGetValue(ci, out string? mappedTitle))
                chTitle = mappedTitle;
            if (string.IsNullOrWhiteSpace(chTitle)) chTitle = $"Chapter {ci + 1}";

            int bodyOff = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[3], 4));
            int bodyLen = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[3] + 4, 4));
            int f4Rel = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[4], 4));
            int f7Rel = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[7], 4));
            int paraCount = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[8], 4));
            int elemCount = BinaryPrimitives.ReadInt32LittleEndian(chBuf.Slice(cr + cf[9], 4));
            if (!CheckRange(bodyOff, bodyLen, data.Length)) continue;
            ReadOnlySpan<byte> body = data.AsSpan(bodyOff, bodyLen);

            // Skip synthetic coverpage-wrapper if we already generated OEBPS/cover.xhtml
            if (ci == 0 && hasCover && chId.Equals("coverpage-wrapper", StringComparison.OrdinalIgnoreCase) && paraCount <= 1 && elemCount <= 1)
                continue;

            var sb = new StringBuilder(2048);
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
            sb.AppendLine("<!DOCTYPE html>");
            sb.AppendLine($"<html xmlns=\"http://www.w3.org/1999/xhtml\" xml:lang=\"{WebUtility.HtmlEncode(lang)}\">");
            sb.AppendLine($"<head><title>{WebUtility.HtmlEncode(chTitle)}</title><link rel=\"stylesheet\" type=\"text/css\" href=\"style.css\"/></head>");
            sb.AppendLine("<body>");

            totalParas += paraCount;
            totalElems += elemCount;

            for (int p = 0; p < paraCount; p++)
            {
                int pOff = f4Rel + p * 20;
                uint pType = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(pOff, 4));
                uint pStyle = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(pOff + 4, 4));
                uint firstEl = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(pOff + 12, 4));
                uint elCnt = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(pOff + 16, 4));

                if (pType == 11)
                {
                    sb.AppendLine("<hr/>");
                    continue;
                }
                if (elCnt == 0) continue;

                byte align = pStyle < styleProps.Length ? styleProps[pStyle].Align : (byte)1;
                string tag = pType switch { 2 => "h1", 3 => "h2", _ => "p" };
                string cls = (tag == "p" && align == 3) ? " class=\"c\"" : (tag == "p" && align == 2) ? " class=\"r\"" : "";
                sb.Append($"<{tag}{cls}>");

                for (uint ei = 0; ei < elCnt; ei++)
                {
                    int idx = (int)(firstEl + ei);
                    if (idx >= elemCount) break;
                    int eOff = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(f7Rel + idx * 8, 4));
                    int eLen = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(f7Rel + idx * 8 + 4, 4));
                    if (!CheckRange(eOff, eLen, bodyLen)) continue;
                    ReadOnlySpan<byte> el = body.Slice(eOff, eLen);
                    if (!TryReadVtable(el, out int er, out int[] ef) || ef.Length < 2 || ef[0] == 0 || ef[1] == 0) continue;

                    byte ut = el[er + ef[0]];
                    int innerOff = er + ef[1] + BinaryPrimitives.ReadInt32LittleEndian(el.Slice(er + ef[1], 4));
                    if (!TryReadVtable(el, innerOff, out int[] inf)) continue;

                    if (ut == 1 && inf.Length >= 2)
                    {
                        string txt = inf[0] != 0 ? ReadFbString(el, innerOff + inf[0]) : "";
                        uint st = inf[1] != 0 ? BinaryPrimitives.ReadUInt32LittleEndian(el.Slice(innerOff + inf[1], 4)) : 0;
                        var sp = st < styleProps.Length ? styleProps[st] : (false, false, (byte)1);
                        string esc = WebUtility.HtmlEncode(txt);
                        if (sp.Item1 && sp.Item2) sb.Append($"<strong><em>{esc}</em></strong>");
                        else if (sp.Item1) sb.Append($"<strong>{esc}</strong>");
                        else if (sp.Item2) sb.Append($"<em>{esc}</em>");
                        else sb.Append(esc);
                    }
                    else if (ut == 2 && inf.Length >= 1)
                    {
                        uint rid = BinaryPrimitives.ReadUInt32LittleEndian(el.Slice(innerOff + inf[0], 4));
                        if (!inlineImages.TryGetValue(rid, out string? imgHref))
                        {
                            using SKBitmap? rBmp = DecodeResourceBitmap(rid);
                            if (rBmp is not null)
                            {
                                imgHref = $"images/res_{rid}.png";
                                zipEntries[$"OEBPS/{imgHref}"] = PiccoFormatsService.ToPngBytes(rBmp);
                                inlineImages[rid] = imgHref;
                            }
                        }
                        if (!string.IsNullOrEmpty(imgHref))
                            sb.Append($"<img src=\"{imgHref}\" alt=\"\"/>");
                    }
                    else if (ut == 3)
                    {
                        sb.Append("<br/>");
                    }
                }
                sb.AppendLine($"</{tag}>");
            }

            sb.AppendLine("</body></html>");
            string fileName = $"ch_{ci:D3}.xhtml";
            zipEntries[$"OEBPS/{fileName}"] = Encoding.UTF8.GetBytes(sb.ToString());
            epubChapters.Add(($"ch_{ci:D3}", fileName, chTitle));
        }

        if (epubChapters.Count == 0)
        {
            zipEntries["OEBPS/ch_000.xhtml"] = Encoding.UTF8.GetBytes(
                $"<?xml version=\"1.0\" encoding=\"utf-8\"?><html xmlns=\"http://www.w3.org/1999/xhtml\"><head><title>{WebUtility.HtmlEncode(title)}</title></head><body><p>{WebUtility.HtmlEncode(title)}</p></body></html>"
            );
            epubChapters.Add(("ch_000", "ch_000.xhtml", title));
        }

        // Build toc.ncx & nav.xhtml & content.opf
        progress?.Invoke(90, "Writing EPUB archive…");
        var ncxNav = new StringBuilder();
        var navLi = new StringBuilder();
        var manifestXml = new StringBuilder();
        var spineXml = new StringBuilder();

        manifestXml.AppendLine("    <item id=\"ncx\" href=\"toc.ncx\" media-type=\"application/x-dtbncx+xml\"/>");
        manifestXml.AppendLine("    <item id=\"nav\" href=\"nav.xhtml\" media-type=\"application/xhtml+xml\" properties=\"nav\"/>");
        manifestXml.AppendLine("    <item id=\"css\" href=\"style.css\" media-type=\"text/css\"/>");
        if (hasCover)
        {
            manifestXml.AppendLine("    <item id=\"cover-image\" href=\"images/cover.jpg\" media-type=\"image/jpeg\" properties=\"cover-image\"/>");
            manifestXml.AppendLine("    <item id=\"cover\" href=\"cover.xhtml\" media-type=\"application/xhtml+xml\"/>");
            spineXml.AppendLine("    <itemref idref=\"cover\"/>");
        }
        foreach (var img in inlineImages.OrderBy(kv => kv.Key))
        {
            manifestXml.AppendLine($"    <item id=\"img_{img.Key}\" href=\"{img.Value}\" media-type=\"image/png\"/>");
        }

        int playOrder = 1;
        foreach ((string id, string href, string cTitle) in epubChapters)
        {
            manifestXml.AppendLine($"    <item id=\"{id}\" href=\"{href}\" media-type=\"application/xhtml+xml\"/>");
            spineXml.AppendLine($"    <itemref idref=\"{id}\"/>");
            string escTitle = WebUtility.HtmlEncode(cTitle);
            ncxNav.AppendLine($"    <navPoint id=\"np_{playOrder}\" playOrder=\"{playOrder}\"><navLabel><text>{escTitle}</text></navLabel><content src=\"{href}\"/></navPoint>");
            navLi.AppendLine($"      <li><a href=\"{href}\">{escTitle}</a></li>");
            playOrder++;
        }

        zipEntries["OEBPS/toc.ncx"] = Encoding.UTF8.GetBytes(
            $"""
            <?xml version="1.0" encoding="utf-8"?>
            <ncx xmlns="http://www.daisy.org/z3986/2005/ncx/" version="2005-1">
              <head><meta name="dtb:uid" content="{WebUtility.HtmlEncode(bookId)}"/></head>
              <docTitle><text>{WebUtility.HtmlEncode(title)}</text></docTitle>
              <navMap>
            {ncxNav}  </navMap>
            </ncx>
            """
        );
        zipEntries["OEBPS/nav.xhtml"] = Encoding.UTF8.GetBytes(
            $"""
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE html>
            <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops" xml:lang="{WebUtility.HtmlEncode(lang)}">
            <head><title>Contents</title><link rel="stylesheet" type="text/css" href="style.css"/></head>
            <body><nav epub:type="toc"><h1>Contents</h1><ol>
            {navLi}  </ol></nav></body></html>
            """
        );

        string coverMetaTag = hasCover ? "\n    <meta name=\"cover\" content=\"cover-image\"/>" : "";
        zipEntries["OEBPS/content.opf"] = Encoding.UTF8.GetBytes(
            $"""
            <?xml version="1.0" encoding="utf-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="bookid">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:identifier id="bookid">{WebUtility.HtmlEncode(bookId)}</dc:identifier>
                <dc:title>{WebUtility.HtmlEncode(title)}</dc:title>
                <dc:creator>{WebUtility.HtmlEncode(author)}</dc:creator>
                <dc:language>{WebUtility.HtmlEncode(lang)}</dc:language>{coverMetaTag}
              </metadata>
              <manifest>
            {manifestXml}  </manifest>
              <spine toc="ncx">
            {spineXml}  </spine>
            </package>
            """
        );

        string outDir = Path.GetDirectoryName(Path.GetFullPath(epubPath)) ?? ".";
        Directory.CreateDirectory(outDir);
        string tmp = Path.Combine(outDir, $".tmp_{Guid.NewGuid():N}.epub");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                ZipArchiveEntry me = zip.CreateEntry("mimetype", CompressionLevel.NoCompression);
                using (Stream ms = me.Open()) ms.Write(zipEntries["mimetype"]);
                foreach ((string name, byte[] bytes) in zipEntries)
                {
                    if (name == "mimetype") continue;
                    ZipArchiveEntry e = zip.CreateEntry(name, CompressionLevel.Optimal);
                    using Stream es = e.Open();
                    es.Write(bytes);
                }
            }
            File.Move(tmp, epubPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tmp)) File.Delete(tmp);
            throw;
        }

        progress?.Invoke(100, "EPUB export complete.");
        return new OpubConvertResult(
            epubPath,
            inputBytes,
            new FileInfo(epubPath).Length,
            epubChapters.Count,
            totalParas,
            totalElems,
            inlineImages.Count + (hasCover ? 1 : 0),
            styleCount,
            tocCount,
            progCount,
            title,
            author,
            bookId
        );
    }

    // --- Binary Serialization ---

    private static void WriteOpubBinary(
        string opubPath,
        List<ParsedChapter> chapters,
        List<TocItem> tocItems,
        List<StyleSpec> styles,
        List<ResourceBlob> resources,
        List<(string K, string V)> metaKv,
        List<(uint Ch, uint Para)> progSlots)
    {
        string outDir = Path.GetDirectoryName(Path.GetFullPath(opubPath)) ?? ".";
        Directory.CreateDirectory(outDir);
        string tmp = Path.Combine(outDir, $".tmp_{Guid.NewGuid():N}.opub");

        try
        {
            using (var ms = new MemoryStream(1024 * 1024))
            {
                // 1. Reserve 256-byte root header
                ms.Write(new byte[0x100]);

                // 2. Chapters (body + header)
                var chapEntries = new List<(int Off, int Len)>(chapters.Count);
                foreach (ParsedChapter ch in chapters)
                {
                    Align8(ms);
                    int bodyOff = (int)ms.Position;
                    byte[] bodyBytes = BuildChapterBody(ch, out int f4Rel, out int f4Len, out int f5Rel, out int f5Len, out int f6Rel, out int f7Rel, out int f7Len);
                    ms.Write(bodyBytes);

                    Align8(ms);
                    int hdrOff = (int)ms.Position;
                    byte[] hdrBytes = BuildChapterHeader(
                        ch.Id, ch.Title,
                        bodyOff, bodyBytes.Length,
                        f4Rel, f4Len,
                        f5Rel, f5Len,
                        f6Rel,
                        f7Rel, f7Len,
                        ch.Paragraphs.Count,
                        ch.Elements.Count,
                        ch.Boxes.Count
                    );
                    ms.Write(hdrBytes);
                    chapEntries.Add((hdrOff, hdrBytes.Length));
                }

                // 3. TOC entries + TOC table
                var tocEntries = new List<(int Off, int Len)>(tocItems.Count);
                for (int i = 0; i < tocItems.Count; i++)
                {
                    Align8(ms);
                    int off = (int)ms.Position;
                    byte[] tBytes = BuildTocEntry(tocItems[i], isRoot: i == 0);
                    ms.Write(tBytes);
                    tocEntries.Add((off, tBytes.Length));
                }
                Align8(ms);
                int tocTblOff = (int)ms.Position;
                WritePairTable(ms, tocEntries);
                int tocTblLen = tocEntries.Count * 8;

                // 4. Styles + Style table
                var styleEntries = new List<(int Off, int Len)>(styles.Count);
                foreach (StyleSpec s in styles)
                {
                    Align8(ms);
                    int off = (int)ms.Position;
                    byte[] sBytes = BuildStyleFlatBuffer(s);
                    ms.Write(sBytes);
                    styleEntries.Add((off, sBytes.Length));
                }
                Align8(ms);
                int styleTblOff = (int)ms.Position;
                WritePairTable(ms, styleEntries);
                int styleTblLen = styleEntries.Count * 8;

                // 5. Resources (each preceded by 16-byte "img_NNNN" prefix) + Resource table
                var resEntries = new List<(int Off, int Len)>(resources.Count);
                for (int i = 0; i < resources.Count; i++)
                {
                    Align8(ms);
                    var prefix = new byte[16];
                    BinaryPrimitives.WriteUInt32LittleEndian(prefix, 8);
                    Encoding.ASCII.GetBytes($"img_{i + 1:D4}").CopyTo(prefix, 4);
                    ms.Write(prefix);

                    int rOff = (int)ms.Position;
                    byte[] hdr72 = BuildResourceHeader(resources[i]);
                    ms.Write(hdr72);
                    ms.Write(resources[i].Pixels);
                    resEntries.Add((rOff, hdr72.Length + resources[i].Pixels.Length));
                }
                Align8(ms);
                int resTblOff = (int)ms.Position;
                WritePairTable(ms, resEntries);
                int resTblLen = resEntries.Count * 8;

                // 6. Metadata
                Align8(ms);
                int metaOff = (int)ms.Position;
                byte[] metaBytes = BuildMetadataFlatBuffer(metaKv);
                ms.Write(metaBytes);
                int metaLen = metaBytes.Length;

                // 7. Progress Table
                Align8(ms);
                int progTblOff = (int)ms.Position;
                var pairBuf = new byte[8];
                foreach ((uint c, uint p) in progSlots)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(pairBuf.AsSpan(0, 4), c);
                    BinaryPrimitives.WriteUInt32LittleEndian(pairBuf.AsSpan(4, 4), p);
                    ms.Write(pairBuf);
                }
                int progTblLen = progSlots.Count * 8;

                // 8. Chapter Table
                Align8(ms);
                int chapTblOff = (int)ms.Position;
                WritePairTable(ms, chapEntries);
                int chapTblLen = chapEntries.Count * 8;

                int totalSize = (int)ms.Length;

                // 9. Patch Root Header at offset 0
                byte[] rootHdr = BuildRootHeader(
                    metaOff, metaLen,
                    tocTblOff, tocTblLen,
                    chapTblOff, chapTblLen,
                    styleTblOff, styleTblLen,
                    resTblOff, resTblLen,
                    progTblOff, progTblLen,
                    totalSize
                );
                ms.Position = 0;
                ms.Write(rootHdr);

                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    ms.Position = 0;
                    ms.CopyTo(fs);
                }
            }

            File.Move(tmp, opubPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tmp)) File.Delete(tmp);
            throw;
        }
    }

    private static void Align8(MemoryStream ms)
    {
        int rem = (int)(ms.Position & 7);
        if (rem != 0)
        {
            ms.Write(new byte[8 - rem]);
        }
    }

    private static void Align4(MemoryStream ms)
    {
        int rem = (int)(ms.Position & 3);
        if (rem != 0)
        {
            ms.Write(new byte[4 - rem]);
        }
    }

    private static void WritePairTable(MemoryStream ms, List<(int A, int B)> pairs)
    {
        var buf = new byte[8];
        foreach ((int a, int b) in pairs)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), a);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), b);
            ms.Write(buf);
        }
    }

    private static byte[] BuildRootHeader(
        int metaOff, int metaLen,
        int tocOff, int tocLen,
        int chapOff, int chapLen,
        int styleOff, int styleLen,
        int resOff, int resLen,
        int progOff, int progLen,
        int totalSize)
    {
        var h = new byte[0x100];
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(0x00, 4), 0x24); // root table offset

        // VTable at 0x08 (vtSize=28, objSize=0x44, 12 fields)
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(0x08, 2), 0x1C);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(0x0A, 2), 0x44);
        ushort[] vfields = { 0x08, 0x06, 0x3C, 0x05, 0x0C, 0x14, 0x1C, 0x24, 0x2C, 0x00, 0x00, 0x34 };
        for (int i = 0; i < vfields.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(0x0C + i * 2, 2), vfields[i]);

        // Root table at 0x24
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x24, 4), 0x1C); // soffset -> 0x08
        h[0x29] = 0x01; // f[3]
        h[0x2A] = 0x00; // f[1] lo
        h[0x2B] = 0x03; // f[1] hi (version)
        Encoding.ASCII.GetBytes("BFPE").CopyTo(h, 0x2C); // f[0]

        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x30, 4), metaOff);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x34, 4), metaLen);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x38, 4), tocOff);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x3C, 4), tocLen);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x40, 4), chapOff);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x44, 4), chapLen);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x48, 4), styleOff);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x4C, 4), styleLen);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x50, 4), resOff);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x54, 4), resLen);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x58, 4), progOff);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x5C, 4), progLen);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(0x60, 4), totalSize);
        return h;
    }

    private static byte[] BuildElementFlatBuffer(ParsedElement el)
    {
        using var ms = new MemoryStream(128);
        if (el.UnionType == 1)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(el.Text);
            // Matches Dracula Ch1 el[0] layout byte-for-byte
            WriteU32(ms, 0x0C); // root
            WriteU16(ms, 8); WriteU16(ms, 12); WriteU16(ms, 7); WriteU16(ms, 8); // outer vtable @ 0x04
            WriteU32(ms, 8); // soffset -> 0x04
            ms.Write(new byte[] { 0, 0, 0, 1 }); // f0=1
            WriteU32(ms, 0x0C); // f1 -> 0x20
            WriteU16(ms, 8); WriteU16(ms, 12); WriteU16(ms, 4); WriteU16(ms, 8); // inner vtable @ 0x18
            WriteU32(ms, 8); // inner soffset -> 0x18
            WriteU32(ms, 8); // inner f0 (text string) -> 0x2C
            WriteU32(ms, el.StyleId); // inner f1 (styleId)
            WriteU32(ms, (uint)utf8.Length);
            ms.Write(utf8);
            ms.WriteByte(0);
            Align4(ms);
        }
        else if (el.UnionType == 2)
        {
            // Matches Dracula Ch0 el[0] (44 B)
            WriteU32(ms, 0x0C);
            WriteU16(ms, 8); WriteU16(ms, 12); WriteU16(ms, 7); WriteU16(ms, 8);
            WriteU32(ms, 8);
            ms.Write(new byte[] { 0, 0, 0, 2 });
            WriteU32(ms, 0x0C);
            WriteU16(ms, 8); WriteU16(ms, 12); WriteU16(ms, 4); WriteU16(ms, 8);
            WriteU32(ms, 8);
            WriteU32(ms, el.ResourceId);
            WriteU32(ms, el.StyleId);
        }
        else
        {
            // LineBreak (ut=3), matches Dracula Ch1 el[2] (40 B)
            WriteU32(ms, 0x0C);
            WriteU16(ms, 8); WriteU16(ms, 14); WriteU16(ms, 7); WriteU16(ms, 8);
            WriteU32(ms, 8);
            ms.Write(new byte[] { 0, 0, 0, 3 });
            WriteU32(ms, 0x0C);
            ms.Write(new byte[2]); // pad to 0x1A
            WriteU16(ms, 6); WriteU16(ms, 8); WriteU16(ms, 4);
            WriteU32(ms, 6);
            WriteU32(ms, 0);
        }
        return ms.ToArray();
    }

    private static byte[] BuildChapterBody(
        ParsedChapter ch,
        out int f4Rel, out int f4Len,
        out int f5Rel, out int f5Len,
        out int f6Rel,
        out int f7Rel, out int f7Len)
    {
        using var ms = new MemoryStream(4096);
        f5Rel = 0;
        var elemRanges = new List<(int Off, int Len)>(ch.Elements.Count);
        foreach (ParsedElement el in ch.Elements)
        {
            Align8(ms);
            int eOff = (int)ms.Position;
            byte[] eb = BuildElementFlatBuffer(el);
            ms.Write(eb);
            elemRanges.Add((eOff, eb.Length));
        }
        f5Len = (int)ms.Position;

        f4Rel = f5Len;
        var pBuf = new byte[20];
        foreach (ParsedParagraph p in ch.Paragraphs)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(pBuf.AsSpan(0, 4), p.ParaType);
            BinaryPrimitives.WriteUInt32LittleEndian(pBuf.AsSpan(4, 4), p.StyleId);
            BinaryPrimitives.WriteUInt32LittleEndian(pBuf.AsSpan(8, 4), p.BoxIdx);
            BinaryPrimitives.WriteUInt32LittleEndian(pBuf.AsSpan(12, 4), (uint)p.FirstElemIdx);
            BinaryPrimitives.WriteUInt32LittleEndian(pBuf.AsSpan(16, 4), (uint)p.ElemCount);
            ms.Write(pBuf);
        }
        f4Len = ch.Paragraphs.Count * 20;
        f6Rel = f4Rel + f4Len;

        Align8(ms);
        f7Rel = (int)ms.Position;
        WritePairTable(ms, elemRanges);
        var boxBuf = new byte[8];
        foreach ((uint bStyle, uint bParent) in ch.Boxes)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(boxBuf.AsSpan(0, 4), bStyle);
            BinaryPrimitives.WriteUInt32LittleEndian(boxBuf.AsSpan(4, 4), bParent);
            ms.Write(boxBuf);
        }
        f7Len = (elemRanges.Count + ch.Boxes.Count) * 8;
        return ms.ToArray();
    }

    private static byte[] BuildChapterHeader(
        string id,
        string title,
        int bodyAbsOff, int bodyLen,
        int f4Rel, int f4Len,
        int f5Rel, int f5Len,
        int f6Rel,
        int f7Rel, int f7Len,
        int paraCount,
        int elemCount,
        int boxCount)
    {
        bool hasBoxes = boxCount > 0;
        byte[] idBytes = Encoding.UTF8.GetBytes(id);
        byte[] titleBytes = Encoding.UTF8.GetBytes(title);

        using var ms = new MemoryStream(256);
        int nFields = hasBoxes ? 12 : 10;
        int vtSize = 4 + nFields * 2;
        int rootOff = Align4Val(4 + vtSize);
        int objSize = hasBoxes ? 0x40 : 0x3C;

        WriteU32(ms, (uint)rootOff);
        WriteU16(ms, (ushort)vtSize);
        WriteU16(ms, (ushort)objSize);
        // f[0]..f[9] (+ optionally f[10], f[11])
        ushort[] stdOffsets = { 0x04, 0x08, 0x00, 0x0C, 0x14, 0x1C, 0x24, 0x2C, 0x34, 0x38 };
        foreach (ushort o in stdOffsets) WriteU16(ms, o);
        if (hasBoxes)
        {
            WriteU16(ms, 0x00); // f[10] absent
            WriteU16(ms, 0x3C); // f[11] boxCount
        }
        while (ms.Position < rootOff) ms.WriteByte(0);

        int vtOff = 4;
        WriteU32(ms, (uint)(rootOff - vtOff)); // +0x00 soffset

        int f0Pos = rootOff + 0x04;
        int f1Pos = rootOff + 0x08;
        int titleStart = rootOff + objSize;
        int titleStrTotal = Align4Val(4 + titleBytes.Length + 1);
        int idStart = titleStart + titleStrTotal;

        WriteU32(ms, (uint)(idStart - f0Pos));    // +0x04 f0 (id string)
        WriteU32(ms, (uint)(titleStart - f1Pos)); // +0x08 f1 (title string)
        WriteU32(ms, (uint)bodyAbsOff);           // +0x0C f3.off
        WriteU32(ms, (uint)bodyLen);              // +0x10 f3.len
        WriteU32(ms, (uint)f4Rel);                // +0x14 f4.off
        WriteU32(ms, (uint)f4Len);                // +0x18 f4.len
        WriteU32(ms, (uint)f5Rel);                // +0x1C f5.off
        WriteU32(ms, (uint)f5Len);                // +0x20 f5.len
        WriteU32(ms, (uint)f6Rel);                // +0x24 f6.off
        WriteU32(ms, 0);                          // +0x28 f6.len
        WriteU32(ms, (uint)f7Rel);                // +0x2C f7.off
        WriteU32(ms, (uint)f7Len);                // +0x30 f7.len
        WriteU32(ms, (uint)paraCount);            // +0x34 f8
        WriteU32(ms, (uint)elemCount);            // +0x38 f9
        if (hasBoxes) WriteU32(ms, (uint)boxCount); // +0x3C f11

        WriteFbString(ms, titleBytes);
        WriteFbString(ms, idBytes);
        return ms.ToArray();
    }

    private static byte[] BuildTocEntry(TocItem item, bool isRoot)
    {
        byte[] titleBytes = Encoding.UTF8.GetBytes(item.Title);
        byte[] hrefBytes = Encoding.UTF8.GetBytes(item.Href);

        using var ms = new MemoryStream(160);
        if (isRoot)
        {
            WriteU32(ms, 0x0C);
            WriteU16(ms, 8); WriteU16(ms, 12); WriteU16(ms, 4); WriteU16(ms, 8);
            WriteU32(ms, 8); // soffset
            int hrefStart = 0x18;
            int hrefTotal = Align4Val(4 + hrefBytes.Length + 1);
            int titleStart = hrefStart + hrefTotal;
            WriteU32(ms, (uint)(titleStart - 0x10)); // f0 title
            WriteU32(ms, (uint)(hrefStart - 0x14));  // f1 href
            WriteFbString(ms, hrefBytes);
            WriteFbString(ms, titleBytes);
        }
        else
        {
            bool hasPara = item.ParaIdx.HasValue && item.ParaIdx.Value > 0;
            int nFields = hasPara ? 5 : 4;
            int vtSize = 4 + nFields * 2;
            int rootOff = Align4Val(4 + vtSize);
            int objSize = hasPara ? 20 : 16;

            WriteU32(ms, (uint)rootOff);
            WriteU16(ms, (ushort)vtSize);
            WriteU16(ms, (ushort)objSize);
            WriteU16(ms, (ushort)(hasPara ? 0x0C : 0x08)); // f0 title
            WriteU16(ms, (ushort)(hasPara ? 0x10 : 0x0C)); // f1 href
            WriteU16(ms, (ushort)(hasPara ? 0x06 : 0x04)); // f2 level
            WriteU16(ms, (ushort)(hasPara ? 0x08 : 0x06)); // f3 chapIdx
            if (hasPara) WriteU16(ms, 0x0A);               // f4 paraIdx
            while (ms.Position < rootOff) ms.WriteByte(0);

            WriteU32(ms, (uint)(rootOff - 4)); // soffset

            int f0Pos = rootOff + (hasPara ? 0x0C : 0x08);
            int f1Pos = rootOff + (hasPara ? 0x10 : 0x0C);
            int hrefStart = rootOff + objSize;
            int hrefTotal = Align4Val(4 + hrefBytes.Length + 1);
            int titleStart = hrefStart + hrefTotal;

            if (hasPara)
            {
                WriteU16(ms, 0); // pad @ +4
                WriteU16(ms, item.Level);
                WriteU16(ms, item.ChapterIdx);
                WriteU16(ms, item.ParaIdx!.Value);
            }
            else
            {
                WriteU16(ms, item.Level);
                WriteU16(ms, item.ChapterIdx);
            }
            WriteU32(ms, (uint)(titleStart - f0Pos));
            WriteU32(ms, (uint)(hrefStart - f1Pos));
            WriteFbString(ms, hrefBytes);
            WriteFbString(ms, titleBytes);
        }
        return ms.ToArray();
    }

    private static byte[] BuildStyleFlatBuffer(StyleSpec s)
    {
        // Build clean Style FlatBuffer matching Dracula.opub field numbering (f[2]..f[47])
        // Always include base 38 fields; add f38..f41 if width/height present, and f46..f47 if IsBlock.
        int maxField = s.IsBlock ? 47 : (s.HasHeight ? 41 : (s.HasWidth ? 39 : 37));
        int nFields = maxField + 1;
        int vtSize = 4 + nFields * 2;
        int vtOff = 4;
        int rootOff = Align4Val(vtOff + vtSize);

        // Compute table byte layout relative to rootOff
        var fieldOffsets = new ushort[nFields];
        int byteCur = 4;
        void AddU8(int fi) { fieldOffsets[fi] = (ushort)byteCur; byteCur += 1; }
        AddU8(2); AddU8(4); AddU8(6); AddU8(7); AddU8(8); AddU8(9); AddU8(10);
        AddU8(14); AddU8(16); AddU8(18); AddU8(19); AddU8(20); AddU8(22); AddU8(24);
        AddU8(26); AddU8(28); AddU8(30); AddU8(32); AddU8(34); AddU8(36);
        if (s.HasWidth) AddU8(38);
        if (s.HasHeight) AddU8(40);
        if (s.IsBlock) { AddU8(46); AddU8(47); }

        int wordCur = Align4Val(byteCur);
        ushort AddWord(int fi, int bytes)
        {
            fieldOffsets[fi] = (ushort)wordCur;
            ushort ret = (ushort)wordCur;
            wordCur += bytes;
            return ret;
        }

        AddWord(3, 4);   // color
        AddWord(5, 8);   // fontSize
        AddWord(11, 4);  // fontFamily subtable offset
        AddWord(15, 8);  // letterSpacing
        AddWord(17, 8);  // lineHeight
        AddWord(21, 8);  // textIndent
        AddWord(23, 8);  // marginTop
        AddWord(25, 8);  // marginRight
        AddWord(27, 8);  // marginBottom
        AddWord(29, 8);  // marginLeft
        AddWord(31, 8);  // paddingTop
        AddWord(33, 8);  // paddingRight
        AddWord(35, 8);  // paddingBottom
        AddWord(37, 8);  // paddingLeft
        if (s.HasWidth) AddWord(39, 8);
        if (s.HasHeight) AddWord(41, 8);

        int objSize = wordCur;
        int subVtOff = rootOff + objSize + 2; // +2 pad so subtable root is 4-aligned
        int subTableOff = subVtOff + 6;       // 6-byte vtable: [6, 8, 4? -> actually Dracula uses vtSize=6, objSize=8, f0=+7]
        // In Dracula.opub: 06 00 08 00 07 00 | 06 00 00 00 00 00 00 01 (6B vtable + 8B object = 14B)
        subVtOff = Align4Val(rootOff + objSize);
        if ((subVtOff & 3) == 0) subVtOff += 2; // make subTableOff = subVtOff + 6 fall on 4-byte boundary
        subTableOff = subVtOff + 6;

        using var ms = new MemoryStream(320);
        WriteU32(ms, (uint)rootOff);
        WriteU16(ms, (ushort)vtSize);
        WriteU16(ms, (ushort)objSize);
        for (int i = 0; i < nFields; i++) WriteU16(ms, fieldOffsets[i]);
        while (ms.Position < rootOff) ms.WriteByte(0);

        var obj = new byte[objSize];
        BinaryPrimitives.WriteInt32LittleEndian(obj.AsSpan(0, 4), rootOff - vtOff);
        obj[fieldOffsets[2]] = 1;
        obj[fieldOffsets[4]] = 1;
        obj[fieldOffsets[6]] = 1;
        obj[fieldOffsets[7]] = s.FontWeight;
        obj[fieldOffsets[8]] = 1;
        obj[fieldOffsets[9]] = s.FontStyle;
        obj[fieldOffsets[10]] = 1;
        obj[fieldOffsets[14]] = 1;
        obj[fieldOffsets[16]] = 1;
        obj[fieldOffsets[18]] = 1;
        obj[fieldOffsets[19]] = s.TextAlign;
        obj[fieldOffsets[20]] = 1;
        obj[fieldOffsets[22]] = 1;
        obj[fieldOffsets[24]] = 1;
        obj[fieldOffsets[26]] = 1;
        obj[fieldOffsets[28]] = 1;
        obj[fieldOffsets[30]] = 1;
        obj[fieldOffsets[32]] = 1;
        obj[fieldOffsets[34]] = 1;
        obj[fieldOffsets[36]] = 1;
        if (s.HasWidth) obj[fieldOffsets[38]] = 1;
        if (s.HasHeight) obj[fieldOffsets[40]] = 1;
        if (s.IsBlock) { obj[fieldOffsets[46]] = 1; obj[fieldOffsets[47]] = 3; }

        BinaryPrimitives.WriteUInt32LittleEndian(obj.AsSpan(fieldOffsets[3], 4), 0xFF000000);
        WriteCssLen(obj, fieldOffsets[5], s.FontSize, s.FontSizeUnit);
        int f11Abs = rootOff + fieldOffsets[11];
        BinaryPrimitives.WriteUInt32LittleEndian(obj.AsSpan(fieldOffsets[11], 4), (uint)(subTableOff - f11Abs));
        WriteCssLen(obj, fieldOffsets[15], 0f, 3);
        WriteCssLen(obj, fieldOffsets[17], 1.466f, 3);
        WriteCssLen(obj, fieldOffsets[21], s.TextIndent, s.TextIndentUnit);
        WriteCssLen(obj, fieldOffsets[23], s.MarginTop, s.MarginTopUnit);
        WriteCssLen(obj, fieldOffsets[25], 0f, 3);
        WriteCssLen(obj, fieldOffsets[27], s.MarginBottom, s.MarginBottomUnit);
        WriteCssLen(obj, fieldOffsets[29], s.MarginLeft, s.MarginLeftUnit);
        WriteCssLen(obj, fieldOffsets[31], 0f, 3);
        WriteCssLen(obj, fieldOffsets[33], 0f, 3);
        WriteCssLen(obj, fieldOffsets[35], 0f, 3);
        WriteCssLen(obj, fieldOffsets[37], 0f, 3);
        if (s.HasWidth) WriteCssLen(obj, fieldOffsets[39], s.Width, s.WidthUnit);
        if (s.HasHeight) WriteCssLen(obj, fieldOffsets[41], s.Height, s.HeightUnit);

        ms.Write(obj);
        while (ms.Position < subVtOff) ms.WriteByte(0);
        // Subtable { f0 = 1 } (6B vtable + 8B object)
        WriteU16(ms, 6); WriteU16(ms, 8); WriteU16(ms, 7);
        WriteU32(ms, 6);
        ms.Write(new byte[] { 0, 0, 0, 1 });
        return ms.ToArray();
    }

    private static void WriteCssLen(byte[] buf, int off, float value, uint unit)
    {
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(off, 4), value);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off + 4, 4), unit);
    }

    private static byte[] BuildResourceHeader(ResourceBlob r)
    {
        var hdr = (byte[])ResourceHeaderTemplate72.Clone();
        hdr[0x25] = r.SizeTier;
        hdr[0x26] = r.BppFlag;
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0x2C, 4), (uint)r.Width);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0x30, 4), (uint)r.Height);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0x44, 4), (uint)r.Pixels.Length);
        return hdr;
    }

    private static byte[] BuildMetadataFlatBuffer(List<(string K, string V)> entries)
    {
        // { f0: vector<KV> } where KV = { f0: string K, f1: string V }
        using var ms = new MemoryStream(1024);
        WriteU32(ms, 0x0C); // root=0x0C
        WriteU16(ms, 6); WriteU16(ms, 8); WriteU16(ms, 4); // root vtable @ 0x04
        WriteU16(ms, 0); // pad to 0x0C
        WriteU32(ms, 8); // soffset -> 0x04
        WriteU32(ms, 4); // f0 vector offset -> 0x14 (right after root table at 0x10..0x13)
        WriteU32(ms, (uint)entries.Count); // vector length

        int vecSlotsStart = (int)ms.Position;
        ms.Write(new byte[entries.Count * 4]); // placeholder uoffsets to KV tables

        byte[] data = Array.Empty<byte>();
        var slotTargets = new int[entries.Count];

        // Emit KV shared vtable once (6 bytes? no: 8 bytes: [8, 12, 4, 8])
        Align4(ms);
        int sharedVtOff = (int)ms.Position;
        WriteU16(ms, 8); WriteU16(ms, 12); WriteU16(ms, 4); WriteU16(ms, 8);

        for (int i = 0; i < entries.Count; i++)
        {
            Align4(ms);
            int kvTableOff = (int)ms.Position;
            slotTargets[i] = kvTableOff;

            WriteU32(ms, (uint)(kvTableOff - sharedVtOff)); // soffset
            int kSlotOff = (int)ms.Position;
            WriteU32(ms, 0); // placeholder for K
            int vSlotOff = (int)ms.Position;
            WriteU32(ms, 0); // placeholder for V

            byte[] kb = Encoding.UTF8.GetBytes(entries[i].K);
            byte[] vb = Encoding.UTF8.GetBytes(entries[i].V);

            int kStart = (int)ms.Position;
            WriteFbString(ms, kb);
            int vStart = (int)ms.Position;
            WriteFbString(ms, vb);

            long saved = ms.Position;
            ms.Position = kSlotOff;
            WriteU32(ms, (uint)(kStart - kSlotOff));
            ms.Position = vSlotOff;
            WriteU32(ms, (uint)(vStart - vSlotOff));
            ms.Position = saved;
        }

        data = ms.ToArray();
        for (int i = 0; i < entries.Count; i++)
        {
            int slotPos = vecSlotsStart + i * 4;
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(slotPos, 4), (uint)(slotTargets[i] - slotPos));
        }
        return data;
    }

    // --- XHTML / TOC Parsing ---

    private static bool IsPureCoverHtml(ZipArchiveEntry entry)
    {
        try
        {
            using Stream s = entry.Open();
            using var sr = new StreamReader(s, Encoding.UTF8);
            string html = sr.ReadToEnd();
            string textOnly = Regex.Replace(html, @"<style[^>]*>.*?</style>|<title[^>]*>.*?</title>|<[^>]+>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            textOnly = WebUtility.HtmlDecode(textOnly).Trim();
            bool hasImg = Regex.IsMatch(html, @"<(?:img|image)\b", RegexOptions.IgnoreCase);
            return hasImg && textOnly.Length < 40;
        }
        catch
        {
            return false;
        }
    }

    private static ParsedChapter ParseHtmlChapter(
        string chapterId,
        string sourceZipPath,
        string docDir,
        string rawHtml,
        OpubCompilerContext ctx,
        Func<string, (uint ResId, uint StyleId)?> registerInlineImage,
        string? overrideTitle = null)
    {
        var paragraphs = new List<ParsedParagraph>();
        var elements = new List<ParsedElement>();
        var anchors = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        string chapTitle = string.IsNullOrWhiteSpace(overrideTitle) ? chapterId : overrideTitle!;

        XDocument? doc = TryLoadHtmlAsXml(rawHtml);
        if (doc is not null)
        {
            if (string.IsNullOrWhiteSpace(overrideTitle))
            {
                XElement? titleEl = doc.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("title", StringComparison.OrdinalIgnoreCase));
                if (titleEl is not null && !string.IsNullOrWhiteSpace(titleEl.Value))
                    chapTitle = NormalizeWhitespace(titleEl.Value);
            }

            XElement body = doc.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals("body", StringComparison.OrdinalIgnoreCase)) ?? doc.Root!;

            var curElems = new List<ParsedElement>();
            uint curParaType = 1;
            uint curParaStyle = ctx.BodyParaStyleId;
            bool curHasBlockAnchor = false;
            var headingCandidate = "";
            var olCounters = new Stack<int?>();

            void FlushParagraph()
            {
                while (curElems.Count > 0 && curElems[0].UnionType == 3) curElems.RemoveAt(0);
                while (curElems.Count > 0 && curElems[^1].UnionType == 3) curElems.RemoveAt(curElems.Count - 1);
                if (curElems.Count == 0)
                {
                    curHasBlockAnchor = false;
                    return;
                }

                int first = elements.Count;
                elements.AddRange(curElems);
                paragraphs.Add(new ParsedParagraph(curParaType, curParaStyle, 1, first, curElems.Count));
                curElems.Clear();
                curHasBlockAnchor = false;
            }

            void EmitTextSpan(string text, uint styleId)
            {
                if (string.IsNullOrEmpty(text)) return;
                int pos = 0;
                while (pos < text.Length)
                {
                    int take = Math.Min(1800, text.Length - pos);
                    if (pos + take < text.Length)
                    {
                        int ws = text.LastIndexOf(' ', pos + take, Math.Min(take, 200));
                        if (ws > pos + 200) take = ws - pos + 1;
                    }
                    string chunk = text.Substring(pos, take);
                    if (chunk.Length > 0) curElems.Add(new ParsedElement(1, chunk, 0, styleId));
                    pos += take;
                }
            }

            void WalkNode(XNode node, bool bold, bool italic, bool small, int headingLevel, byte align, bool inPre)
            {
                if (node is XText xt)
                {
                    string txt = inPre ? xt.Value.Replace("\r\n", "\n") : CollapseInlineSpaces(xt.Value);
                    if (string.IsNullOrEmpty(txt)) return;
                    if (curElems.Count == 0 && txt == " ") return;
                    if (inPre && txt.Contains('\n'))
                    {
                        string[] lines = txt.Split('\n');
                        for (int li = 0; li < lines.Length; li++)
                        {
                            if (lines[li].Length > 0)
                                EmitTextSpan(lines[li], ctx.GetSpanStyle(bold, italic, small, headingLevel, align));
                            if (li < lines.Length - 1)
                                curElems.Add(new ParsedElement(3, "", 0, 0));
                        }
                    }
                    else
                    {
                        EmitTextSpan(txt, ctx.GetSpanStyle(bold, italic, small, headingLevel, align));
                    }
                    return;
                }

                if (node is not XElement el) return;
                string tag = el.Name.LocalName.ToLowerInvariant();
                if (tag is "script" or "style" or "head" or "noscript") return;

                string? elId = el.Attribute("id")?.Value ?? el.Attribute("name")?.Value;
                if (!string.IsNullOrWhiteSpace(elId) && !anchors.ContainsKey(elId))
                    anchors[elId] = paragraphs.Count;

                if (tag == "br")
                {
                    curElems.Add(new ParsedElement(3, "", 0, 0));
                    return;
                }

                if (tag == "hr")
                {
                    FlushParagraph();
                    paragraphs.Add(new ParsedParagraph(11, ctx.HrParaStyleId, 0, elements.Count, 0));
                    return;
                }

                if (tag is "img" or "image")
                {
                    string? src = el.Attribute("src")?.Value
                        ?? el.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals("href", StringComparison.OrdinalIgnoreCase))?.Value;
                    if (!string.IsNullOrEmpty(src))
                    {
                        var resInfo = registerInlineImage(src);
                        if (resInfo is not null)
                        {
                            FlushParagraph();
                            int first = elements.Count;
                            elements.Add(new ParsedElement(2, "", resInfo.Value.ResId, resInfo.Value.StyleId));
                            paragraphs.Add(new ParsedParagraph(1, ctx.GetAlignedParaStyle(3, ctx.BodyParaStyleId), 1, first, 1));
                        }
                    }
                    return;
                }

                if (tag == "ol") { olCounters.Push(0); }
                else if (tag == "ul") { olCounters.Push(null); }

                byte nextAlign = DetectAlign(el, align);
                bool nextBold = bold || tag is "b" or "strong";
                bool nextItalic = italic || tag is "i" or "em" or "cite";
                bool nextSmall = small || tag is "small" or "sub" or "sup" or "code";
                bool nextPre = inPre || tag == "pre";
                int nextHeading = tag switch
                {
                    "h1" => 1,
                    "h2" => 2,
                    "h3" or "h4" or "h5" or "h6" => 3,
                    _ => headingLevel
                };

                bool isBlock = tag is "p" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6"
                    or "div" or "blockquote" or "li" or "section" or "article" or "header" or "pre" or "tr";

                bool hasBlockChildren = isBlock && tag is "div" or "section" or "article" or "header" or "blockquote" or "li"
                    && el.Elements().Any(c => IsBlockTagName(c.Name.LocalName));

                if (isBlock && !hasBlockChildren)
                {
                    FlushParagraph();
                    curParaType = nextHeading switch { 1 => 2u, 2 or 3 => 3u, _ => 1u };
                    curParaStyle = nextHeading switch
                    {
                        1 => ctx.H1ParaStyleId,
                        2 => ctx.H2ParaStyleId,
                        3 => ctx.H3ParaStyleId,
                        _ => tag is "blockquote" or "pre" ? ctx.QuoteParaStyleId : ctx.GetAlignedParaStyle(nextAlign, ctx.BodyParaStyleId)
                    };
                    if (!string.IsNullOrWhiteSpace(elId))
                    {
                        anchors[elId] = paragraphs.Count;
                        curHasBlockAnchor = true;
                    }
                    if (tag == "li")
                    {
                        string prefix = "• ";
                        if (olCounters.Count > 0 && olCounters.Peek() is int curOrd)
                        {
                            olCounters.Pop();
                            curOrd++;
                            olCounters.Push(curOrd);
                            prefix = $"{curOrd}. ";
                        }
                        else if (el.Value.TrimStart().StartsWith("☑") || el.Value.TrimStart().StartsWith("☐"))
                        {
                            prefix = "";
                        }
                        if (!string.IsNullOrEmpty(prefix))
                            EmitTextSpan(prefix, ctx.GetSpanStyle(true, false, false, 0, nextAlign));
                    }
                }
                else if (isBlock && curElems.Count > 0)
                {
                    FlushParagraph();
                }

                if (tag == "li" && hasBlockChildren)
                {
                    string prefix = "• ";
                    if (olCounters.Count > 0 && olCounters.Peek() is int curOrd)
                    {
                        olCounters.Pop();
                        curOrd++;
                        olCounters.Push(curOrd);
                        prefix = $"{curOrd}. ";
                    }
                    if (!string.IsNullOrEmpty(prefix))
                        EmitTextSpan(prefix, ctx.GetSpanStyle(true, false, false, 0, nextAlign));
                }

                foreach (XNode child in el.Nodes())
                    WalkNode(child, nextBold, nextItalic, nextSmall, nextHeading, nextAlign, nextPre);

                if (tag is "ol" or "ul" && olCounters.Count > 0)
                    olCounters.Pop();

                if (isBlock && !hasBlockChildren)
                {
                    if (nextHeading > 0 && string.IsNullOrWhiteSpace(headingCandidate))
                    {
                        string hv = NormalizeWhitespace(el.Value);
                        if (!string.IsNullOrWhiteSpace(hv)) headingCandidate = hv;
                    }
                    FlushParagraph();
                    curParaType = 1;
                    curParaStyle = ctx.BodyParaStyleId;
                }
                else if (hasBlockChildren && curElems.Count > 0)
                {
                    FlushParagraph();
                }
                else if (!isBlock && curHasBlockAnchor)
                {
                }
            }

            foreach (XNode top in body.Nodes())
                WalkNode(top, false, false, false, 0, 0, false);
            FlushParagraph();

            if (string.IsNullOrWhiteSpace(overrideTitle) && !string.IsNullOrWhiteSpace(headingCandidate))
                chapTitle = headingCandidate;
        }
        else
        {
            Match tm = Regex.Match(rawHtml, @"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (string.IsNullOrWhiteSpace(overrideTitle) && tm.Success && !string.IsNullOrWhiteSpace(tm.Groups[1].Value))
                chapTitle = NormalizeWhitespace(WebUtility.HtmlDecode(tm.Groups[1].Value));

            string bodyHtml = rawHtml;
            Match bm = Regex.Match(rawHtml, @"<body[^>]*>(.*)</body>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (bm.Success) bodyHtml = bm.Groups[1].Value;

            string stripped = Regex.Replace(bodyHtml, @"<(script|style)[^>]*>.*?</\1>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            string[] blocks = Regex.Split(stripped, @"</(?:p|div|h[1-6]|li|blockquote)>|<(?:hr|p|div|h[1-6]|li|blockquote)[^>]*>", RegexOptions.IgnoreCase);
            foreach (string blk in blocks)
            {
                string txt = NormalizeWhitespace(WebUtility.HtmlDecode(Regex.Replace(blk, @"<[^>]+>", " ")));
                if (string.IsNullOrWhiteSpace(txt)) continue;
                int first = elements.Count;
                elements.Add(new ParsedElement(1, txt, 0, ctx.GetSpanStyle(false, false, false, 0, 0)));
                paragraphs.Add(new ParsedParagraph(1, ctx.BodyParaStyleId, 1, first, 1));
            }
        }

        if (chapTitle.Length > 90) chapTitle = chapTitle[..90].Trim() + "…";
        return new ParsedChapter(
            chapterId,
            string.IsNullOrWhiteSpace(chapTitle) ? chapterId : chapTitle,
            sourceZipPath,
            paragraphs,
            elements,
            new List<(uint, uint)> { (ctx.BodyBoxStyleId, 0) },
            anchors
        );
    }

    private static bool IsBlockTagName(string localName)
    {
        return localName.ToLowerInvariant() is "p" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6"
            or "div" or "blockquote" or "li" or "ul" or "ol" or "section" or "article" or "header" or "hr" or "table" or "pre";
    }

    private static byte DetectAlign(XElement el, byte inherited)
    {
        string style = (el.Attribute("style")?.Value ?? "").ToLowerInvariant();
        if (style.Contains("text-align"))
        {
            if (style.Contains("center")) return 3;
            if (style.Contains("right")) return 2;
            if (style.Contains("left")) return 1;
            if (style.Contains("justify")) return 4;
        }
        string cls = (el.Attribute("class")?.Value ?? "").ToLowerInvariant();
        if (cls.Contains("center") || cls.Contains("title")) return 3;
        if (cls.Contains("right") || cls.Contains("sig")) return 2;
        return inherited;
    }

    private static XDocument? TryLoadHtmlAsXml(string html)
    {
        try
        {
            // Strip DOCTYPE and XML prolog quirks
            string s = Regex.Replace(html, @"<!DOCTYPE[^>]*>", "", RegexOptions.IgnoreCase);
            // Resolve non-XML named HTML entities (e.g. &nbsp;, &mdash;, &rsquo;) cleanly
            s = Regex.Replace(s, @"&([A-Za-z][A-Za-z0-9]+);", m =>
            {
                string name = m.Groups[1].Value;
                if (name is "amp" or "lt" or "gt" or "quot" or "apos") return m.Value;
                string decoded = WebUtility.HtmlDecode(m.Value);
                if (decoded == m.Value) return "";
                return $"&#{(int)decoded[0]};";
            });
            // Self-close common void HTML tags if unclosed
            s = Regex.Replace(s, @"<(br|hr|meta|link|img)(\b[^>]*?)(?<!/)>", "<$1$2 />", RegexOptions.IgnoreCase);
            return XDocument.Parse(s, LoadOptions.PreserveWhitespace);
        }
        catch
        {
            return null;
        }
    }

    private static List<TocItem> BuildToc(
        ZipArchive zip,
        XDocument opf,
        XNamespace opfNs,
        string opfDir,
        Dictionary<string, (string Href, string MediaType, string Props)> manifestById,
        List<ParsedChapter> chapters,
        string bookTitle)
    {
        var items = new List<TocItem>
        {
            new(bookTitle, "toc.ncx", 0, 0, null)
        };

        var chapByZipPath = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < chapters.Count; i++)
        {
            if (!string.IsNullOrEmpty(chapters[i].SourceZipPath))
                chapByZipPath[chapters[i].SourceZipPath] = (ushort)i;
        }

        // Try NCX first
        string? ncxHref = manifestById.Values
            .FirstOrDefault(v => v.MediaType.Equals("application/x-dtbncx+xml", StringComparison.OrdinalIgnoreCase)
                || v.Href.EndsWith(".ncx", StringComparison.OrdinalIgnoreCase))
            .Href;

        if (!string.IsNullOrEmpty(ncxHref))
        {
            string ncxZip = PosixJoin(opfDir, Uri.UnescapeDataString(ncxHref));
            string ncxDir = ncxZip.Contains('/') ? ncxZip[..ncxZip.LastIndexOf('/')] : "";
            ZipArchiveEntry? ncxEntry = zip.GetEntry(ncxZip);
            if (ncxEntry is not null)
            {
                try
                {
                    using Stream s = ncxEntry.Open();
                    XDocument ncx = XDocument.Load(s);
                    XElement? navMap = ncx.Descendants().FirstOrDefault(e => e.Name.LocalName == "navMap");
                    if (navMap is not null)
                    {
                        void WalkNavPoints(XElement parent, ushort level)
                        {
                            foreach (XElement np in parent.Elements().Where(e => e.Name.LocalName == "navPoint"))
                            {
                                string label = NormalizeWhitespace(np.Elements().FirstOrDefault(e => e.Name.LocalName == "navLabel")?.Value ?? "");
                                string src = np.Elements().FirstOrDefault(e => e.Name.LocalName == "content")?.Attribute("src")?.Value ?? "";
                                if (!string.IsNullOrWhiteSpace(label) && !string.IsNullOrWhiteSpace(src))
                                {
                                    AddResolvedTocItem(src, ncxDir, label, level);
                                }
                                WalkNavPoints(np, (ushort)Math.Min(level + 1, 5));
                            }
                        }
                        WalkNavPoints(navMap, 1);
                    }
                }
                catch { /* fallback below */ }
            }
        }

        // Fallback: EPUB 3 nav document
        if (items.Count <= 1)
        {
            string? navHref = manifestById.Values
                .FirstOrDefault(v => v.Props.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("nav"))
                .Href;
            if (!string.IsNullOrEmpty(navHref))
            {
                string navZip = PosixJoin(opfDir, Uri.UnescapeDataString(navHref));
                string navDir = navZip.Contains('/') ? navZip[..navZip.LastIndexOf('/')] : "";
                ZipArchiveEntry? navEntry = zip.GetEntry(navZip);
                if (navEntry is not null)
                {
                    try
                    {
                        using Stream s = navEntry.Open();
                        using var sr = new StreamReader(s, Encoding.UTF8);
                        XDocument? navDoc = TryLoadHtmlAsXml(sr.ReadToEnd());
                        XElement? tocNav = navDoc?.Descendants().FirstOrDefault(e => e.Name.LocalName == "nav");
                        if (tocNav is not null)
                        {
                            foreach (XElement a in tocNav.Descendants().Where(e => e.Name.LocalName == "a"))
                            {
                                string label = NormalizeWhitespace(a.Value);
                                string href = a.Attribute("href")?.Value ?? "";
                                if (!string.IsNullOrWhiteSpace(label) && !string.IsNullOrWhiteSpace(href))
                                    AddResolvedTocItem(href, navDir, label, 1);
                            }
                        }
                    }
                    catch { /* fallback below */ }
                }
            }
        }

        // Fallback: spine chapter titles
        if (items.Count <= 1)
        {
            for (int i = 0; i < chapters.Count; i++)
            {
                if (i == 0 && chapters[i].Id == "coverpage-wrapper") continue;
                string href = string.IsNullOrEmpty(chapters[i].SourceZipPath)
                    ? $"{chapters[i].Id}.xhtml"
                    : Path.GetFileName(chapters[i].SourceZipPath);
                items.Add(new TocItem(chapters[i].Title, href, 1, (ushort)i, null));
            }
        }

        return items;

        void AddResolvedTocItem(string rawSrc, string baseDir, string label, ushort level)
        {
            string[] parts = rawSrc.Split('#', 2);
            string zipTarget = PosixJoin(baseDir, Uri.UnescapeDataString(parts[0]));
            if (!chapByZipPath.TryGetValue(zipTarget, out ushort chIdx)) return;

            ushort? pIdx = null;
            if (parts.Length == 2 && chapters[chIdx].AnchorToParaIdx.TryGetValue(parts[1], out int foundP))
            {
                if (foundP > 0 && foundP < chapters[chIdx].Paragraphs.Count) pIdx = (ushort)foundP;
            }
            string shortHref = Path.GetFileName(zipTarget) + (parts.Length == 2 ? $"#{parts[1]}" : "");
            items.Add(new TocItem(label, shortHref, level, chIdx, pIdx));
        }
    }

    // --- Fallback Typographic Cover Generator ---

    public static SKBitmap GenerateFallbackCover(string title, string author)
    {
        var bmp = new SKBitmap(480, 720, SKColorType.Gray8, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(new SKColor(246, 246, 246));

        using var borderOuter = new SKPaint { Color = new SKColor(28, 28, 28), Style = SKPaintStyle.Stroke, StrokeWidth = 4 };
        using var borderInner = new SKPaint { Color = new SKColor(110, 110, 110), Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f };
        canvas.DrawRect(24, 24, 432, 672, borderOuter);
        canvas.DrawRect(34, 34, 412, 652, borderInner);

        using var titleTf = PiccoFormatsService.ResolveSerifTypeface(SKFontStyleWeight.Bold, SKFontStyleSlant.Upright);
        using var titlePaint = new SKPaint { Typeface = titleTf, TextSize = 34, Color = new SKColor(18, 18, 18), IsAntialias = true, TextAlign = SKTextAlign.Center };

        List<string> lines = WrapLines(title, titlePaint, 360, 6);
        float y = 260f - (lines.Count - 1) * 20f;
        foreach (string line in lines)
        {
            canvas.DrawText(line, 240, y, titlePaint);
            y += 44f;
        }

        using var rulePaint = new SKPaint { Color = new SKColor(50, 50, 50), StrokeWidth = 2 };
        canvas.DrawLine(150, y + 18f, 330, y + 18f, rulePaint);

        using var authTf = PiccoFormatsService.ResolveSerifTypeface(SKFontStyleWeight.Normal, SKFontStyleSlant.Italic);
        using var authPaint = new SKPaint { Typeface = authTf, TextSize = 22, Color = new SKColor(72, 72, 72), IsAntialias = true, TextAlign = SKTextAlign.Center };
        canvas.DrawText(author.Length > 34 ? author[..34] + "…" : author, 240, y + 60f, authPaint);

        return bmp;
    }

    private static List<string> WrapLines(string text, SKPaint paint, float maxWidth, int maxLines)
    {
        var lines = new List<string>();
        string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var cur = new StringBuilder();
        foreach (string w in words)
        {
            string test = cur.Length == 0 ? w : $"{cur} {w}";
            if (paint.MeasureText(test) <= maxWidth || cur.Length == 0)
            {
                cur.Clear();
                cur.Append(test);
            }
            else
            {
                lines.Add(cur.ToString());
                cur.Clear();
                cur.Append(w);
                if (lines.Count >= maxLines - 1) break;
            }
        }
        if (cur.Length > 0 && lines.Count < maxLines) lines.Add(cur.ToString());
        return lines.Count > 0 ? lines : new List<string> { "Untitled" };
    }

    // --- FlatBuffer Reading Helpers ---

    private static bool TryParseRootHeader(
        byte[] data,
        out int metaOff, out int metaLen,
        out int tocOff, out int tocLen,
        out int chapOff, out int chapLen,
        out int styleOff, out int styleLen,
        out int resOff, out int resLen,
        out int progOff, out int progLen,
        out int declaredSize,
        out string error)
    {
        metaOff = metaLen = tocOff = tocLen = chapOff = chapLen = styleOff = styleLen = resOff = resLen = progOff = progLen = declaredSize = 0;
        error = "";
        if (!TryReadVtable(data, out int rootOff, out int[] f))
        {
            error = "Invalid root FlatBuffer vtable.";
            return false;
        }
        if (f.Length < 12 || f[4] == 0 || f[5] == 0 || f[6] == 0 || f[7] == 0 || f[8] == 0 || f[11] == 0)
        {
            error = "Root header missing required section pointers.";
            return false;
        }

        metaOff = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(rootOff + f[4], 4));
        metaLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(rootOff + f[4] + 4, 4));
        tocOff = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(rootOff + f[5], 4));
        tocLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(rootOff + f[5] + 4, 4));
        chapOff = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(rootOff + f[6], 4));
        chapLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(rootOff + f[6] + 4, 4));
        styleOff = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(rootOff + f[7], 4));
        styleLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(rootOff + f[7] + 4, 4));
        resOff = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(rootOff + f[8], 4));
        resLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(rootOff + f[8] + 4, 4));
        progOff = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(rootOff + f[11], 4));
        progLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(rootOff + f[11] + 4, 4));
        declaredSize = f[2] != 0 ? BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(rootOff + f[2], 4)) : data.Length;
        return true;
    }

    private static Dictionary<string, string> ParseMetadataKv(ReadOnlySpan<byte> mbuf)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!TryReadVtable(mbuf, out int rootOff, out int[] f) || f.Length == 0 || f[0] == 0)
            return map;

        int vecFieldPos = rootOff + f[0];
        int vecRel = BinaryPrimitives.ReadInt32LittleEndian(mbuf.Slice(vecFieldPos, 4));
        int vecOff = vecFieldPos + vecRel;
        if (vecOff < 0 || vecOff + 4 > mbuf.Length) return map;

        int count = BinaryPrimitives.ReadInt32LittleEndian(mbuf.Slice(vecOff, 4));
        for (int i = 0; i < count; i++)
        {
            int slotPos = vecOff + 4 + i * 4;
            if (slotPos + 4 > mbuf.Length) break;
            int elemOff = slotPos + BinaryPrimitives.ReadInt32LittleEndian(mbuf.Slice(slotPos, 4));
            if (!TryReadVtable(mbuf, elemOff, out int[] kf) || kf.Length < 2 || kf[0] == 0 || kf[1] == 0) continue;

            string key = ReadFbString(mbuf, elemOff + kf[0]);
            string val = ReadFbString(mbuf, elemOff + kf[1]);
            map[key] = val;
        }
        return map;
    }

    private static string ReadFbString(ReadOnlySpan<byte> buf, int fieldPos)
    {
        if (fieldPos < 0 || fieldPos + 4 > buf.Length) return "";
        int rel = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(fieldPos, 4));
        int sOff = fieldPos + rel;
        if (sOff < 0 || sOff + 4 > buf.Length) return "";
        int len = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(sOff, 4));
        if (len < 0 || sOff + 4 + len > buf.Length) return "";
        return Encoding.UTF8.GetString(buf.Slice(sOff + 4, len));
    }

    private static bool TryReadVtable(ReadOnlySpan<byte> buf, out int rootOff, out int[] fieldOffsets)
    {
        rootOff = 0;
        fieldOffsets = Array.Empty<int>();
        if (buf.Length < 8) return false;
        rootOff = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(0, 4));
        return TryReadVtable(buf, rootOff, out fieldOffsets);
    }

    private static bool TryReadVtable(ReadOnlySpan<byte> buf, int tableOff, out int[] fieldOffsets)
    {
        fieldOffsets = Array.Empty<int>();
        if (tableOff < 0 || tableOff + 4 > buf.Length) return false;
        int vtRel = BinaryPrimitives.ReadInt32LittleEndian(buf.Slice(tableOff, 4));
        int vtOff = tableOff - vtRel;
        if (vtOff < 0 || vtOff + 4 > buf.Length) return false;
        ushort vtSize = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(vtOff, 2));
        if (vtSize < 4 || vtOff + vtSize > buf.Length || (vtSize & 1) != 0) return false;
        int count = (vtSize - 4) / 2;
        fieldOffsets = new int[count];
        for (int i = 0; i < count; i++)
            fieldOffsets[i] = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(vtOff + 4 + i * 2, 2));
        return true;
    }

    private static bool ValidateFlatBufferTable(ReadOnlySpan<byte> buf)
        => TryReadVtable(buf, out _, out _);

    private static bool CheckRange(int off, int len, int max)
        => off >= 0 && len >= 0 && (long)off + len <= max;

    // --- Skia / Misc Helpers ---

    private static SKBitmap ToGray8(SKBitmap src)
    {
        var gray = new SKBitmap(src.Width, src.Height, SKColorType.Gray8, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(gray);
        using var paint = new SKPaint
        {
            ColorFilter = SKColorFilter.CreateColorMatrix(new float[]
            {
                0.2126f, 0.7152f, 0.0722f, 0, 0,
                0.2126f, 0.7152f, 0.0722f, 0, 0,
                0.2126f, 0.7152f, 0.0722f, 0, 0,
                0,       0,       0,       1, 0
            })
        };
        canvas.Clear(SKColors.White);
        canvas.DrawBitmap(src, 0, 0, paint);
        return gray;
    }

    private static SKBitmap FitCoverGray(SKBitmap src, int targetW, int targetH)
    {
        using var graySrc = src.ColorType == SKColorType.Gray8 ? null : ToGray8(src);
        SKBitmap input = graySrc ?? src;
        double scale = Math.Max((double)targetW / input.Width, (double)targetH / input.Height);
        double sw = targetW / scale;
        double sh = targetH / scale;
        double sx = (input.Width - sw) / 2.0;
        double sy = (input.Height - sh) / 2.0;
        var dst = new SKBitmap(targetW, targetH, SKColorType.Gray8, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(dst);
        using var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true };
        canvas.Clear(SKColors.White);
        canvas.DrawBitmap(input, new SKRect((float)sx, (float)sy, (float)(sx + sw), (float)(sy + sh)), new SKRect(0, 0, targetW, targetH), paint);
        return dst;
    }

    private static byte[] CopyGrayRowBytes(SKBitmap gray)
    {
        int w = gray.Width;
        int h = gray.Height;
        var outBytes = new byte[w * h];
        IntPtr ptr = gray.GetPixels();
        int rowBytes = gray.RowBytes;
        for (int y = 0; y < h; y++)
            System.Runtime.InteropServices.Marshal.Copy(ptr + y * rowBytes, outBytes, y * w, w);
        return outBytes;
    }

    private static byte[] Pack1BitMsb(byte[] bwPixels, int w, int h, int stride)
    {
        var packed = new byte[stride * h];
        for (int y = 0; y < h; y++)
        {
            int srcRow = y * w;
            int dstRow = y * stride;
            for (int x = 0; x < w; x++)
            {
                if (bwPixels[srcRow + x] >= 128)
                    packed[dstRow + (x >> 3)] |= (byte)(0x80 >> (x & 7));
            }
        }
        return packed;
    }

    private static string NormalizeBookId(string uid, string title, string author)
    {
        if (!string.IsNullOrWhiteSpace(uid) && Regex.IsMatch(uid, @"^urn:uuid:[0-9a-f-]{36}$", RegexOptions.IgnoreCase))
            return uid.ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(uid) && Guid.TryParse(uid, out Guid g))
            return $"urn:uuid:{g:D}";

        byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes($"{title}|{author}|{uid}"));
        var detGuid = new Guid(hash);
        return $"urn:uuid:{detGuid:D}";
    }

    private static string ExtractIsbn(XDocument opf, XNamespace dc, string fallbackBookId)
    {
        foreach (XElement idEl in opf.Descendants(dc + "identifier"))
        {
            string val = (idEl.Value ?? "").Trim();
            if (val.Contains("isbn", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(val, @"^(97[89])?\d{9}[\dXx]$"))
                return val;
        }
        return fallbackBookId.Length > 24 ? fallbackBookId : $"urn:book:{fallbackBookId}";
    }

    private static string PosixJoin(string dir, string rel)
    {
        if (string.IsNullOrEmpty(dir)) return rel.TrimStart('/');
        string combined = $"{dir.TrimEnd('/')}/{rel}";
        var stack = new List<string>();
        foreach (string part in combined.Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); }
            else stack.Add(part);
        }
        return string.Join('/', stack);
    }

    private static string CollapseInlineSpaces(string s)
        => Regex.Replace(s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '), @" {2,}", " ");

    private static string NormalizeWhitespace(string s)
        => CollapseInlineSpaces(s).Trim();

    private static int Align4Val(int v) => (v + 3) & ~3;

    private static void WriteU16(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteU32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteFbString(Stream s, byte[] utf8)
    {
        WriteU32(s, (uint)utf8.Length);
        s.Write(utf8);
        s.WriteByte(0);
        int rem = (4 + utf8.Length + 1) & 3;
        if (rem != 0)
        {
            for (int i = 0; i < 4 - rem; i++) s.WriteByte(0);
        }
    }
}
