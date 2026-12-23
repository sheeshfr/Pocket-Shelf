using System.Reflection;
using System.Text.Json;

namespace PocketShelf.Services;

public sealed class PocketBuildInfo
{
    public string Version { get; set; } = "1.0.0";
    public string BuildId { get; set; } = "dev";
    public string BuildUtc { get; set; } = "";
    public string Tag { get; set; } = "v1.0.0";
}

public static class AppVersionInfo
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static PocketBuildInfo LoadCurrent()
    {
        try
        {
            string infoPath = Path.Combine(AppContext.BaseDirectory, "build_info.json");
            if (File.Exists(infoPath))
            {
                PocketBuildInfo? parsed = JsonSerializer.Deserialize<PocketBuildInfo>(
                    File.ReadAllText(infoPath),
                    JsonOpts);
                if (parsed is not null && !string.IsNullOrWhiteSpace(parsed.BuildId))
                {
                    if (string.IsNullOrWhiteSpace(parsed.Version))
                    {
                        parsed.Version = ReadAssemblyMetadata("PocketShelfVersion") ?? "1.0.0";
                    }
                    return parsed;
                }
            }
        }
        catch
        {
            // Fall through to assembly metadata
        }

        string? metaVer = ReadAssemblyMetadata("PocketShelfVersion");
        string? metaBuild = ReadAssemblyMetadata("PocketShelfBuildId");
        string? infoVer = typeof(AppVersionInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            int plusIdx = infoVer.IndexOf('+');
            if (plusIdx > 0) infoVer = infoVer[..plusIdx];
        }

        string ver = !string.IsNullOrWhiteSpace(metaVer)
            ? metaVer
            : (!string.IsNullOrWhiteSpace(infoVer) ? infoVer : "1.0.0");

        return new PocketBuildInfo
        {
            Version = ver,
            BuildId = !string.IsNullOrWhiteSpace(metaBuild) ? metaBuild : "dev",
            BuildUtc = "",
            Tag = $"v{ver.TrimStart('v', 'V')}"
        };
    }

    public static string FormatDisplay(string? version)
    {
        string raw = (version ?? "").Trim();
        if (raw.StartsWith('v') || raw.StartsWith('V'))
            raw = raw[1..].Trim();
        int plus = raw.IndexOf('+');
        if (plus > 0) raw = raw[..plus].Trim();
        int dash = raw.IndexOf('-');
        if (dash > 0) raw = raw[..dash].Trim();
        return string.IsNullOrWhiteSpace(raw) ? "v1.0.0" : $"v{raw}";
    }

    public static int CompareVersions(string? a, string? b)
    {
        int[] pa = ParseVersionParts(a);
        int[] pb = ParseVersionParts(b);
        int max = Math.Max(pa.Length, pb.Length);
        for (int i = 0; i < max; i++)
        {
            int va = i < pa.Length ? pa[i] : 0;
            int vb = i < pb.Length ? pb[i] : 0;
            if (va != vb) return va.CompareTo(vb);
        }
        return 0;
    }

    private static int[] ParseVersionParts(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [0];
        string s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        int plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        int dash = s.IndexOf('-');
        if (dash >= 0) s = s[..dash];

        string[] segs = s.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segs.Length == 0) return [0];
        var parts = new int[segs.Length];
        for (int i = 0; i < segs.Length; i++)
        {
            parts[i] = int.TryParse(segs[i], out int n) ? n : 0;
        }
        return parts;
    }

    public static bool IsDevBinDirectory()
    {
        string baseDir = Path.GetFullPath(AppContext.BaseDirectory).Replace('\\', '/');
        return baseDir.Contains("/bin/Debug/", StringComparison.OrdinalIgnoreCase)
            || baseDir.Contains("/bin/Release/", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadAssemblyMetadata(string key)
    {
        return typeof(AppVersionInfo).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => string.Equals(a.Key, key, StringComparison.OrdinalIgnoreCase))
            ?.Value;
    }
}
