using System.Text.Json;

namespace PocketShelf.Services;

public sealed class PiccoAppSettings
{
    public bool ConvertToOpubOnImport { get; set; } = true;
    public bool CarryOverProgressOnConvert { get; set; } = true;
    public bool AutoTrimArtBorders { get; set; } = true;
    public bool CheckForUpdatesOnLaunch { get; set; } = true;
    public bool AutoSyncFonts { get; set; } = true;
    public List<string> DisabledBundledFonts { get; set; } = new();
    public string CoverScraperSource { get; set; } = "auto";
    public string ThemeId { get; set; } = "cyber";
    public string LibraryPath { get; set; } = "";

    public static string DefaultLibraryPath
    {
        get
        {
            string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string folderName = Path.GetFileName(baseDir);
            string anchor = string.Equals(folderName, "app", StringComparison.OrdinalIgnoreCase) ||
                            folderName.StartsWith("app-", StringComparison.OrdinalIgnoreCase)
                ? (Directory.GetParent(baseDir)?.FullName ?? baseDir)
                : baseDir;
            return Path.Combine(anchor, "library");
        }
    }

    public static string ResolveLibraryPath(PiccoAppSettings settings)
        => string.IsNullOrWhiteSpace(settings.LibraryPath)
            ? DefaultLibraryPath
            : Path.GetFullPath(settings.LibraryPath);

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PocketShelf",
        "app_settings.json"
    );

    private static string LegacyPiccoShelfPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PiccoShelf",
        "app_settings.json"
    );

    public static PiccoAppSettings Load(string? path = null)
    {
        bool usingDefault = string.IsNullOrWhiteSpace(path);
        string p = usingDefault ? DefaultPath : path!;
        try
        {
            string? readPath = File.Exists(p) ? p : (usingDefault && File.Exists(LegacyPiccoShelfPath) ? LegacyPiccoShelfPath : null);
            if (readPath is not null)
            {
                var loaded = JsonSerializer.Deserialize<PiccoAppSettings>(File.ReadAllText(readPath));
                if (loaded is not null)
                {
                    if (loaded.CoverScraperSource is not ("auto" or "openlibrary" or "applebooks"))
                        loaded.CoverScraperSource = "auto";
                    loaded.DisabledBundledFonts ??= new List<string>();
                    loaded.ThemeId = ThemeService.Resolve(loaded.ThemeId).Id;
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupt JSON
        }
        return new PiccoAppSettings();
    }

    public static void Save(PiccoAppSettings settings, string? path = null)
    {
        string p = string.IsNullOrWhiteSpace(path) ? DefaultPath : path;
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        string json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(p, json);
    }

    public static string DescribeSource(string? source) => source switch
    {
        "openlibrary" => "Open Library (openlibrary.org)",
        "applebooks" => "Apple Books (itunes.apple.com)",
        _ => "Auto (Open Library → Apple Books)"
    };
}
