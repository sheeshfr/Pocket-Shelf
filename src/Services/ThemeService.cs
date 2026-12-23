using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace PocketShelf.Services;

public sealed record CedarThemePalette(
    string Id,
    string Name,
    string Description,
    string C60,
    string C30,
    string C10,
    string BtnTextColor,
    bool IsLight,
    string TextPrimary,
    string TextSecondary,
    string TextMuted,
    string PanelRowBg
);

public static class ThemeService
{
    public static readonly IReadOnlyList<CedarThemePalette> OrderedPalettes =
    [
        // Row 1: 7 Light Themes
        new("canvas", "Canvas", "Ultra Light Plain", "#FFFFFF", "#F4F4F5", "#18181B", "#FFFFFF", true, "#18181B", "#3F3F46", "#52525B", "#FFFFFF"),
        new("linen", "Linen", "Warm Natural", "#FAF8F5", "#EDE7DF", "#52483E", "#FFFFFF", true, "#292524", "#57534E", "#52483E", "#FFFFFF"),
        new("oasis_moss", "Oasis", "Sage & Emerald", "#F4F8F5", "#E2ECE5", "#059669", "#FFFFFF", true, "#132A1E", "#334155", "#475569", "#FFFFFF"),
        new("riviera_azure", "Coast", "Sky & Cobalt", "#F5F8FC", "#E5EDF7", "#2563EB", "#FFFFFF", true, "#0F172A", "#334155", "#475569", "#FFFFFF"),
        new("peony_blush", "Peony", "Blush & Berry", "#FDF6F7", "#FAE3E8", "#E11D48", "#FFFFFF", true, "#18181B", "#3F3F46", "#52525B", "#FFFFFF"),
        new("solstice_warm", "Solar", "Peach & Tangerine", "#FDFAF6", "#F6E8DC", "#EA580C", "#FFFFFF", true, "#18181B", "#3F3F46", "#52525B", "#FFFFFF"),
        new("tropic", "Tropic", "Mint & Flamingo", "#F0FDFA", "#CCFBF1", "#F43F5E", "#FFFFFF", true, "#0F172A", "#334155", "#475569", "#FFFFFF"),

        // Row 2: 7 Dark Themes
        new("basalt", "Basalt", "Ultra Dark Plain", "#09090B", "#18181B", "#71717A", "#FFFFFF", false, "#FAFAFA", "#D4D4D8", "#A1A1AA", "#121216"),
        new("slate", "Slate", "Cool Frost", "#0B1120", "#1E293B", "#94A3B8", "#000000", false, "#F8FAFC", "#CBD5E1", "#94A3B8", "#151E30"),
        new("matcha_moss", "Matcha", "Forest & Lime", "#0F241A", "#3F6239", "#BEF264", "#000000", false, "#FAFAFA", "#D4D4D8", "#A1A1AA", "#2E492A"),
        new("indigo", "Indigo", "Midnight Indigo", "#0B0F19", "#172033", "#6366F1", "#FFFFFF", false, "#F8FAFC", "#CBD5E1", "#94A3B8", "#111827"),
        new("mulberry_plum", "Plum", "Grape & Rose", "#180E29", "#702459", "#FB7185", "#000000", false, "#FAFAFA", "#D4D4D8", "#A1A1AA", "#531A42"),
        new("cinder", "Cinder", "Espresso & Ember", "#14100E", "#241C18", "#EA580C", "#FFFFFF", false, "#FAFAFA", "#D4D4D8", "#A1A1AA", "#1A1411"),
        new("cyber", "Cyber", "Violet & Neon Aqua", "#070B19", "#22123B", "#00F5D4", "#000000", false, "#FAFAFA", "#D4D4D8", "#A1A1AA", "#180D2B"),
    ];

    public static CedarThemePalette Current { get; private set; } = OrderedPalettes[13]; // cyber

