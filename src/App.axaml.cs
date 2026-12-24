using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using PocketShelf.Services;

namespace PocketShelf;

public partial class App : Application
{
    public static string? InitialRootArg { get; set; }
    public static string? InitialLibraryArg { get; set; }
    public static string? InitialBookArg { get; set; }
    public static string? InitialViewArg { get; set; }
    public static string? InitialThemeArg { get; set; }
    public static string? RenderPngPathArg { get; set; }
    public static int? RenderWidthArg { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        string startupTheme = !string.IsNullOrWhiteSpace(InitialThemeArg)
            ? InitialThemeArg!
            : PiccoAppSettings.Load().ThemeId;
        ThemeService.ApplyTheme(this, startupTheme);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var win = new MainWindow(InitialRootArg, InitialBookArg, InitialViewArg);

            if (!string.IsNullOrWhiteSpace(RenderPngPathArg))
            {
                win.ShowInTaskbar = false;
                win.ShowActivated = false;
                win.WindowStartupLocation = WindowStartupLocation.Manual;
                win.Position = new PixelPoint(-20000, -20000);
                int rw = RenderWidthArg ?? 1220;
                win.Width = rw;
                win.Height = 740;
                win.Opened += (_, _) =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        int code = 0;
                        try
                        {
                            string outPath = Path.GetFullPath(RenderPngPathArg!);
                            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                            win.UpdateLayout();
                            int capW = win.Bounds.Width > 100 ? (int)Math.Round(win.Bounds.Width) : rw;
                            int capH = win.Bounds.Height > 100 ? (int)Math.Round(win.Bounds.Height) : 740;
                            using var rtb = new RenderTargetBitmap(new PixelSize(capW, capH), new Vector(96, 96));
                            rtb.Render(win);
                            rtb.Save(outPath);
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine(ex.ToString());
                            code = 1;
                        }
                        desktop.Shutdown(code);
                        Environment.Exit(code);
                    }, DispatcherPriority.Background);
                };
            }

            desktop.MainWindow = win;
        }

        base.OnFrameworkInitializationCompleted();
    }
}
