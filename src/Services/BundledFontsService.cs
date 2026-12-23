using Avalonia.Platform;

namespace PocketShelf.Services;

public sealed record BundledFontInfo(
    string Id,
    string DisplayName,
    string FamilyName,
    string Filename,
    string Category,
    string Description,
    string License
);

public static class BundledFontsService
{
    public static IReadOnlyList<BundledFontInfo> All { get; } = new BundledFontInfo[]
    {
        new(
            "opendyslexic3",
            "OpenDyslexic 3",
            "OpenDyslexic3",
            "OpenDyslexic3-Regular.ttf",
            "Accessibility",
            "Weighted bottoms & distinct letterforms designed for dyslexic readers.",
            "OpenDyslexic License"
        ),
        new(
            "atkinson",
            "Atkinson Hyperlegible",
            "Atkinson Hyperlegible",
            "AtkinsonHyperlegible-Regular.ttf",
            "Accessibility",
            "Braille Institute sans-serif differentiating I/l/1 and O/0 for maximum clarity.",
            "SIL OFL 1.1"
        ),
        new(
            "literata",
            "Literata",
            "Literata",
            "Literata-Regular.ttf",
            "E-Book Serif",
            "Warm book serif crafted specifically for digital e-readers & long-form fiction.",
            "SIL OFL 1.1"
        ),
        new(
            "charissil",
            "Charis SIL",
            "Charis SIL",
            "CharisSIL-Regular.ttf",
            "E-Ink Serif",
            "Sturdy Charter-inspired serif with crisp strokes on 3.97\" E-Ink displays.",
            "SIL OFL 1.1"
        ),
        new(
            "ebgaramond",
            "EB Garamond",
            "EB Garamond",
            "EBGaramond-Regular.ttf",
            "Classic Serif",
            "Classical literary Garamond revival ideal for novels, poetry, and essays.",
            "SIL OFL 1.1"
        ),
        new(
            "ibmplexserif",
            "IBM Plex Serif",
            "IBM Plex Serif",
            "IBMPlexSerif-Regular.ttf",
            "Editorial Serif",
            "Clean modern editorial serif with generous x-height for compact screens.",
            "SIL OFL 1.1"
        ),
        new(
            "lexend",
            "Lexend",
            "Lexend",
            "Lexend-Regular.ttf",
            "Fluency Sans",
            "Expanded letter-spacing sans-serif designed to reduce visual crowding.",
            "SIL OFL 1.1"
        ),
    };

    public static string GetAvaloniaFontUri(BundledFontInfo font)
        => $"avares://PocketShelf/Assets/Fonts#{font.FamilyName}";

    public static byte[] LoadFontBytes(BundledFontInfo font)
    {
        string diskPath = Path.Combine(AppContext.BaseDirectory, "fonts", font.Filename);
        if (File.Exists(diskPath))
            return File.ReadAllBytes(diskPath);

        using Stream s = AssetLoader.Open(new Uri($"avares://PocketShelf/Assets/Fonts/{font.Filename}"));
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    public static long GetFontSizeBytes(BundledFontInfo font)
    {
        string diskPath = Path.Combine(AppContext.BaseDirectory, "fonts", font.Filename);
        if (File.Exists(diskPath))
            return new FileInfo(diskPath).Length;

        try
        {
            return LoadFontBytes(font).LongLength;
        }
        catch
        {
            return 0;
        }
    }
}
