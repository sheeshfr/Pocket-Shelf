using System.Buffers.Binary;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia.Media.Imaging;
using SkiaSharp;

namespace PocketShelf.Services;

public sealed record OpgDecoded(
    SKBitmap Origin,
    SKBitmap Middle,
    SKBitmap Small,
    SKBitmap Tiny,
    string Md5Sum,
    string BookId
);

public sealed record EpubMetaResult(
    string Title,
    string Author,
    string Uid,
    string OpfPath,
    string? CoverZipPath,
    byte[]? CoverBytes,
    string Isbn = "",
    List<string>? Subjects = null
);

public sealed record PiccoOptimizeOptions(
    bool OptimizeImages = true,
    bool OptimizeCss = true,
    bool StripToc = false
);

public sealed record PiccoOptimizeStats(
    long OriginalBytes,
    long OptimizedBytes,
    int ImagesOptimized
);

public sealed record OpenLibraryCoverHit(
    string Title,
    string Author,
    string Year,
    int CoverId,
    string ThumbUrl,
    string FullUrl
);

public sealed record CoverSearchHit(
    string Title,
    string Author,
    string Year,
    string Source,
    string ThumbUrl,
    string FullUrl
);

public sealed record BookMetaSuggestion(
    string Category,
    List<string> Genres,
    string DeweyCode = ""
);

public static class PiccoFormatsService
{
    public const int OpgTotalSize = 502864;

    private static readonly byte[] LiteHdr104 = Convert.FromBase64String(
        "TElURQEAAgAAAAAAAAAAAAAAAAAAAAAASAwAAAAAAAAcAAAAAAAWABoABgAMAAcACAAQABQACQAKAAsAFgAAAAAAAgEBAQEBFAAAAIAAAADAAAAAAAAGAAgABAAGAAAABAAAAAAMAAA="
    );

    private static readonly byte[] OpgHead256 = Convert.FromBase64String(
        "JAAAAAAAAAAAABoALAAIAAYAJAAFAAwAAAAAAAAAFAAAABwAGgAAAAADAANCTEFH0KoHAIABAACwqgcAIAAAADh4AQAIAAAAUKwHAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=="
    );

    private static readonly byte[] OpgMidDesc72 = Convert.FromBase64String(
        "HAAAAAAAFgAcAAgADAAQABQABAAFAAAABgAHABYAAAABAQEC4AEAACADAAB4AAAAAAEAAAB3AQAAeAEAOAAAABwAAAAAABYAGgAGAAwABwAIABAAFAAJAAoACwAWAAAAAAACAQEBBAEUAAAA4AEAACADAAAAAAYACAAEAAYAAAAEAAAAANwFAA=="
    );

    private static readonly byte[] OpgHdrMiddle72 = Convert.FromBase64String(
        "HAAAAAAAFgAaAAYADAAHAAgAEAAUAAkACgALABYAAAAAAAIBAQIBARQAAAAAAQAAgAEAAAAABgAIAAQABgAAAAQAAAAAMAAA"
    );

    private static readonly byte[] OpgHdrSmall72 = Convert.FromBase64String(
        "HAAAAAAAFgAaAAYADAAHAAgAEAAUAAkACgALABYAAAAAAAIBAQMBARQAAACwAAAACAEAAAAABgAIAAQABgAAAAQAAACwFgAA"
    );

    private static readonly byte[] OpgHdrTiny72 = Convert.FromBase64String(
        "HAAAAAAAFgAaAAYADAAHAAgAEAAUAAkACgALABYAAAAAAAIBAQQBARQAAACEAAAA3AAAAAAABgAIAAQABgAAAAQAAACcDgAA"
    );

    private static readonly byte[] OpgTail420 = Convert.FromBase64String(
        "AAAAAEB4AQBI3AUAiFQHAEgwAADQhAcA+BYAAMibBwDkDgAADAAAAAAABgAIAAQABgAAAAQAAAAGAAAAHAEAANAAAACcAAAAaAAAADQAAAAEAAAABP///xAAAAAEAAAAAQAAADMAAAATAAAAZXh0ZXJuYWwtY292ZXItdGlueQAw////EAAAAAQAAAABAAAAMgAAABQAAABleHRlcm5hbC1jb3Zlci1zbWFsbAAAAABg////EAAAAAQAAAABAAAAMQAAABUAAABleHRlcm5hbC1jb3Zlci1taWRkbGUAAACQ////EAAAAAQAAAABAAAAMAAAABUAAABleHRlcm5hbC1jb3Zlci1vcmlnaW4AAADA////MAAAAAQAAAAgAAAAYzExYjY1NzhjNGQxNWEwOTIzOGRjZGFmNDlkMjg5ZjgAAAAABgAAAG1kNXN1bQAACAAMAAQACAAIAAAAPAAAAAQAAAAtAAAAdXJuOnV1aWQ6ZWE1OTU3NGQtYTM3OC00OGIzLThiZjgtYjRiYTA4MjllMWE0AAAABgAAAGJvb2tJZAAA"
    );