    public static CedarThemePalette Resolve(string? themeId)
    {
        if (!string.IsNullOrWhiteSpace(themeId))
        {
            string norm = themeId.Trim().ToLowerInvariant();
            foreach (CedarThemePalette pal in OrderedPalettes)
            {
                if (string.Equals(pal.Id, norm, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(pal.Name, norm, StringComparison.OrdinalIgnoreCase))
                {
                    return pal;
                }
            }
        }
        return OrderedPalettes[13]; // cyber default
    }

    public static CedarThemePalette ApplyTheme(Application? app, string? themeId)
    {
        CedarThemePalette pal = Resolve(themeId);
        Current = pal;
        if (app is null) return pal;

        app.RequestedThemeVariant = pal.IsLight ? ThemeVariant.Light : ThemeVariant.Dark;

        Color c60 = Color.Parse(pal.C60);
        Color c30 = Color.Parse(pal.C30);
        Color c10 = Color.Parse(pal.C10);

        Color cardHover = pal.IsLight ? AdjustColor(c30, -0.06) : AdjustColor(c30, 0.08);
        Color panelInner = Color.Parse(pal.PanelRowBg);
        Color panelRowBorder = pal.IsLight ? Color.FromArgb(22, 0, 0, 0) : Color.FromArgb(20, 255, 255, 255);

        Color borderMain = pal.IsLight ? Color.FromArgb(34, 0, 0, 0) : Color.FromArgb(32, 255, 255, 255);
        Color borderSubtle = pal.IsLight ? Color.FromArgb(22, 0, 0, 0) : Color.FromArgb(22, 255, 255, 255);
        Color sidebarHover = pal.IsLight ? Color.FromArgb(14, 0, 0, 0) : Color.FromArgb(16, 255, 255, 255);
        Color sidebarActiveBg = Color.FromArgb(pal.IsLight ? (byte)28 : (byte)42, c10.R, c10.G, c10.B);
        Color sidebarActiveBorder = Color.FromArgb(pal.IsLight ? (byte)96 : (byte)115, c10.R, c10.G, c10.B);

        Color accentHover = pal.IsLight ? AdjustColor(c10, -0.08) : AdjustColor(c10, 0.08);
        Color accentGlow = Color.FromArgb(64, c10.R, c10.G, c10.B);

        Color secBg = pal.IsLight ? Color.Parse("#FFFFFF") : AdjustColor(c30, 0.08);
        Color secHover = pal.IsLight ? AdjustColor(c30, -0.08) : AdjustColor(c30, 0.16);
        Color secBorder = pal.IsLight ? Color.FromArgb(38, 0, 0, 0) : Color.FromArgb(38, 255, 255, 255);

        Color inputBg = pal.IsLight ? Color.Parse("#FFFFFF") : c60;
        Color inputBorder = pal.IsLight ? Color.FromArgb(44, 0, 0, 0) : Color.FromArgb(38, 255, 255, 255);

        void SetBrush(string key, Color color) => app.Resources[key] = new SolidColorBrush(color);

        SetBrush("BgPrimaryBrush", c60);
        SetBrush("BgSecondaryBrush", c30);
        SetBrush("BgCardBrush", c30);
        SetBrush("BgCardHoverBrush", cardHover);
        SetBrush("PanelInnerBrush", panelInner);
        SetBrush("PanelRowBorderBrush", panelRowBorder);

        SetBrush("SidebarBgBrush", c60);
        SetBrush("SidebarBorderBrush", borderSubtle);
        SetBrush("SidebarHoverBrush", sidebarHover);
        SetBrush("SidebarActiveBgBrush", sidebarActiveBg);
        SetBrush("SidebarActiveBorderBrush", sidebarActiveBorder);

        SetBrush("BorderBrushToken", borderMain);
        SetBrush("BorderSubtleBrush", borderSubtle);

        SetBrush("TextPrimaryBrush", Color.Parse(pal.TextPrimary));
        SetBrush("TextSecondaryBrush", Color.Parse(pal.TextSecondary));
        SetBrush("TextMutedBrush", Color.Parse(pal.TextMuted));

        SetBrush("AccentBrush", c10);
        SetBrush("AccentHoverBrush", accentHover);
        SetBrush("AccentGlowBrush", accentGlow);

        SetBrush("BtnPrimaryBgBrush", c10);
        SetBrush("BtnPrimaryFgBrush", Color.Parse(pal.BtnTextColor));

        SetBrush("BtnSecondaryBgBrush", secBg);
        SetBrush("BtnSecondaryHoverBrush", secHover);
        SetBrush("BtnSecondaryBorderBrush", secBorder);
        SetBrush("BtnSecondaryFgBrush", Color.Parse(pal.TextPrimary));

        SetBrush("InputBgBrush", inputBg);
        SetBrush("InputBorderBrush", inputBorder);
        SetBrush("InputFgBrush", Color.Parse(pal.TextPrimary));

        SetBrush("DangerBgBrush", Color.Parse(pal.IsLight ? "#FEF2F2" : "#261317"));
        SetBrush("DangerHoverBgBrush", Color.Parse(pal.IsLight ? "#FEE2E2" : "#381920"));
        SetBrush("DangerBorderBrush", Color.Parse(pal.IsLight ? "#FCA5A5" : "#7F1D1D"));
        SetBrush("DangerFgBrush", Color.Parse(pal.IsLight ? "#B91C1C" : "#FCA5A5"));

        SetBrush("ModalBackdropBrush", Color.Parse(pal.IsLight ? "#800F172A" : "#B806070A"));
        SetBrush("ToastBgBrush", c30);
        SetBrush("ToastBorderBrush", c10);
        SetBrush("ToastFgBrush", Color.Parse(pal.TextPrimary));

        SetBrush("ProgressTrackBrush", pal.IsLight ? Color.FromArgb(28, 0, 0, 0) : Color.FromArgb(30, 255, 255, 255));
        SetBrush("SwatchTileBgBrush", pal.IsLight ? Color.Parse("#FFFFFF") : c60);
        SetBrush("SwatchTileBorderBrush", pal.IsLight ? Color.FromArgb(36, 0, 0, 0) : Color.FromArgb(32, 255, 255, 255));

        return pal;
    }

    public static IBrush GetBrush(string key, string fallbackHex)
    {
        if (Application.Current?.Resources.TryGetResource(key, Application.Current.ActualThemeVariant, out object? val) == true &&
            val is IBrush brush)
        {
            return brush;
        }
        return new SolidColorBrush(Color.Parse(fallbackHex));
    }

    private static Color AdjustColor(Color c, double delta)
    {
        byte Mix(byte channel)
        {
            double d = delta >= 0
                ? channel + (255 - channel) * delta
                : channel * (1.0 + delta);
            return (byte)Math.Clamp((int)Math.Round(d), 0, 255);
        }
        return Color.FromArgb(c.A, Mix(c.R), Mix(c.G), Mix(c.B));
    }
}