    private static readonly byte[] EinkLut = BuildEinkLut();

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        string osLabel = OperatingSystem.IsWindows() ? "Windows" : (OperatingSystem.IsMacOS() ? "macOS" : "Linux");
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd($"PocketShelf/1.0 ({osLabel} Avalonia Companion for BOOX Picco)");
        return c;
    }

    public static SKTypeface ResolveSerifTypeface(SKFontStyleWeight weight, SKFontStyleSlant slant)
    {
        string[] candidates = { "Georgia", "Liberation Serif", "Noto Serif", "DejaVu Serif", "FreeSerif", "serif" };
        foreach (string name in candidates)
        {
            SKTypeface? tf = SKTypeface.FromFamilyName(name, weight, SKFontStyleWidth.Normal, slant);
            if (tf is null) continue;
            string fam = tf.FamilyName ?? "";
            if (name == "serif" ||
                fam.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                fam.Contains("Serif", StringComparison.OrdinalIgnoreCase) ||
                fam.Contains("Georgia", StringComparison.OrdinalIgnoreCase) ||
                fam.Contains("Garamond", StringComparison.OrdinalIgnoreCase) ||
                fam.Contains("Times", StringComparison.OrdinalIgnoreCase))
            {
                return tf;
            }
            tf.Dispose();
        }

        try
        {
            BundledFontInfo? literata = BundledFontsService.All.FirstOrDefault(f => f.Id == "literata");
            if (literata is not null)
            {
                byte[] bytes = BundledFontsService.LoadFontBytes(literata);
                using var data = SKData.CreateCopy(bytes);
                SKTypeface? tf = SKTypeface.FromData(data);
                if (tf is not null) return tf;
            }
        }
        catch { }

        return SKTypeface.FromFamilyName(null, weight, SKFontStyleWidth.Normal, slant) ?? SKTypeface.Default;
    }

    private static byte[] BuildEinkLut()
    {
        var lut = new byte[256];
        for (int v = 0; v < 256; v++)
        {
            if (v >= 242) lut[v] = 255;
            else if (v < 238) lut[v] = (byte)Math.Clamp((int)(Math.Pow(v / 255.0, 1.35) * 255.0), 0, 255);
            else
            {
                double t = (v - 238) / 4.0;
                double b = Math.Pow(v / 255.0, 1.35) * 255.0;
                lut[v] = (byte)Math.Clamp((int)(b + (255.0 - b) * t), 0, 255);
            }
        }
        return lut;
    }

    public static Bitmap ToAvaloniaBitmap(SKBitmap bmp)
    {
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        using var ms = new MemoryStream(data.ToArray());
        return new Bitmap(ms);
    }

    public static byte[] ToPngBytes(SKBitmap bmp)
    {
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    public static byte[] ToJpegBytes(SKBitmap bmp, int quality = 90)
    {
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Jpeg, quality);
        return data.ToArray();
    }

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

    private static SKBitmap FitCoverGray(SKBitmap src, int targetW, int targetH, double panX = 0.0, double panY = 0.0, double zoom = 1.0)
    {
        using var graySrc = src.ColorType == SKColorType.Gray8 ? null : ToGray8(src);
        SKBitmap input = graySrc ?? src;

        double z = Math.Clamp(zoom, 1.0, 3.0);
        double scale = Math.Max((double)targetW / input.Width, (double)targetH / input.Height) * z;
        double sw = Math.Min(input.Width, targetW / scale);
        double sh = Math.Min(input.Height, targetH / scale);
        double maxOffsetX = Math.Max(0.0, input.Width - sw);
        double maxOffsetY = Math.Max(0.0, input.Height - sh);
        double sx = (maxOffsetX / 2.0) * (1.0 - Math.Clamp(panX, -1.0, 1.0));
        double sy = (maxOffsetY / 2.0) * (1.0 - Math.Clamp(panY, -1.0, 1.0));

        var dst = new SKBitmap(targetW, targetH, SKColorType.Gray8, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(dst);
        using var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true };
        canvas.Clear(SKColors.White);
        canvas.DrawBitmap(
            input,
            new SKRect((float)sx, (float)sy, (float)(sx + sw), (float)(sy + sh)),
            new SKRect(0, 0, targetW, targetH),
            paint
        );
        return dst;
    }

    private static SKRect ComputeContainDestRect(int srcW, int srcH, int targetW, int targetH, double panX, double panY, double zoom)
    {
        double z = Math.Clamp(zoom, 1.0, 3.0);
        double scale = Math.Min((targetW - 24.0) / srcW, (targetH - 24.0) / srcH) * z;
        float nw = Math.Max(1f, (float)(srcW * scale));
        float nh = Math.Max(1f, (float)(srcH * scale));
        double availX = targetW - nw;
        double availY = targetH - nh;
        float dx = availX < 0
            ? (float)((availX / 2.0) * (1.0 - Math.Clamp(panX, -1.0, 1.0)))
            : (float)((availX / 2.0) * (1.0 + Math.Clamp(panX, -1.0, 1.0)));
        float dy = availY < 0
            ? (float)((availY / 2.0) * (1.0 - Math.Clamp(panY, -1.0, 1.0)))
            : (float)((availY / 2.0) * (1.0 + Math.Clamp(panY, -1.0, 1.0)));
        return new SKRect(dx, dy, dx + nw, dy + nh);
    }

    public static SKBitmap RenderFastAdjustFrame(
        SKBitmap src,
        int width,
        int height,
        string fit,
        double panX,
        double panY,
        double zoom,
        bool invert)
    {
        using var graySrc = src.ColorType == SKColorType.Gray8 ? null : ToGray8(src);
        SKBitmap input = graySrc ?? src;

        SKBitmap frame;
        if (fit == "contain")
        {
            frame = new SKBitmap(width, height, SKColorType.Gray8, SKAlphaType.Opaque);
            using var canvas = new SKCanvas(frame);
            using var paint = new SKPaint { FilterQuality = SKFilterQuality.Medium, IsAntialias = true };
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(input, ComputeContainDestRect(input.Width, input.Height, width, height, panX, panY, zoom), paint);
        }
        else
        {
            frame = FitCoverGray(input, width, height, panX, panY, zoom);
        }

        if (invert)
        {
            byte[] px = CopyGrayRowBytes(frame);
            frame.Dispose();
            for (int i = 0; i < px.Length; i++) px[i] = (byte)(255 - px[i]);
            return FromGrayRowBytes(width, height, px);
        }
        return frame;
    }

    private static byte[] CopyGrayRowBytes(SKBitmap gray)
    {
        int w = gray.Width;
        int h = gray.Height;
        var outBytes = new byte[w * h];
        IntPtr ptr = gray.GetPixels();
        int rowBytes = gray.RowBytes;
        for (int y = 0; y < h; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(ptr + y * rowBytes, outBytes, y * w, w);
        }
        return outBytes;
    }

    private static SKBitmap FromGrayRowBytes(int w, int h, byte[] pixels)
    {
        var bmp = new SKBitmap(w, h, SKColorType.Gray8, SKAlphaType.Opaque);
        IntPtr ptr = bmp.GetPixels();
        int rowBytes = bmp.RowBytes;
        for (int y = 0; y < h; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(pixels, y * w, ptr + y * rowBytes, w);
        }
        return bmp;
    }

    public static byte[] SmartDither1Bit(byte[] grayPixels, int w, int h)
    {
        var work = new float[w * h];
        for (int i = 0; i < work.Length; i++) work[i] = grayPixels[i];

        var bw = new byte[w * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            bool ltr = (y & 1) == 0;
            int dir = ltr ? 1 : -1;
            for (int step = 0; step < w; step++)
            {
                int x = ltr ? step : (w - 1 - step);
                int idx = row + x;
                byte orig = grayPixels[idx];
                byte newPx;
                float err;

                if (orig <= 28)
                {
                    newPx = 0;
                    err = (work[idx] - 0f) * 0.25f;
                }
                else if (orig >= 236)
                {
                    newPx = 255;
                    err = (work[idx] - 255f) * 0.25f;
                }
                else
                {
                    newPx = work[idx] >= 128f ? (byte)255 : (byte)0;
                    err = work[idx] - newPx;
                }

                bw[idx] = newPx;
                float e = err * (1f / 8f);
                int x1 = x + dir;
                int x2 = x + 2 * dir;
                int xm1 = x - dir;
                if ((uint)x1 < (uint)w) work[row + x1] += e;
                if ((uint)x2 < (uint)w) work[row + x2] += e;
                if (y + 1 < h)
                {
                    int r1 = (y + 1) * w;
                    if ((uint)xm1 < (uint)w) work[r1 + xm1] += e;
                    work[r1 + x] += e;
                    if ((uint)x1 < (uint)w) work[r1 + x1] += e;
                }
                if (y + 2 < h)
                {
                    work[(y + 2) * w + x] += e;
                }
            }
        }
        return bw;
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
                {
                    packed[dstRow + (x >> 3)] |= (byte)(0x80 >> (x & 7));
                }
            }
        }
        return packed;
    }

    private static SKBitmap Unpack1BitMsb(ReadOnlySpan<byte> payload, int w, int h, int stride)
    {
        var pixels = new byte[w * h];
        for (int y = 0; y < h; y++)
        {
            int srcRow = y * stride;
            int dstRow = y * w;
            for (int x = 0; x < w; x++)
            {
                bool white = (payload[srcRow + (x >> 3)] & (0x80 >> (x & 7))) != 0;
                pixels[dstRow + x] = white ? (byte)255 : (byte)0;
            }
        }
        return FromGrayRowBytes(w, h, pixels);
    }

    // --- LITE Thumbnail Codec (128x192 = 3176 B, 252x380 = 12264 B) ---

    public static SKBitmap DecodeLiteThumb(byte[] data)
    {
        if (data.Length < 105 || data[0] != (byte)'L' || data[1] != (byte)'I' || data[2] != (byte)'T' || data[3] != (byte)'E')
            throw new InvalidDataException("Invalid LITE thumbnail header");

        int width = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0x4C, 4));
        int height = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0x50, 4));
        int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0x64, 4));
        int stride = payloadLen / height;
        return Unpack1BitMsb(data.AsSpan(104, payloadLen), width, height, stride);
    }

    public static byte[] EncodeLiteThumb(SKBitmap img, int width, int height, bool dither = true)
    {
        using SKBitmap fitted = FitCoverGray(img, width, height);
        byte[] gray = CopyGrayRowBytes(fitted);
        byte[] bw;
        if (dither)
        {
            bw = SmartDither1Bit(gray, width, height);
        }
        else
        {
            bw = new byte[gray.Length];
            for (int i = 0; i < gray.Length; i++) bw[i] = gray[i] >= 128 ? (byte)255 : (byte)0;
        }

        int stride = ((width + 31) / 32) * 4;
        byte[] payload = Pack1BitMsb(bw, width, height, stride);
        var outBytes = new byte[104 + payload.Length];
        Buffer.BlockCopy(LiteHdr104, 0, outBytes, 0, 104);
        BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(0x18, 4), (uint)(payload.Length + 72));
        BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(0x4C, 4), (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(0x50, 4), (uint)height);
        BinaryPrimitives.WriteUInt32LittleEndian(outBytes.AsSpan(0x64, 4), (uint)payload.Length);
        Buffer.BlockCopy(payload, 0, outBytes, 104, payload.Length);
        return outBytes;
    }

    // --- .opg (BLAG) Codec (502,864 bytes) ---

    public static OpgDecoded DecodeOpg(byte[] data)
    {
        if (data.Length < 0x17888 || Encoding.ASCII.GetString(data, 0x2C, 4) != "BLAG")
            throw new InvalidDataException("Invalid .opg (BLAG) header");

        var origBytes = new byte[480 * 800];
        Buffer.BlockCopy(data, 0x017840 + 72, origBytes, 0, origBytes.Length);
        SKBitmap origin = FromGrayRowBytes(480, 800, origBytes);
        SKBitmap middle = Unpack1BitMsb(data.AsSpan(0x075488 + 72, 12288), 256, 384, 32);
        SKBitmap small = Unpack1BitMsb(data.AsSpan(0x0784D0 + 72, 5808), 176, 264, 22);
        SKBitmap tiny = Unpack1BitMsb(data.AsSpan(0x079BC8 + 72, 3740), 132, 220, 17);

        string tailAscii = Encoding.ASCII.GetString(data, 0x07AB00, data.Length - 0x07AB00);
        Match md5M = Regex.Match(tailAscii, "[0-9a-f]{32}");
        Match uidM = Regex.Match(tailAscii, "urn:uuid:[0-9a-f-]{36}");

        return new OpgDecoded(
            origin,
            middle,
            small,
            tiny,
            md5M.Success ? md5M.Value : "",
            uidM.Success ? uidM.Value : ""
        );
    }

    private static byte[] Pack2BitPreview(byte[] gray480x800)
    {
        byte[] bw = SmartDither1Bit(gray480x800, 480, 800);
        var outBytes = new byte[96000];
        int o = 0;
        for (int i = 0; i < bw.Length; i += 4)
        {
            int c0 = bw[i] >= 128 ? 3 : 1;
            int c1 = bw[i + 1] >= 128 ? 3 : 1;
            int c2 = bw[i + 2] >= 128 ? 3 : 1;
            int c3 = bw[i + 3] >= 128 ? 3 : 1;
            outBytes[o++] = (byte)((c0 << 6) | (c1 << 4) | (c2 << 2) | c3);
        }
        return outBytes;
    }

    private static byte[] Pack1BitForOpg(SKBitmap originImg, int w, int h)
    {
        using SKBitmap fitted = FitCoverGray(originImg, w, h);
        byte[] gray = CopyGrayRowBytes(fitted);
        byte[] bw = SmartDither1Bit(gray, w, h);
        int stride = (w + 7) / 8;
        return Pack1BitMsb(bw, w, h, stride);
    }

    public static byte[] EncodeOpg(SKBitmap img, string? bookId = null)
    {
        using SKBitmap origin = FitCoverGray(img, 480, 800);
        byte[] originRaw = CopyGrayRowBytes(origin);
        byte[] prev2Bit = Pack2BitPreview(originRaw);
        byte[] midRaw = Pack1BitForOpg(origin, 256, 384);
        byte[] smallRaw = Pack1BitForOpg(origin, 176, 264);
        byte[] tinyRaw = Pack1BitForOpg(origin, 132, 220);

        string md5Hex = Convert.ToHexString(MD5.HashData(originRaw)).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(bookId) || !Regex.IsMatch(bookId, @"^urn:uuid:[0-9a-f-]{36}$"))
        {
            bookId = $"urn:uuid:{Guid.NewGuid():D}";
        }

        var tail = (byte[])OpgTail420.Clone();
        byte[] oldMd5 = Encoding.ASCII.GetBytes("c11b6578c4d15a09238dcdaf49d289f8");
        byte[] oldUid = Encoding.ASCII.GetBytes("urn:uuid:ea59574d-a378-48b3-8bf8-b4ba0829e1a4");
        int md5Pos = tail.AsSpan().IndexOf(oldMd5);
        int uidPos = tail.AsSpan().IndexOf(oldUid);
        Encoding.ASCII.GetBytes(md5Hex).CopyTo(tail, md5Pos);
        Encoding.ASCII.GetBytes(bookId).CopyTo(tail, uidPos);

        using var ms = new MemoryStream(OpgTotalSize);
        ms.Write(OpgHead256);
        ms.Write(prev2Bit);
        ms.Write(OpgMidDesc72);
        ms.Write(originRaw);
        ms.Write(OpgHdrMiddle72);
        ms.Write(midRaw);
        ms.Write(OpgHdrSmall72);
        ms.Write(smallRaw);
        ms.Write(OpgHdrTiny72);
        ms.Write(tinyRaw);
        ms.Write(tail);

        byte[] blob = ms.ToArray();
        if (blob.Length != OpgTotalSize)
            throw new InvalidOperationException($"Unexpected .opg size {blob.Length}");
        return blob;
    }

    // --- E-Ink Cover & Wallpaper Image Studio Processor ---

    private static void AutoContrastInPlace(byte[] pixels)
    {
        var hist = new int[256];
        foreach (byte p in pixels) hist[p]++;
        int total = pixels.Length;
        int cut = Math.Max(1, total / 200);
        int lo = 0, hi = 255, acc = 0;
        for (int i = 0; i < 256; i++)
        {
            acc += hist[i];
            if (acc >= cut) { lo = i; break; }
        }
        acc = 0;
        for (int i = 255; i >= 0; i--)
        {
            acc += hist[i];
            if (acc >= cut) { hi = i; break; }
        }
        if (hi <= lo) return;
        double scale = 255.0 / (hi - lo);
        for (int i = 0; i < pixels.Length; i++)
        {
            pixels[i] = (byte)Math.Clamp((int)((pixels[i] - lo) * scale), 0, 255);
        }
    }

    public static void SmartEinkGrayscaleInPlace(byte[] pixels, int width, int height)
    {
        var hist = new int[256];
        foreach (byte p in pixels) hist[p]++;
        int total = pixels.Length;
        int cut = Math.Max(1, total / 200);
        int lo = 0, hi = 255, acc = 0;
        for (int i = 0; i < 256; i++)
        {
            acc += hist[i];
            if (acc >= cut) { lo = i; break; }
        }
        acc = 0;
        for (int i = 255; i >= 0; i--)
        {
            acc += hist[i];
            if (acc >= cut) { hi = i; break; }
        }

        // Only expand black/white endpoints when tonal range is genuinely compressed;
        // preserve dark backgrounds (e.g. night/navy covers) and crisp whites without lifting gray noise.
        int adjLo = lo > 24 ? Math.Min(lo - 8, 48) : 0;
        int adjHi = hi < 232 ? Math.Max(hi + 4, 210) : 255;
        double span = Math.Max(1.0, adjHi - adjLo);

        for (int i = 0; i < total; i++)
        {
            double t = Math.Clamp((pixels[i] - adjLo) / span, 0.0, 1.0);
            double s = Math.Clamp(t - 0.055 * Math.Sin(2.0 * Math.PI * t), 0.0, 1.0);
            int v = (int)Math.Round(s * 255.0);
            if (v <= 14) v = 0;
            else if (v >= 246) v = 255;
            pixels[i] = (byte)v;
        }

        // Gentle 3x3 unsharp mask with noise threshold to keep typography sharp at 480x720
        if (width >= 3 && height >= 3)
        {
            var srcCopy = (byte[])pixels.Clone();
            const float amount = 0.45f;
            const int threshold = 6;
            for (int y = 1; y < height - 1; y++)
            {
                int row = y * width;
                for (int x = 1; x < width - 1; x++)
                {
                    int idx = row + x;
                    int blur = (
                        srcCopy[idx - width - 1] + 2 * srcCopy[idx - width] + srcCopy[idx - width + 1] +
                        2 * srcCopy[idx - 1] + 4 * srcCopy[idx] + 2 * srcCopy[idx + 1] +
                        srcCopy[idx + width - 1] + 2 * srcCopy[idx + width] + srcCopy[idx + width + 1] + 8
                    ) >> 4;
                    int diff = srcCopy[idx] - blur;
                    if (Math.Abs(diff) >= threshold)
                    {
                        pixels[idx] = (byte)Math.Clamp((int)Math.Round(srcCopy[idx] + amount * diff), 0, 255);
                    }
                }
            }
        }
    }

    public static SKBitmap? TrimSolidBorders(SKBitmap graySrc)
    {
        int w = graySrc.Width;
        int h = graySrc.Height;
        if (w < 32 || h < 32) return null;

        byte[] px = CopyGrayRowBytes(graySrc);

        static bool IsBorderValue(byte v) => v >= 240 || v <= 15;

        bool IsUniformRow(int y, byte refVal)
        {
            int row = y * w;
            int match = 0;
            int needed = (int)(w * 0.99);
            for (int x = 0; x < w; x++)
            {
                if (Math.Abs(px[row + x] - refVal) <= 14) match++;
            }
            return match >= needed;
        }

        bool IsUniformCol(int x, int y0, int y1, byte refVal)
        {
            int span = y1 - y0 + 1;
            int match = 0;
            int needed = (int)(span * 0.99);
            for (int y = y0; y <= y1; y++)
            {
                if (Math.Abs(px[y * w + x] - refVal) <= 14) match++;
            }
            return match >= needed;
        }

        byte topRef = px[w / 2];
        byte botRef = px[(h - 1) * w + (w / 2)];
        byte leftRef = px[(h / 2) * w];
        byte rightRef = px[(h / 2) * w + (w - 1)];

        int top = 0;
        while (IsBorderValue(topRef) && top < h / 2 && IsUniformRow(top, topRef)) top++;

        int bottom = h - 1;
        while (IsBorderValue(botRef) && bottom > top && (h - 1 - bottom) < h / 2 && IsUniformRow(bottom, botRef)) bottom--;

        int left = 0;
        while (IsBorderValue(leftRef) && left < w / 2 && IsUniformCol(left, top, bottom, leftRef)) left++;

        int right = w - 1;
        while (IsBorderValue(rightRef) && right > left && (w - 1 - right) < w / 2 && IsUniformCol(right, top, bottom, rightRef)) right--;

        int newW = right - left + 1;
        int newH = bottom - top + 1;

        if (top <= 2 && bottom >= h - 3 && left <= 2 && right >= w - 3) return null;
        if (newW < Math.Max(32, w / 4) || newH < Math.Max(32, h / 4)) return null;

        var cropped = new byte[newW * newH];
        for (int y = 0; y < newH; y++)
        {
            Buffer.BlockCopy(px, (top + y) * w + left, cropped, y * newW, newW);
        }
        return FromGrayRowBytes(newW, newH, cropped);
    }

    public static SKBitmap ProcessEinkImage(
        SKBitmap src,
        int width = 480,
        int height = 800,
        string fit = "cover",
        string style = "smart",
        bool invert = false,
        string title = "",
        string author = "",
        bool frame = false,
        bool autoTrimBorders = false,
        double panX = 0.0,
        double panY = 0.0,
        double zoom = 1.0)
    {
        using var graySrc = src.ColorType == SKColorType.Gray8 ? null : ToGray8(src);
        SKBitmap input = graySrc ?? src;
        using SKBitmap? trimmed = autoTrimBorders ? TrimSolidBorders(input) : null;
        if (trimmed is not null) input = trimmed;

        var fitted = new SKBitmap(width, height, SKColorType.Gray8, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(fitted))
        using (var paint = new SKPaint { FilterQuality = SKFilterQuality.High, IsAntialias = true })
        {
            canvas.Clear(SKColors.White);
            if (fit == "contain")
            {
                canvas.DrawBitmap(input, ComputeContainDestRect(input.Width, input.Height, width, height, panX, panY, zoom), paint);
            }
            else
            {
                using SKBitmap cov = FitCoverGray(input, width, height, panX, panY, zoom);
                canvas.DrawBitmap(cov, 0, 0);
            }
        }

        byte[] px = CopyGrayRowBytes(fitted);
        fitted.Dispose();

        if (invert)
        {
            for (int i = 0; i < px.Length; i++) px[i] = (byte)(255 - px[i]);
        }

        if (style == "lineart")
        {
            for (int i = 0; i < px.Length; i++) px[i] = EinkLut[px[i]];
        }
        else if (style == "dither")
        {
            SmartEinkGrayscaleInPlace(px, width, height);
            px = SmartDither1Bit(px, width, height);
        }
        else if (style == "grayscale")
        {
            AutoContrastInPlace(px);
        }
        else
        {
            SmartEinkGrayscaleInPlace(px, width, height);
        }

        SKBitmap result = FromGrayRowBytes(width, height, px);

        if (frame || !string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(author))
        {
            using var canvas = new SKCanvas(result);
            if (frame)
            {
                using var pOuter = new SKPaint { Color = new SKColor(20, 20, 20), Style = SKPaintStyle.Stroke, StrokeWidth = 2 };
                using var pInner = new SKPaint { Color = new SKColor(95, 95, 95), Style = SKPaintStyle.Stroke, StrokeWidth = 1 };
                canvas.DrawRect(14, 14, width - 29, height - 29, pOuter);
                canvas.DrawRect(20, 20, width - 41, height - 41, pInner);
            }

            if (!string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(author))
            {
                bool hasT = !string.IsNullOrWhiteSpace(title);
                bool hasA = !string.IsNullOrWhiteSpace(author);
                float bannerH = (hasT && hasA) ? 144f : 104f;
                float yTop = height - bannerH;
                using var bgPaint = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
                using var rulePaint = new SKPaint { Color = new SKColor(30, 30, 30), StrokeWidth = 2 };
                canvas.DrawRect(0, yTop, width, bannerH, bgPaint);
                canvas.DrawLine(28, yTop, width - 28, yTop, rulePaint);

                float y = yTop + 44f;
                if (hasT)
                {
                    string tDisp = title.Trim();
                    if (tDisp.Length > 32) tDisp = tDisp[..32];
                    using var tf = ResolveSerifTypeface(SKFontStyleWeight.Bold, SKFontStyleSlant.Upright);
                    using var tp = new SKPaint { Typeface = tf, TextSize = 25, Color = new SKColor(15, 15, 15), IsAntialias = true, TextAlign = SKTextAlign.Center };
                    canvas.DrawText(tDisp, width / 2f, y, tp);
                    y += 38f;
                }
                if (hasA)
                {
                    string aDisp = author.Trim();
                    if (aDisp.Length > 40) aDisp = aDisp[..40];
                    using var af = ResolveSerifTypeface(SKFontStyleWeight.Normal, SKFontStyleSlant.Italic);
                    using var ap = new SKPaint { Typeface = af, TextSize = 18, Color = new SKColor(65, 65, 65), IsAntialias = true, TextAlign = SKTextAlign.Center };
                    canvas.DrawText(aDisp, width / 2f, y, ap);
                }
            }
        }

        return result;
    }

    // --- EPUB Metadata, Cover Replacement, and Picco Optimizer ---

    private static string PosixJoin(string dir, string rel)
    {
        if (string.IsNullOrEmpty(dir)) return rel;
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

    private static string FindOpfPath(ZipArchive zip)
    {
        ZipArchiveEntry cont = zip.GetEntry("META-INF/container.xml")
            ?? throw new InvalidDataException("Missing META-INF/container.xml");
        using Stream s = cont.Open();
        XDocument doc = XDocument.Load(s);
        XNamespace ns = "urn:oasis:names:tc:opendocument:xmlns:container";
        XElement? rf = doc.Descendants(ns + "rootfile").FirstOrDefault();
        return rf?.Attribute("full-path")?.Value
            ?? throw new InvalidDataException("Missing rootfile in container.xml");
    }

    public static EpubMetaResult ReadEpubMeta(string epubPath)
    {
        using var zip = ZipFile.OpenRead(epubPath);
        string opfPath = FindOpfPath(zip);
        int slash = opfPath.LastIndexOf('/');
        string opfDir = slash >= 0 ? opfPath[..slash] : "";

        XDocument opf;
        using (Stream s = zip.GetEntry(opfPath)!.Open())
            opf = XDocument.Load(s);

        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        XNamespace opfNs = "http://www.idpf.org/2007/opf";

        string title = (opf.Descendants(dc + "title").FirstOrDefault()?.Value ?? "").Trim();
        string author = (opf.Descendants(dc + "creator").FirstOrDefault()?.Value ?? "").Trim();
        var idValues = opf.Descendants(dc + "identifier").Select(e => (e.Value ?? "").Trim()).Where(v => v.Length > 0).ToList();
        string uid = idValues.FirstOrDefault() ?? "";
        string isbn = ExtractIsbn(idValues);
        var subjects = opf.Descendants(dc + "subject")
            .SelectMany(e => (e.Value ?? "").Split(new[] { ';', '/' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToList();

        var manifest = opf.Descendants(opfNs + "item").ToList();
        string? coverId = opf.Descendants(opfNs + "meta")
            .FirstOrDefault(m => m.Attribute("name")?.Value == "cover")
            ?.Attribute("content")?.Value;

        string? coverHref = null;
        foreach (XElement it in manifest)
        {
            string props = it.Attribute("properties")?.Value ?? "";
            if (props.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("cover-image"))
            {
                coverHref = it.Attribute("href")?.Value;
                break;
            }
            if (coverId is not null && it.Attribute("id")?.Value == coverId)
            {
                coverHref = it.Attribute("href")?.Value;
                break;
            }
        }
        if (coverHref is null)
        {
            foreach (XElement it in manifest)
            {
                string mt = it.Attribute("media-type")?.Value ?? "";
                string idHref = (it.Attribute("id")?.Value ?? "") + (it.Attribute("href")?.Value ?? "");
                if (mt.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                    idHref.Contains("cover", StringComparison.OrdinalIgnoreCase))
                {
                    coverHref = it.Attribute("href")?.Value;
                    break;
                }
            }
        }

        if (coverHref is null)
        {
            // Fallback 4: first <img> / SVG <image> inside the first 2 spine XHTML files (e.g. Google Docs EPUBs)
            var idToHref = manifest
                .Where(it => it.Attribute("id")?.Value is not null && it.Attribute("href")?.Value is not null)
                .ToDictionary(it => it.Attribute("id")!.Value, it => it.Attribute("href")!.Value, StringComparer.Ordinal);

            foreach (XElement itemRef in opf.Descendants(opfNs + "itemref").Take(2))
            {
                string? idref = itemRef.Attribute("idref")?.Value;
                if (idref is null || !idToHref.TryGetValue(idref, out string? docRel)) continue;
                string docZipPath = PosixJoin(opfDir, Uri.UnescapeDataString(docRel));
                ZipArchiveEntry? docEntry = zip.GetEntry(docZipPath);
                if (docEntry is null) continue;
                string docText;
                using (var ds = docEntry.Open())
                using (var sr = new StreamReader(ds, Encoding.UTF8))
                    docText = sr.ReadToEnd();

                Match imgM = Regex.Match(
                    docText,
                    @"<(?:img|image)\b[^>]*(?:src|href|xlink:href)\s*=\s*[""']([^""']+)[""']",
                    RegexOptions.IgnoreCase
                );
                if (imgM.Success)
                {
                    int dsSlash = docZipPath.LastIndexOf('/');
                    string docDir = dsSlash >= 0 ? docZipPath[..dsSlash] : "";
                    string imgCand = PosixJoin(docDir, Uri.UnescapeDataString(imgM.Groups[1].Value));
                    if (zip.GetEntry(imgCand) is not null)
                    {
                        string? coverZip = imgCand;
                        using var ims = new MemoryStream();
                        using Stream ies = zip.GetEntry(coverZip)!.Open();
                        ies.CopyTo(ims);
                        return new EpubMetaResult(
                            string.IsNullOrEmpty(title) ? Path.GetFileNameWithoutExtension(epubPath) : title,
                            string.IsNullOrEmpty(author) ? "Unknown" : author,
                            uid,
                            opfPath,
                            coverZip,
                            ims.ToArray(),
                            isbn,
                            subjects
                        );
                    }
                }
            }

            // Fallback 5: first image item in manifest
            coverHref = manifest
                .FirstOrDefault(it => (it.Attribute("media-type")?.Value ?? "").StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                ?.Attribute("href")?.Value;
        }

        string? coverZipPath = null;
        byte[]? coverBytes = null;
        if (coverHref is not null)
        {
            string candidate = PosixJoin(opfDir, Uri.UnescapeDataString(coverHref));
            ZipArchiveEntry? entry = zip.GetEntry(candidate);
            if (entry is not null)
            {
                coverZipPath = candidate;
                using var ms = new MemoryStream();
                using Stream es = entry.Open();
                es.CopyTo(ms);
                coverBytes = ms.ToArray();
            }
        }

        return new EpubMetaResult(
            string.IsNullOrEmpty(title) ? Path.GetFileNameWithoutExtension(epubPath) : title,
            string.IsNullOrEmpty(author) ? "Unknown" : author,
            uid,
            opfPath,
            coverZipPath,
            coverBytes,
            isbn,
            subjects
        );
    }

    private static Dictionary<string, byte[]> ReadAllZipBytes(string zipPath)
    {
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var zip = ZipFile.OpenRead(zipPath);
        foreach (ZipArchiveEntry e in zip.Entries)
        {
            if (e.FullName.EndsWith('/')) continue;
            using var ms = new MemoryStream();
            using Stream s = e.Open();
            s.CopyTo(ms);
            map[e.FullName] = ms.ToArray();
        }
        return map;
    }

    private static void AtomicWriteEpub(string targetPath, Dictionary<string, byte[]> entries)
    {
        string dir = Path.GetDirectoryName(targetPath) ?? ".";
        string tmp = Path.Combine(dir, $".tmp_{Guid.NewGuid():N}.epub");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                byte[] mimeBytes = entries.TryGetValue("mimetype", out var mb)
                    ? mb
                    : Encoding.ASCII.GetBytes("application/epub+zip");
                ZipArchiveEntry me = zip.CreateEntry("mimetype", CompressionLevel.NoCompression);
                using (Stream ms = me.Open()) ms.Write(mimeBytes);

                foreach ((string name, byte[] data) in entries)
                {
                    if (name == "mimetype") continue;
                    ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                    using Stream es = entry.Open();
                    es.Write(data);
                }
            }
            File.Move(tmp, targetPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tmp)) File.Delete(tmp);
            throw;
        }
    }

    public static void UpdateEpubCoverAndMeta(string epubPath, SKBitmap? coverImg = null, string? title = null, string? author = null)
    {
        EpubMetaResult meta = ReadEpubMeta(epubPath);
        Dictionary<string, byte[]> rawMap = ReadAllZipBytes(epubPath);
        int slash = meta.OpfPath.LastIndexOf('/');
        string opfDir = slash >= 0 ? meta.OpfPath[..slash] : "";

        XDocument opf;
        using (var ms = new MemoryStream(rawMap[meta.OpfPath]))
            opf = XDocument.Load(ms);

        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        XNamespace opfNs = "http://www.idpf.org/2007/opf";
        XElement metadataEl = opf.Descendants(opfNs + "metadata").First();

        if (title is not null)
        {
            XElement? tEl = opf.Descendants(dc + "title").FirstOrDefault();
            if (tEl is null) { tEl = new XElement(dc + "title"); metadataEl.Add(tEl); }
            tEl.Value = title.Trim();
        }

        if (author is not null)
        {
            XElement? aEl = opf.Descendants(dc + "creator").FirstOrDefault();
            if (aEl is null) { aEl = new XElement(dc + "creator"); metadataEl.Add(aEl); }
            aEl.Value = author.Trim();
        }

        if (coverImg is not null)
        {
            string? targetPath = meta.CoverZipPath;
            if (targetPath is not null)
            {
                rawMap[targetPath] = targetPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                    ? ToPngBytes(coverImg)
                    : ToJpegBytes(coverImg, 90);
            }
            else
            {
                const string relHref = "images/picco_custom_cover.jpg";
                targetPath = PosixJoin(opfDir, relHref);
                rawMap[targetPath] = ToJpegBytes(coverImg, 90);

                XElement manifestEl = opf.Descendants(opfNs + "manifest").First();
                manifestEl.Add(new XElement(
                    opfNs + "item",
                    new XAttribute("id", "picco-cover-image"),
                    new XAttribute("href", relHref),
                    new XAttribute("media-type", "image/jpeg"),
                    new XAttribute("properties", "cover-image")
                ));

                XElement? covMeta = metadataEl.Elements(opfNs + "meta")
                    .FirstOrDefault(m => m.Attribute("name")?.Value == "cover");
                if (covMeta is null)
                {
                    metadataEl.Add(new XElement(opfNs + "meta", new XAttribute("name", "cover"), new XAttribute("content", "picco-cover-image")));
                }
                else
                {
                    covMeta.SetAttributeValue("content", "picco-cover-image");
                }
            }
        }

        using (var outMs = new MemoryStream())
        {
            opf.Save(outMs);
            rawMap[meta.OpfPath] = outMs.ToArray();
        }

        AtomicWriteEpub(epubPath, rawMap);
    }

    private const string PiccoOverrideCss = """

        /* BOOX Picco 3.97-inch (480x800) E-Ink Optimizer Overrides */
        html, body {
          text-align: left !important;
          line-height: 1.38 !important;
        }
        p, li, div, blockquote {
          text-align: left !important;
        }
        img, svg {
          max-width: 100% !important;
          height: auto !important;
        }
        """;

    public static PiccoOptimizeStats OptimizeEpubForPicco(string srcEpub, string dstEpub, PiccoOptimizeOptions opts)
    {
        long origBytes = new FileInfo(srcEpub).Length;
        EpubMetaResult meta = ReadEpubMeta(srcEpub);
        Dictionary<string, byte[]> rawMap = ReadAllZipBytes(srcEpub);
        int imgsOpt = 0;

        if (opts.OptimizeImages)
        {
            foreach (string name in rawMap.Keys.ToList())
            {
                string ext = Path.GetExtension(name).ToLowerInvariant();
                if (ext is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp")) continue;
                try
                {
                    using SKBitmap? bmp = SKBitmap.Decode(rawMap[name]);
                    if (bmp is null) continue;

                    if (name == meta.CoverZipPath)
                    {
                        using SKBitmap cov = ProcessEinkImage(bmp, 480, 720, fit: "contain", style: "grayscale");
                        rawMap[name] = ext == ".png" ? ToPngBytes(cov) : ToJpegBytes(cov, 88);
                        imgsOpt++;
                    }
                    else
                    {
                        double scale = Math.Min(460.0 / bmp.Width, 640.0 / bmp.Height);
                        using SKBitmap gray = ToGray8(bmp);
                        SKBitmap resized = gray;
                        SKBitmap? tempResized = null;
                        if (scale < 1.0)
                        {
                            int nw = Math.Max(1, (int)Math.Round(gray.Width * scale));
                            int nh = Math.Max(1, (int)Math.Round(gray.Height * scale));
                            tempResized = gray.Resize(new SKImageInfo(nw, nh, SKColorType.Gray8, SKAlphaType.Opaque), SKFilterQuality.High);
                            if (tempResized is not null) resized = tempResized;
                        }
                        byte[] encoded = (ext is ".jpg" or ".jpeg") ? ToJpegBytes(resized, 85) : ToPngBytes(resized);
                        tempResized?.Dispose();
                        if (encoded.Length < rawMap[name].Length || scale < 1.0 || ext is ".webp" or ".bmp")
                        {
                            rawMap[name] = encoded;
                            imgsOpt++;
                        }
                    }
                }
                catch
                {
                    // Skip unreadable image
                }
            }
        }

        if (opts.OptimizeCss)
        {
            foreach (string name in rawMap.Keys.ToList())
            {
                if (!name.EndsWith(".css", StringComparison.OrdinalIgnoreCase)) continue;
                string css = Encoding.UTF8.GetString(rawMap[name]);
                if (!css.Contains("BOOX Picco", StringComparison.Ordinal))
                {
                    rawMap[name] = Encoding.UTF8.GetBytes(css + PiccoOverrideCss);
                }
            }
        }

        if (opts.StripToc)
        {
            XDocument opf;
            using (var ms = new MemoryStream(rawMap[meta.OpfPath]))
                opf = XDocument.Load(ms);
            XNamespace opfNs = "http://www.idpf.org/2007/opf";

            var tocIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (XElement it in opf.Descendants(opfNs + "item"))
            {
                string href = (it.Attribute("href")?.Value ?? "").ToLowerInvariant();
                string id = it.Attribute("id")?.Value ?? "";
                string props = it.Attribute("properties")?.Value ?? "";
                if (!props.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("nav") &&
                    (href.Contains("toc") || href.Contains("contents")) &&
                    (href.EndsWith(".xhtml") || href.EndsWith(".html")))
                {
                    tocIds.Add(id);
                }
            }

            foreach (XElement iref in opf.Descendants(opfNs + "itemref").ToList())
            {
                if (tocIds.Contains(iref.Attribute("idref")?.Value ?? "")) iref.Remove();
            }
            foreach (XElement gref in opf.Descendants(opfNs + "reference").ToList())
            {
                if (gref.Attribute("type")?.Value == "toc") gref.Remove();
            }

            using var outMs = new MemoryStream();
            opf.Save(outMs);
            rawMap[meta.OpfPath] = outMs.ToArray();
        }

        AtomicWriteEpub(dstEpub, rawMap);
        return new PiccoOptimizeStats(origBytes, new FileInfo(dstEpub).Length, imgsOpt);
    }

    // --- Native .opub (BFPE FlatBuffer) Cover Reader & In-Place Patcher ---

    private sealed record OpubResEntry(int Offset, int Length, int Width, int Height, int DataLen, byte BppFlag);

    private static List<OpubResEntry> ReadOpubCoverResources(byte[] data)
    {
        var list = new List<OpubResEntry>();
        if (data.Length < 0x64 || Encoding.ASCII.GetString(data, 0x2C, 4) != "BFPE")
            return list;

        int tblOff = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0x50, 4));
        int tblLen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0x54, 4));
        if (tblOff <= 0 || tblLen <= 0 || tblOff + tblLen > data.Length)
            return list;

        int count = tblLen / 8;
        for (int i = 0; i < count; i++)
        {
            int off = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(tblOff + i * 8, 4));
            int len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(tblOff + i * 8 + 4, 4));
            if (off <= 0 || len < 72 || off + len > data.Length) continue;

            int w = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(off + 0x2C, 4));
            int h = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(off + 0x30, 4));
            int dlen = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(off + 0x44, 4));
            byte bppFlag = data[off + 0x26];
            if (w >= 120 && h >= 160 && dlen > 0 && off + 72 + dlen <= data.Length)
            {
                list.Add(new OpubResEntry(off, len, w, h, dlen, bppFlag));
            }
        }
        return list;
    }

    private static List<OpubResEntry> ReadOpubCoverResources(FileStream fs, bool stopAtFirst = false)
    {
        var list = new List<OpubResEntry>();
        if (fs.Length < 0x64)
            return list;

        fs.Seek(0, SeekOrigin.Begin);
        byte[] hdr = new byte[0x64];
        fs.ReadExactly(hdr);
        if (Encoding.ASCII.GetString(hdr, 0x2C, 4) != "BFPE")
            return list;

        int tblOff = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(0x50, 4));
        int tblLen = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(0x54, 4));
        if (tblOff <= 0 || tblLen < 8 || tblLen > 8 * 1024 * 1024 || (long)tblOff + tblLen > fs.Length)
            return list;

        fs.Seek(tblOff, SeekOrigin.Begin);
        byte[] tblBytes = new byte[tblLen];
        fs.ReadExactly(tblBytes);

        byte[] resHdr = new byte[72];
        int count = tblLen / 8;
        for (int i = 0; i < count; i++)
        {
            int off = BinaryPrimitives.ReadInt32LittleEndian(tblBytes.AsSpan(i * 8, 4));
            int len = BinaryPrimitives.ReadInt32LittleEndian(tblBytes.AsSpan(i * 8 + 4, 4));
            if (off <= 0 || len < 72 || (long)off + len > fs.Length) continue;

            fs.Seek(off, SeekOrigin.Begin);
            fs.ReadExactly(resHdr);

            int w = BinaryPrimitives.ReadInt32LittleEndian(resHdr.AsSpan(0x2C, 4));
            int h = BinaryPrimitives.ReadInt32LittleEndian(resHdr.AsSpan(0x30, 4));
            int dlen = BinaryPrimitives.ReadInt32LittleEndian(resHdr.AsSpan(0x44, 4));
            byte bppFlag = resHdr[0x26];
            if (w >= 120 && h >= 160 && dlen > 0 && (long)off + 72 + dlen <= fs.Length)
            {
                list.Add(new OpubResEntry(off, len, w, h, dlen, bppFlag));
                if (stopAtFirst)
                    return list;
            }
        }
        return list;
    }

    public static bool HasOpubCover(string opubPath)
    {
        try
        {
            using var fs = new FileStream(opubPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return ReadOpubCoverResources(fs, stopAtFirst: true).Count > 0;
        }
        catch
        {
            return false;
        }
    }

    public static SKBitmap? ReadOpubCover(string opubPath)
    {
        using var fs = new FileStream(opubPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        List<OpubResEntry> entries = ReadOpubCoverResources(fs, stopAtFirst: false);
        if (entries.Count == 0) return null;

        // Prefer largest 8-bit grayscale cover resource, then largest 1-bit cover resource
        OpubResEntry? best = entries
            .OrderByDescending(e => (e.BppFlag == 4 && e.DataLen == e.Width * e.Height) ? 1 : 0)
            .ThenByDescending(e => e.Width * e.Height)
            .FirstOrDefault();
        if (best is null || best.DataLen <= 0 || best.DataLen > 16 * 1024 * 1024) return null;

        fs.Seek(best.Offset + 72L, SeekOrigin.Begin);
        byte[] payload = new byte[best.DataLen];
        fs.ReadExactly(payload);

        if (best.BppFlag == 4 && best.DataLen == best.Width * best.Height)
        {
            return FromGrayRowBytes(best.Width, best.Height, payload);
        }
        if (best.DataLen % best.Height == 0)
        {
            int stride = best.DataLen / best.Height;
            return Unpack1BitMsb(payload, best.Width, best.Height, stride);
        }
        return null;
    }

    public static bool PatchOpubCoverInPlace(string opubPath, SKBitmap newCover)
    {
        byte[] data = File.ReadAllBytes(opubPath);
        List<OpubResEntry> entries = ReadOpubCoverResources(data);
        if (entries.Count == 0) return false;

        bool patchedAny = false;
        foreach (OpubResEntry e in entries)
        {
            if (e.BppFlag == 4 && e.DataLen == e.Width * e.Height)
            {
                using SKBitmap fitted = FitCoverGray(newCover, e.Width, e.Height);
                byte[] gray = CopyGrayRowBytes(fitted);
                Buffer.BlockCopy(gray, 0, data, e.Offset + 72, e.DataLen);
                patchedAny = true;
            }
            else if (e.DataLen % e.Height == 0)
            {
                int stride = e.DataLen / e.Height;
                using SKBitmap fitted = FitCoverGray(newCover, e.Width, e.Height);
                byte[] bw = SmartDither1Bit(CopyGrayRowBytes(fitted), e.Width, e.Height);
                byte[] packed = Pack1BitMsb(bw, e.Width, e.Height, stride);
                if (packed.Length == e.DataLen)
                {
                    Buffer.BlockCopy(packed, 0, data, e.Offset + 72, e.DataLen);
                    patchedAny = true;
                }
            }
        }
        if (patchedAny)
        {
            File.WriteAllBytes(opubPath, data);
        }
        return patchedAny;
    }

    // --- Multi-Source Cover Search (Open Library + Apple Books) ---

    public static async Task<List<OpenLibraryCoverHit>> SearchOpenLibraryCoversAsync(string query, int limit = 12, CancellationToken ct = default)
    {
        string q = query.Trim();
        if (string.IsNullOrEmpty(q)) return new List<OpenLibraryCoverHit>();
        string url = $"https://openlibrary.org/search.json?q={Uri.EscapeDataString(q)}&limit={Math.Clamp(limit * 2, 1, 30)}&fields=title,author_name,first_publish_year,cover_i";
        string json = await Http.GetStringAsync(url, ct);
        using JsonDocument doc = JsonDocument.Parse(json);

        var hits = new List<OpenLibraryCoverHit>();
        var seen = new HashSet<int>();
        if (doc.RootElement.TryGetProperty("docs", out JsonElement docsEl))
        {
            foreach (JsonElement d in docsEl.EnumerateArray())
            {
                if (!d.TryGetProperty("cover_i", out JsonElement cidEl) || cidEl.ValueKind != JsonValueKind.Number) continue;
                int cid = cidEl.GetInt32();
                if (cid <= 0 || !seen.Add(cid)) continue;

                string title = d.TryGetProperty("title", out JsonElement tEl) ? (tEl.GetString() ?? "Untitled") : "Untitled";
                string author = "Unknown";
                if (d.TryGetProperty("author_name", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.Array && aEl.GetArrayLength() > 0)
                    author = aEl[0].GetString() ?? "Unknown";
                string year = d.TryGetProperty("first_publish_year", out JsonElement yEl) && yEl.ValueKind == JsonValueKind.Number
                    ? yEl.GetInt32().ToString()
                    : "";

                hits.Add(new OpenLibraryCoverHit(
                    title,
                    author,
                    year,
                    cid,
                    $"https://covers.openlibrary.org/b/id/{cid}-M.jpg",
                    $"https://covers.openlibrary.org/b/id/{cid}-L.jpg"
                ));
                if (hits.Count >= limit) break;
            }
        }
        return hits;
    }

    public static async Task<List<CoverSearchHit>> SearchAppleBooksCoversAsync(string query, int limit = 12, CancellationToken ct = default)
    {
        string q = query.Trim();
        if (string.IsNullOrEmpty(q)) return new List<CoverSearchHit>();
        string url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(q)}&media=ebook&limit={Math.Clamp(limit * 2, 1, 30)}";
        string json = await Http.GetStringAsync(url, ct);
        using JsonDocument doc = JsonDocument.Parse(json);

        var hits = new List<CoverSearchHit>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (doc.RootElement.TryGetProperty("results", out JsonElement resEl))
        {
            foreach (JsonElement item in resEl.EnumerateArray())
            {
                string art = item.TryGetProperty("artworkUrl100", out JsonElement artEl) ? (artEl.GetString() ?? "") : "";
                if (string.IsNullOrWhiteSpace(art) || !seenUrls.Add(art)) continue;

                string title = item.TryGetProperty("trackName", out JsonElement tEl) ? (tEl.GetString() ?? "Untitled") : "Untitled";
                string author = item.TryGetProperty("artistName", out JsonElement aEl) ? (aEl.GetString() ?? "Unknown") : "Unknown";
                string year = "";
                if (item.TryGetProperty("releaseDate", out JsonElement rdEl) && rdEl.GetString() is string rd && rd.Length >= 4)
                    year = rd[..4];

                string thumb = art.Replace("100x100bb", "200x300bb", StringComparison.OrdinalIgnoreCase);
                string full = art.Replace("100x100bb", "600x900bb", StringComparison.OrdinalIgnoreCase);
                hits.Add(new CoverSearchHit(title, author, year, "Apple Books", thumb, full));
                if (hits.Count >= limit) break;
            }
        }
        return hits;
    }

    public static async Task<List<CoverSearchHit>> SearchCoversAsync(string query, string source = "auto", int limit = 12, CancellationToken ct = default)
    {
        string mode = (source ?? "auto").Trim().ToLowerInvariant();
        if (mode == "applebooks")
        {
            return await SearchAppleBooksCoversAsync(query, limit, ct);
        }

        if (mode == "openlibrary")
        {
            var ol = await SearchOpenLibraryCoversAsync(query, limit, ct);
            return ol.Select(h => new CoverSearchHit(h.Title, h.Author, h.Year, "Open Library", h.ThumbUrl, h.FullUrl + "?default=false")).ToList();
        }

        // Auto: Open Library first, then Apple Books if fewer than minHits or Open Library fails
        var results = new List<CoverSearchHit>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var ol = await SearchOpenLibraryCoversAsync(query, limit, ct);
            foreach (OpenLibraryCoverHit h in ol)
            {
                string full = h.FullUrl + "?default=false";
                if (seenUrls.Add(full))
                    results.Add(new CoverSearchHit(h.Title, h.Author, h.Year, "Open Library", h.ThumbUrl, full));
            }
        }
        catch when (!ct.IsCancellationRequested)
        {
            // Fall back cleanly to Apple Books if Open Library is unreachable/throttled
        }

        if (results.Count < Math.Min(4, limit) && !ct.IsCancellationRequested)
        {
            try
            {
                var ab = await SearchAppleBooksCoversAsync(query, limit - results.Count, ct);
                foreach (CoverSearchHit h in ab)
                {
                    if (seenUrls.Add(h.FullUrl))
                        results.Add(h);
                    if (results.Count >= limit) break;
                }
            }
            catch when (results.Count > 0)
            {
                // Return Open Library hits if Apple Books fails
            }
        }
        return results;
    }

    public static async Task<SKBitmap> FetchCoverBitmapAsync(CoverSearchHit hit, CancellationToken ct = default)
    {
        byte[] bytes = await Http.GetByteArrayAsync(hit.FullUrl, ct);
        return SKBitmap.Decode(bytes) ?? throw new InvalidDataException($"Failed to decode cover image from {hit.Source}");
    }

    public static async Task<SKBitmap> FetchOpenLibraryImageAsync(int coverId, CancellationToken ct = default)
    {
        if (coverId <= 0) throw new ArgumentOutOfRangeException(nameof(coverId));
        byte[] bytes = await Http.GetByteArrayAsync($"https://covers.openlibrary.org/b/id/{coverId}-L.jpg?default=false", ct);
        return SKBitmap.Decode(bytes) ?? throw new InvalidDataException("Failed to decode Open Library image");
    }

    public static async Task<SKBitmap?> TryFetchBytesImageAsync(string url, CancellationToken ct = default)
    {
        byte[] bytes = await Http.GetByteArrayAsync(url, ct);
        return SKBitmap.Decode(bytes);
    }

    // --- Book Metadata Auto-Suggest (ISBN + Multi-Source + Word-Boundary Dewey Classifier) ---

    public static string ExtractIsbn(IEnumerable<string> candidates)
    {
        string isbn10Fallback = "";
        foreach (string raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string cleaned = Regex.Replace(raw.ToUpperInvariant(), @"[\s\-]+", "");
            Match m13 = Regex.Match(cleaned, @"(?<!\d)(97[89]\d{10})(?!\d)");
            if (m13.Success) return m13.Groups[1].Value;
            if (string.IsNullOrEmpty(isbn10Fallback))
            {
                // Require either explicit "ISBN" prefix or standalone 10-char ISBN token to avoid matching UUID segments
                if (raw.Contains("isbn", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(cleaned, @"^\d{9}[\dX]$"))
                {
                    Match m10 = Regex.Match(cleaned, @"(?<!\d)(\d{9}[\dX])(?!\d)");
                    if (m10.Success) isbn10Fallback = m10.Groups[1].Value;
                }
            }
        }
        return isbn10Fallback;
    }

    public static (string CleanTitle, string ShortTitle) CleanSearchTitle(string? rawTitle, string? rawAuthor = null)
    {
        string t = (rawTitle ?? "").Trim();
        if (t.StartsWith("BW ", StringComparison.OrdinalIgnoreCase))
            t = t[3..].Trim();
        t = t.Replace('_', ' ');
        // Strip bracketed/parenthesized release or edition noise like [EPUB], (2nd Edition), (Vintage)
        t = Regex.Replace(t, @"\s*[\(\[](?:[^\]\)]*(?:ed\.?|edition|vol\.?|volume|epub|pdf|mobi|azw3?|opub|revised|unabridged|annotated|illustrated|classic|penguin|vintage|bantam|harper|modern library)[^\]\)]*)[\)\]]", " ", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"\s*\[[^\]]*\]", " ");

        string cleanAuthor = (rawAuthor ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(cleanAuthor) && !string.Equals(cleanAuthor, "Unknown", StringComparison.OrdinalIgnoreCase))
        {
            string suffix = $" - {cleanAuthor}";
            if (t.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                t = t[..^suffix.Length].Trim();
        }
        t = Regex.Replace(t, @"\s+", " ").Trim(' ', '-', '—', ':');

        string shortTitle = t;
        int sepIdx = t.IndexOf(':');
        if (sepIdx < 0) sepIdx = t.IndexOf(" — ", StringComparison.Ordinal);
        if (sepIdx < 0) sepIdx = t.IndexOf(" - ", StringComparison.Ordinal);
        if (sepIdx > 2)
        {
            string head = t[..sepIdx].Trim();
            if (head.Length >= 4) shortTitle = head;
        }
        return (t, shortTitle);
    }

    private static readonly HashSet<string> MatchStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "from", "into", "that", "this", "book", "edition", "vol", "volume"
    };

    private static HashSet<string> TokenizeForMatch(string? s)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(s)) return set;
        foreach (Match m in Regex.Matches(s.ToLowerInvariant(), @"[a-z0-9]+"))
        {
            string tok = m.Value;
            if (tok.Length <= 1 || MatchStopWords.Contains(tok)) continue;
            set.Add(tok);
        }
        return set;
    }

    public static double ScoreBookMatch(string targetTitle, string targetAuthor, string candTitle, IEnumerable<string>? candAuthors)
    {
        var tToks = TokenizeForMatch(targetTitle);
        var cToks = TokenizeForMatch(candTitle);
        if (tToks.Count == 0 || cToks.Count == 0) return 0.0;

        int overlap = tToks.Count(cToks.Contains);
        double titleScore = (double)overlap / Math.Max(tToks.Count, 1);
        if (overlap == 0) return 0.0;

        // Slight penalty for wildly longer anthology/study-guide titles
        double lenRatio = (double)Math.Min(tToks.Count, cToks.Count) / Math.Max(tToks.Count, cToks.Count);
        double combined = titleScore * 0.72 + lenRatio * 0.13;

        string cleanAuthor = (targetAuthor ?? "").Trim();
        bool hasAuthor = !string.IsNullOrWhiteSpace(cleanAuthor) && !string.Equals(cleanAuthor, "Unknown", StringComparison.OrdinalIgnoreCase);
        if (hasAuthor && candAuthors is not null)
        {
            var aToks = TokenizeForMatch(cleanAuthor);
            var candAuthToks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string ca in candAuthors)
                foreach (string tok in TokenizeForMatch(ca))
                    candAuthToks.Add(tok);
            if (aToks.Count > 0 && candAuthToks.Count > 0)
            {
                int aOverlap = aToks.Count(candAuthToks.Contains);
                combined += 0.25 * ((double)aOverlap / aToks.Count);
                if (aOverlap == 0) combined *= 0.70;
            }
        }
        else
        {
            combined += titleScore * 0.15;
        }
        return Math.Clamp(combined, 0.0, 1.0);
    }

    public static string PickBestDdc(IEnumerable<string>? rawDdcs)
    {
        if (rawDdcs is null) return "";
        var normalized = rawDdcs
            .Select(DeweyDecimalCatalog.NormalizeDeweyCode)
            .Where(c => c.Length >= 3)
            .ToList();
        if (normalized.Count == 0) return "";

        // Drop low-signal meta-class 028 (Reading & use of other media) when real subject classes exist
        var filtered = normalized.Where(c => !c.StartsWith("028", StringComparison.Ordinal)).ToList();
        if (filtered.Count > 0) normalized = filtered;

        var winningClass = normalized
            .GroupBy(DeweyDecimalCatalog.GetClassCode)
            .Where(g => g.Key.Length == 3)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .FirstOrDefault();
        if (winningClass is null) return "";

        return winningClass
            .GroupBy(c => c, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ThenByDescending(g => g.Key.Length)
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .First()
            .Key;
    }

    // Checked BEFORE NonfictionKeywords so "Science fiction" never scores as Nonfiction via "science"
    private static readonly string[] CompoundFictionKeywords =
    {
        "science fiction", "sci-fi", "historical fiction", "fantasy fiction",
        "detective fiction", "mystery fiction", "political fiction", "political thriller",
        "legal thriller", "medical thriller", "psychological thriller", "crime fiction",
        "gothic fiction", "speculative fiction", "young adult fiction", "literary fiction",
        "short stories", "graphic novel", "comic books", "dystopian fiction", "alternate history",
        "urban fantasy", "dark fantasy", "epic fantasy", "space opera", "horror fiction"
    };

    private static readonly string[] FictionKeywords =
    {
        "fiction", "novel", "novels", "fantasy", "horror", "mystery", "thriller",
        "romance", "vampire", "vampires", "gothic", "satire", "humor", "humour",
        "literature", "literary", "detective", "suspense", "ghost", "drama", "poetry",
        "comics", "fable", "myth", "folklore", "anthology"
    };

    private static readonly string[] NonfictionKeywords =
    {
        "nonfiction", "non-fiction", "philosophy", "history", "science",
        "biography", "autobiography", "memoir", "psychology", "self-help", "business",
        "economics", "politics", "political", "sociology", "technology",
        "essays", "critical thinking", "game theory", "religion", "theology", "nature",
        "mathematics", "health", "medicine", "education", "engineering",
        "computer", "programming", "reference", "guide", "ethics", "logic", "leadership",
        "linguistics", "physics", "biology", "chemistry", "anthropology"
    };

    private static readonly string[] NoisySubjectTokens =
    {
        "accessible book", "protected daisy", "in library", "overdrive",
        "large type", "large print", "open library", "internet archive", "long now",
        "lending library", "bestseller", "new york times", "ebooks", "ebook",
        "reading level", "translations", "adapted", "history and criticism",
        "study and teaching", "juvenile", "century", "united states", "great britain",
        "england", "london", "new york", "france", "paris", "germany", "europe",
        "americans", "english literature", "american literature", "world war",
        "in literature", "in motion pictures", "pictorial works", "biography"
    };

    private static readonly HashSet<string> NoisyGenreExact = new(StringComparer.OrdinalIgnoreCase)
    {
        "fiction", "nonfiction", "non-fiction", "general", "english", "literature",
        "books", "novel", "novels", "audiobooks", "ebook", "ebooks", "juvenile fiction",
        "juvenile nonfiction", "ya", "adult", "contemporary", "modern", "american", "british"
    };

    private static readonly (string ClassCode, string[] Keywords, bool PrefixOnly)[] DeweyKeywordTable =
    {
        ("000", new[] { "computer", "computers", "programming", "software", "algorithm", "algorithms", "cyber", "cybersecurity", "information science", "data science", "artificial intelligence", "journalism", "library science" }, false),
        ("000", new[] { "encycloped" }, true),
        ("100", new[] { "philosophy", "psychology", "critical thinking", "logic", "ethics", "stoicism", "stoic", "mind", "cognitive", "self-help", "game theory", "consciousness", "epistemology", "metaphysics", "existentialism", "behavioral" }, false),
        ("200", new[] { "religion", "theology", "bible", "christianity", "christian", "islam", "judaism", "buddhism", "hinduism", "spirituality", "spiritual", "mythology" }, false),
        ("200", new[] { "buddhis", "mytholog" }, true),
        ("300", new[] { "politics", "political", "economics", "economic", "sociology", "law", "legal", "government", "finance", "business", "leadership", "education", "anthropology", "society", "capitalism", "media", "social science", "feminism", "democracy", "crime" }, false),
        ("400", new[] { "language", "linguistics", "grammar", "etymology", "dictionary", "rhetoric", "writing", "vocabulary", "semiotics" }, false),
        ("500", new[] { "science", "physics", "biology", "chemistry", "astronomy", "math", "mathematics", "evolution", "ecology", "nature", "geology", "quantum", "neuroscience", "genetics", "botany", "climate" }, false),
        ("600", new[] { "technology", "engineering", "medicine", "medical", "health", "nutrition", "cooking", "cookbook", "architecture", "design", "manufacturing", "gardening", "management", "agriculture", "fitness", "wellness" }, false),
        ("700", new[] { "art", "arts", "music", "film", "cinema", "photography", "theater", "theatre", "sports", "games", "comics", "graphic novel", "drawing", "painting", "sculpture", "dance" }, false),
        ("800", new[] { "fiction", "novel", "literature", "poetry", "drama", "humor", "humour", "satire", "comedy", "horror", "fantasy", "sci-fi", "science fiction", "mystery", "thriller", "romance", "vampire", "vampires", "gothic", "short stories", "tweets", "dril", "plays", "essays" }, false),
        ("900", new[] { "history", "historical", "biography", "autobiography", "memoir", "travel", "geography", "war", "ancient", "medieval", "empire", "civilization", "archaeology", "world war" }, false),
    };

    private static bool ContainsKeyword(string lowerText, string keyword, bool prefixOnly = false)
    {
        string pat = prefixOnly
            ? $@"(?<![a-z0-9]){Regex.Escape(keyword)}"
            : $@"(?<![a-z0-9]){Regex.Escape(keyword)}(?![a-z0-9])";
        return Regex.IsMatch(lowerText, pat, RegexOptions.CultureInvariant);
    }

    public static string InferDeweyCode(IEnumerable<string> rawSubjects, IEnumerable<string>? rawDdcs, string category, string title = "")
    {
        string bestDdc = PickBestDdc(rawDdcs);
        if (!string.IsNullOrEmpty(bestDdc))
            return bestDdc;

        var scores = new Dictionary<string, int>(StringComparer.Ordinal);
        void ScoreText(string text, int weight)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            string lower = text.ToLowerInvariant();
            if (NoisySubjectTokens.Any(n => lower.Contains(n, StringComparison.Ordinal))) return;
            foreach (var (cls, keys, prefixOnly) in DeweyKeywordTable)
            {
                foreach (string k in keys)
                {
                    if (ContainsKeyword(lower, k, prefixOnly))
                    {
                        scores[cls] = scores.TryGetValue(cls, out int prev) ? prev + weight : weight;
                        break;
                    }
                }
            }
        }

        ScoreText(title, 3);
        foreach (string s in rawSubjects)
            ScoreText(s, 2);

        if (scores.Count > 0)
        {
            return scores.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).First().Key;
        }

        if (string.Equals(category, "Fiction", StringComparison.OrdinalIgnoreCase))
            return "800";

        return "";
    }

    public static BookMetaSuggestion ClassifySubjects(IEnumerable<string> rawSubjects, IEnumerable<string>? rawDdcs = null, string titleHint = "")
    {
        // Split BISAC-style "Fiction / Science Fiction / General" tokens into atomic subjects
        var subjectList = rawSubjects
            .SelectMany(r => (r ?? "").Split(new[] { '/', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(s => s.Length > 0)
            .ToList();

        int ficScore = 0;
        int nonFicScore = 0;
        var genres = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string raw in subjectList)
        {
            string s = raw.Trim();
            if (s.Length < 3 || s.Length > 34) continue;
            if (s.Contains("--") || s.Contains(':') || s.Any(char.IsDigit)) continue;

            string lower = s.ToLowerInvariant();
            bool isCompoundFic = CompoundFictionKeywords.Any(k => ContainsKeyword(lower, k));
            bool isNonFic = !isCompoundFic && NonfictionKeywords.Any(k => ContainsKeyword(lower, k));
            bool isFic = !isCompoundFic && !isNonFic && FictionKeywords.Any(k => ContainsKeyword(lower, k));

            if (lower is "nonfiction" or "non-fiction") nonFicScore += 3;
            else if (lower == "fiction") ficScore += 3;
            else if (isCompoundFic) ficScore += 4;
            else if (isNonFic) nonFicScore += 2;
            else if (isFic) ficScore += 2;

            if (NoisyGenreExact.Contains(lower)) continue;
            if (NoisySubjectTokens.Any(n => lower.Contains(n, StringComparison.Ordinal))) continue;
            if (s.Contains(',')) continue;

            string pretty = System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(lower);
            if (seen.Add(pretty) && genres.Count < 3)
                genres.Add(pretty);
        }

        string category = "";
        if (ficScore > nonFicScore && ficScore > 0) category = "Fiction";
        else if (nonFicScore > ficScore && nonFicScore > 0) category = "Nonfiction";

        string authDdc = PickBestDdc(rawDdcs);
        string dewey = !string.IsNullOrEmpty(authDdc)
            ? authDdc
            : InferDeweyCode(subjectList, null, category, titleHint);

        // Use authoritative DDC to fill or break ties on Fiction vs Nonfiction
        if (!string.IsNullOrEmpty(authDdc))
        {
            string ddcCat = DeweyDecimalCatalog.InferCategoryFromDewey(authDdc);
            if (!string.IsNullOrEmpty(ddcCat))
            {
                if (string.IsNullOrEmpty(category)) category = ddcCat;
                else if (ddcCat == "Fiction" && nonFicScore <= ficScore + 2) category = "Fiction";
                else if (ddcCat == "Nonfiction" && ficScore <= nonFicScore + 1) category = "Nonfiction";
            }
        }
        else if (string.IsNullOrEmpty(category) && !string.IsNullOrEmpty(dewey))
        {
            category = DeweyDecimalCatalog.InferCategoryFromDewey(dewey);
        }

        return new BookMetaSuggestion(category, genres, dewey);
    }

    public static async Task<BookMetaSuggestion?> SuggestBookMetadataAsync(
        string title,
        string author,
        CancellationToken ct = default,
        string? isbn = null,
        IEnumerable<string>? localSubjects = null)
    {
        var (cleanTitle, shortTitle) = CleanSearchTitle(title, author);
        if (string.IsNullOrWhiteSpace(cleanTitle) && string.IsNullOrWhiteSpace(isbn)) return null;

        string cleanAuthor = (author ?? "").Trim();
        bool hasAuthor = !string.IsNullOrWhiteSpace(cleanAuthor) && !string.Equals(cleanAuthor, "Unknown", StringComparison.OrdinalIgnoreCase);
        string cleanIsbn = string.IsNullOrWhiteSpace(isbn) ? "" : ExtractIsbn(new[] { isbn });

        var allSubjects = new List<string>();
        if (localSubjects is not null)
        {
            foreach (string ls in localSubjects)
                if (!string.IsNullOrWhiteSpace(ls)) allSubjects.Add(ls);
        }
        var allDdcs = new List<string>();

        // 1. Open Library (ISBN -> Title+Author -> ShortTitle+Author -> General query) with match scoring
        var olUrls = new List<(string Url, bool IsExactIsbn)>();
        if (!string.IsNullOrEmpty(cleanIsbn))
            olUrls.Add(($"https://openlibrary.org/search.json?isbn={Uri.EscapeDataString(cleanIsbn)}&limit=5&fields=title,author_name,subject,ddc", true));
        if (!string.IsNullOrWhiteSpace(cleanTitle))
        {
            if (hasAuthor)
                olUrls.Add(($"https://openlibrary.org/search.json?title={Uri.EscapeDataString(cleanTitle)}&author={Uri.EscapeDataString(cleanAuthor)}&limit=5&fields=title,author_name,subject,ddc", false));
            if (!string.Equals(shortTitle, cleanTitle, StringComparison.OrdinalIgnoreCase))
            {
                olUrls.Add((hasAuthor
                    ? $"https://openlibrary.org/search.json?title={Uri.EscapeDataString(shortTitle)}&author={Uri.EscapeDataString(cleanAuthor)}&limit=5&fields=title,author_name,subject,ddc"
                    : $"https://openlibrary.org/search.json?q={Uri.EscapeDataString(shortTitle)}&limit=5&fields=title,author_name,subject,ddc", false));
            }
            string fallbackQ = hasAuthor ? $"{shortTitle} {cleanAuthor}" : shortTitle;
            olUrls.Add(($"https://openlibrary.org/search.json?q={Uri.EscapeDataString(fallbackQ)}&limit=5&fields=title,author_name,subject,ddc", false));
        }

        foreach (var (url, isExactIsbn) in olUrls)
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                string json = await Http.GetStringAsync(url, ct);
                using JsonDocument doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("docs", out JsonElement docsEl)) continue;

                var scored = new List<(double Score, JsonElement El)>();
                foreach (JsonElement d in docsEl.EnumerateArray())
                {
                    if (isExactIsbn)
                    {
                        scored.Add((1.0, d));
                        continue;
                    }
                    string cTitle = d.TryGetProperty("title", out JsonElement tEl) ? (tEl.GetString() ?? "") : "";
                    var cAuthors = new List<string>();
                    if (d.TryGetProperty("author_name", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.Array)
                        foreach (JsonElement a in aEl.EnumerateArray())
                            if (a.GetString() is string asv) cAuthors.Add(asv);
                    double sc = ScoreBookMatch(shortTitle, cleanAuthor, cTitle, cAuthors);
                    if (sc >= 0.35) scored.Add((sc, d));
                }

                if (scored.Count == 0) continue;
                double best = scored.Max(x => x.Score);
                foreach (var (_, el) in scored.Where(x => x.Score >= best - 0.15))
                {
                    if (el.TryGetProperty("ddc", out JsonElement ddcEl) && ddcEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in ddcEl.EnumerateArray())
                            if (item.GetString() is string code && !string.IsNullOrWhiteSpace(code)) allDdcs.Add(code);
                    }
                    if (el.TryGetProperty("subject", out JsonElement subEl) && subEl.ValueKind == JsonValueKind.Array)
                    {
                        int added = 0;
                        foreach (JsonElement item in subEl.EnumerateArray())
                        {
                            if (item.GetString() is string sv && !string.IsNullOrWhiteSpace(sv))
                            {
                                allSubjects.Add(sv);
                                if (++added >= 20) break;
                            }
                        }
                    }
                }
                // Stop cascading once we matched a real work on Open Library
                break;
            }
            catch when (!ct.IsCancellationRequested) { }
        }

        BookMetaSuggestion olRes = ClassifySubjects(allSubjects, allDdcs, cleanTitle);
        if (!string.IsNullOrEmpty(olRes.Category) && olRes.Genres.Count > 0 && !string.IsNullOrEmpty(PickBestDdc(allDdcs)))
            return olRes;

        // 2. Apple Books fallback (filtered by match score)
        if (!ct.IsCancellationRequested && !string.IsNullOrWhiteSpace(shortTitle))
        {
            try
            {
                string abQ = hasAuthor ? $"{shortTitle} {cleanAuthor}" : shortTitle;
                string url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(abQ)}&media=ebook&limit=5";
                string json = await Http.GetStringAsync(url, ct);
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("results", out JsonElement resEl))
                {
                    foreach (JsonElement item in resEl.EnumerateArray())
                    {
                        string cTitle = item.TryGetProperty("trackName", out JsonElement tEl) ? (tEl.GetString() ?? "") : "";
                        string cAuth = item.TryGetProperty("artistName", out JsonElement aEl) ? (aEl.GetString() ?? "") : "";
                        if (ScoreBookMatch(shortTitle, cleanAuthor, cTitle, new[] { cAuth }) < 0.30) continue;
                        if (!item.TryGetProperty("genres", out JsonElement gEl) || gEl.ValueKind != JsonValueKind.Array) continue;
                        foreach (JsonElement g in gEl.EnumerateArray())
                            if (g.GetString() is string sv && !string.IsNullOrWhiteSpace(sv)) allSubjects.Add(sv);
                    }
                }
            }
            catch when (!ct.IsCancellationRequested) { }
        }

        BookMetaSuggestion afterAb = ClassifySubjects(allSubjects, allDdcs, cleanTitle);
        if (!string.IsNullOrEmpty(afterAb.Category) && afterAb.Genres.Count > 0 && !string.IsNullOrEmpty(afterAb.DeweyCode))
            return afterAb;

        // 3. Google Books fallback (free no-key API; great for indie, technical & recent books)
        if (!ct.IsCancellationRequested)
        {
            try
            {
                string gbQ = !string.IsNullOrEmpty(cleanIsbn)
                    ? $"isbn:{cleanIsbn}"
                    : (hasAuthor ? $"intitle:{shortTitle}+inauthor:{cleanAuthor}" : $"intitle:{shortTitle}");
                string url = $"https://www.googleapis.com/books/v1/volumes?q={Uri.EscapeDataString(gbQ)}&maxResults=4";
                string json = await Http.GetStringAsync(url, ct);
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("items", out JsonElement itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in itemsEl.EnumerateArray())
                    {
                        if (!item.TryGetProperty("volumeInfo", out JsonElement vi)) continue;
                        string cTitle = vi.TryGetProperty("title", out JsonElement tEl) ? (tEl.GetString() ?? "") : "";
                        var cAuthors = new List<string>();
                        if (vi.TryGetProperty("authors", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.Array)
                            foreach (JsonElement a in aEl.EnumerateArray())
                                if (a.GetString() is string av) cAuthors.Add(av);
                        if (string.IsNullOrEmpty(cleanIsbn) && ScoreBookMatch(shortTitle, cleanAuthor, cTitle, cAuthors) < 0.30) continue;
                        if (vi.TryGetProperty("categories", out JsonElement catEl) && catEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement c in catEl.EnumerateArray())
                                if (c.GetString() is string cv && !string.IsNullOrWhiteSpace(cv)) allSubjects.Add(cv);
                        }
                    }
                }
            }
            catch when (!ct.IsCancellationRequested) { }
        }

        BookMetaSuggestion combined = ClassifySubjects(allSubjects, allDdcs, cleanTitle);
        return string.IsNullOrEmpty(combined.Category) && combined.Genres.Count == 0 && string.IsNullOrEmpty(combined.DeweyCode)
            ? null
            : combined;
    }
}
