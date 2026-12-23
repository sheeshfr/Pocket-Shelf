using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using PocketShelf.Services;
using SkiaSharp;

namespace PocketShelf;

public partial class MainWindow : Window
{
    private const double UsbReadBytesPerSec = 0.76 * 1024.0 * 1024.0;

    private readonly PiccoDeviceService _device = new();
    private readonly PocketLibraryService _library = new();
    private readonly AppUpdaterService _updater = new();
    private readonly PocketBuildInfo _buildInfo = AppVersionInfo.LoadCurrent();
    private AppUpdateCheckResult? _pendingUpdate;
    private bool _isCheckingUpdate;
    private bool _isInstallingUpdate;
    private PiccoAppSettings _appSettings = new();
    private readonly string? _explicitRootArg;
    private string _libraryRoot = "";
    private string? _activeRoot;
    private long _deviceTotalBytes;
    private long _deviceFreeBytes;

    // Decoupled Local Library State (works 100% offline)
    private LocalLibraryPayload? _localPayload;
    private List<PiccoBookEntry> _books = new();
    private Dictionary<string, byte[]> _bookCoverPngs = new(StringComparer.OrdinalIgnoreCase);
    private List<PiccoWallpaperEntry> _wallpapers = new();
    private Dictionary<string, byte[]> _wallpaperPngs = new(StringComparer.OrdinalIgnoreCase);
    private List<PiccoFontEntry> _customFonts = new();
    private List<PiccoFontEntry> _windowsFonts = new();
    private List<ArchivedCaptureEntry> _archivedCaptures = new();
    private Dictionary<string, byte[]> _archivedCapturePngs = new(StringComparer.OrdinalIgnoreCase);

    // Connected Device State (null/empty when disconnected)
    private PiccoDevicePayload? _devicePayload;
    private List<DeviceSyncItem> _syncRoster = new();
    private readonly Dictionary<string, TransferOperation> _transferQueue = new(StringComparer.OrdinalIgnoreCase);

    private PiccoBookEntry? _activeBook;
    private PiccoWallpaperEntry? _activeWallpaper;
    private string _currentView = "library";
    private string _activeSubNavGroup = "library";
    private string _currentLibraryTab = "books";
    private string _currentDeviceTab = "transfer";
    private string _devCatFilter = "all";
    private string _devStatusFilter = "all";
    private string _sortMode = "title";
    private bool _sortAsc = true;
    private bool _sidebarCollapsed;
    private bool _suppressAppSettingsEvent;

    private SKBitmap? _artSourceBmp;
    private string _artStudioMode = "cover";
    private string? _artTargetBookFilename;
    private bool _suppressArtEvents;
    private double _artPanX;
    private double _artPanY;
    private double _artZoom = 1.0;
    private bool _isArtAdjusting;
    private bool _isArtDragging;
    private Point _artDragLastPos;
    private double _savedPanX;
    private double _savedPanY;
    private double _savedZoom = 1.0;
    private SKBitmap? _adjustWorkBmp;
    private string? _artLoadedSidecarKind;
    private string? _artLoadedSidecarTarget;
    private readonly List<(Button Btn, TextBlock Label, string ThemeId)> _themeSwatchButtons = new();
    private DispatcherTimer? _toastTimer;
    private DispatcherTimer? _usbPollTimer;
    private readonly CancellationTokenSource _appCts = new();
    private int _loadInFlight;
    private int _pollInFlight;
    private int _loadGeneration;
    private volatile bool _reloadRequested;
    private bool? _lastConnectedState;
    private bool _isLoadingDevice;
    private bool _isTransferring;

    public MainWindow() : this(null, null, null) { }

    public MainWindow(string? explicitRoot, string? initialBook, string? initialView = null)
    {
        _suppressAppSettingsEvent = true;
        InitializeComponent();
        if (SystemFontsHeaderText is not null)
        {
            SystemFontsHeaderText.Text = OperatingSystem.IsWindows()
                ? "ADD FROM WINDOWS FONTS TO LIBRARY"
                : "ADD FROM SYSTEM FONTS TO LIBRARY";
        }
        _explicitRootArg = explicitRoot;
        _activeRoot = explicitRoot;

        LoadAppSettingsIntoUi();
        _libraryRoot = !string.IsNullOrWhiteSpace(App.InitialLibraryArg)
            ? Path.GetFullPath(App.InitialLibraryArg!)
            : PiccoAppSettings.ResolveLibraryPath(_appSettings);
        UpdateLibraryPathText();

        BuildThemeSwatches();
        string startupTheme = !string.IsNullOrWhiteSpace(App.InitialThemeArg)
            ? App.InitialThemeArg!
            : _appSettings.ThemeId;
        ApplySelectedTheme(startupTheme, persist: false);
        SwitchView(string.IsNullOrWhiteSpace(initialView) ? "library" : initialView);
        UpdateSortButtonVisuals();
        UpdateDevFilterVisuals();

        if (AppUpdateVersionText is not null)
            AppUpdateVersionText.Text = $"Installed version: {AppVersionInfo.FormatDisplay(_buildInfo.Version)}";
        if (AppVersionFooterText is not null)
            AppVersionFooterText.Text = $"Pocket Shelf {AppVersionInfo.FormatDisplay(_buildInfo.Version)}";

        LibBooksPanel.AddHandler(DragDrop.DragEnterEvent, OnLibraryBooksDragEnter);
        LibBooksPanel.AddHandler(DragDrop.DragOverEvent, OnLibraryBooksDragOver);
        LibBooksPanel.AddHandler(DragDrop.DragLeaveEvent, OnLibraryBooksDragLeave);
        LibBooksPanel.AddHandler(DragDrop.DropEvent, OnLibraryBooksDrop);

        if (!string.IsNullOrWhiteSpace(App.RenderPngPathArg))
        {
            // Headless screenshot render expects immediate populated state before Opened returns
            LoadAllSync(initialBook, initialView);
        }
        else
        {
            _usbPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _usbPollTimer.Tick += OnUsbPollTick;
            _usbPollTimer.Start();
            _ = LoadAllAsync(initialBook, initialView, showToastOnChange: false);
            if (_appSettings.CheckForUpdatesOnLaunch)
            {
                _ = RunStartupUpdateCheckAsync();
            }
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        _usbPollTimer?.Stop();
        _toastTimer?.Stop();
        try { _appCts.Cancel(); } catch { }
        _artSourceBmp?.Dispose();
        _adjustWorkBmp?.Dispose();
        _updater.Dispose();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        if (string.IsNullOrWhiteSpace(App.RenderPngPathArg))
        {
            Environment.Exit(0);
        }
    }

    private void LoadAppSettingsIntoUi()
    {
        _appSettings = PiccoAppSettings.Load();
        _suppressAppSettingsEvent = true;
        AppConvertOnImportCheck.IsChecked = _appSettings.ConvertToOpubOnImport;
        AppCarryProgressCheck.IsChecked = _appSettings.CarryOverProgressOnConvert;
        AppAutoTrimBordersCheck.IsChecked = _appSettings.AutoTrimArtBorders;
        if (AppCheckUpdatesOnLaunchCheck is not null)
            AppCheckUpdatesOnLaunchCheck.IsChecked = _appSettings.CheckForUpdatesOnLaunch;
        ArtAutoTrimCheck.IsChecked = _appSettings.AutoTrimArtBorders;
        for (int i = 0; i < AppScraperSourceCombo.Items.Count; i++)
        {
            if (AppScraperSourceCombo.Items[i] is ComboBoxItem cbi &&
                string.Equals(cbi.Tag?.ToString(), _appSettings.CoverScraperSource, StringComparison.OrdinalIgnoreCase))
            {
                AppScraperSourceCombo.SelectedIndex = i;
                break;
            }
        }
        ImpConvertOpubCheck.IsChecked = _appSettings.ConvertToOpubOnImport;
        AppSettingsPathText.Text = PiccoAppSettings.DefaultPath;
        _suppressAppSettingsEvent = false;
    }

    private void UpdateLibraryPathText()
    {
        if (LibraryPathText is not null)
            LibraryPathText.Text = _libraryRoot;
    }

    private void OnAppSettingsChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressAppSettingsEvent ||
            AppConvertOnImportCheck is null ||
            AppCarryProgressCheck is null ||
            AppAutoTrimBordersCheck is null ||
            AppScraperSourceCombo is null ||
            ImpConvertOpubCheck is null) return;
        _appSettings.ConvertToOpubOnImport = AppConvertOnImportCheck.IsChecked ?? true;
        _appSettings.CarryOverProgressOnConvert = AppCarryProgressCheck.IsChecked ?? true;
        _appSettings.AutoTrimArtBorders = AppAutoTrimBordersCheck.IsChecked ?? true;
        if (AppCheckUpdatesOnLaunchCheck is not null)
            _appSettings.CheckForUpdatesOnLaunch = AppCheckUpdatesOnLaunchCheck.IsChecked ?? true;
        if (ArtAutoTrimCheck is not null)
            ArtAutoTrimCheck.IsChecked = _appSettings.AutoTrimArtBorders;
        _appSettings.CoverScraperSource = ComboTag(AppScraperSourceCombo, "auto");
        ImpConvertOpubCheck.IsChecked = _appSettings.ConvertToOpubOnImport;
        try { PiccoAppSettings.Save(_appSettings); } catch { }
    }

    private async void OnBrowseLibraryFolderClicked(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose Pocket Shelf Library Folder",
            AllowMultiple = false
        });
        if (folders.Count == 0) return;
        string? local = folders[0].TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(local)) return;
        _libraryRoot = Path.GetFullPath(local);
        _appSettings.LibraryPath = _libraryRoot;
        try { PiccoAppSettings.Save(_appSettings); } catch { }
        UpdateLibraryPathText();
        await RefreshLocalLibraryAsync();
        ShowToast($"Library folder set to {_libraryRoot}");
    }

    private void OnOpenLibraryFolderClicked(object? sender, RoutedEventArgs e)
        => OpenFolderInExplorer(_libraryRoot);

    private void OnOpenCapturesFolderClicked(object? sender, RoutedEventArgs e)
        => OpenFolderInExplorer(Path.Combine(_libraryRoot, "captures"));

    private void OpenFolderInExplorer(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            if (OperatingSystem.IsLinux())
            {
                var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
                psi.ArgumentList.Add(path);
                Process.Start(psi);
            }
            else
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Could not open folder: {ex.Message}");
        }
    }

    private async void OnResetLibraryFolderClicked(object? sender, RoutedEventArgs e)
    {
        _appSettings.LibraryPath = "";
        _libraryRoot = PiccoAppSettings.DefaultLibraryPath;
        try { PiccoAppSettings.Save(_appSettings); } catch { }
        UpdateLibraryPathText();
        await RefreshLocalLibraryAsync();
        ShowToast("Reset to default portable library folder");
    }

    private static IBrush ResBrush(string key, string fallbackHex) => ThemeService.GetBrush(key, fallbackHex);

    private void BuildThemeSwatches()
    {
        if (ThemeSwatchesGrid is null) return;
        ThemeSwatchesGrid.Children.Clear();
        _themeSwatchButtons.Clear();

        foreach (CedarThemePalette pal in ThemeService.OrderedPalettes)
        {
            var stackGrid = new Grid
            {
                Height = 36,
                RowDefinitions = new RowDefinitions("*,*,*")
            };
            var s0 = new Border { Background = Brush(pal.C60) };
            var s1 = new Border { Background = Brush(pal.C30) };
            var s2 = new Border { Background = Brush(pal.C10) };
            Grid.SetRow(s0, 0);
            Grid.SetRow(s1, 1);
            Grid.SetRow(s2, 2);
            stackGrid.Children.Add(s0);
            stackGrid.Children.Add(s1);
            stackGrid.Children.Add(s2);

            var stackFrame = new Border
            {
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1),
                BorderBrush = ResBrush("PanelRowBorderBrush", "#22FFFFFF"),
                ClipToBounds = true,
                Child = stackGrid
            };

            var nameLbl = new TextBlock
            {
                Text = pal.Name,
                FontSize = 10.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA"),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0)
            };

            var btn = new Button
            {
                Classes = { "themeSwatchBtn" },
                Tag = pal.Id,
                Content = new StackPanel
                {
                    Spacing = 0,
                    Children = { stackFrame, nameLbl }
                }
            };
            ToolTip.SetTip(btn, $"{pal.Name} ({pal.Description})");
            string capturedId = pal.Id;
            btn.Click += (_, _) => ApplySelectedTheme(capturedId, persist: true);

            _themeSwatchButtons.Add((btn, nameLbl, pal.Id));
            ThemeSwatchesGrid.Children.Add(btn);
        }
    }

    private void ApplySelectedTheme(string? themeId, bool persist)
    {
        CedarThemePalette pal = ThemeService.ApplyTheme(Application.Current, themeId);

        if (ActiveThemeBadgeText is not null)
            ActiveThemeBadgeText.Text = $"{pal.Name} · {(pal.IsLight ? "Light" : "Dark")}";

        UpdateSidebarBrandLogo(pal.IsLight);
        UpdateHeroScrim(pal);

        foreach (var (btn, lbl, id) in _themeSwatchButtons)
        {
            bool active = string.Equals(id, pal.Id, StringComparison.OrdinalIgnoreCase);
            btn.Classes.Set("active", active);
            lbl.Foreground = ResBrush("TextPrimaryBrush", pal.TextPrimary);
        }

        if (persist)
        {
            _appSettings.ThemeId = pal.Id;
            try { PiccoAppSettings.Save(_appSettings); } catch { }
        }

        UpdateTopbarToolbars();
        RenderAllInMemoryViews();
    }

    private static Bitmap? PngBytesToBitmap(byte[]? png)
    {
        if (png is not { Length: > 0 }) return null;
        try
        {
            using var ms = new MemoryStream(png, writable: false);
            return new Bitmap(ms);
        }
        catch
        {
            return null;
        }
    }

    private void UpdateSidebarBrandLogo(bool isLight)
    {
        if (SidebarBrandIcon is null) return;
        try
        {
            string assetUri = isLight
                ? "avares://PocketShelf/Assets/pocketshelf-light.png"
                : "avares://PocketShelf/Assets/pocketshelf-icon.png";
            using Stream s = AssetLoader.Open(new Uri(assetUri));
            SidebarBrandIcon.Source = new Bitmap(s);
        }
        catch { }
    }

    private void UpdateHeroScrim(CedarThemePalette pal)
    {
        Color c30 = Color.Parse(pal.C30);
        var grad = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(145, c30.R, c30.G, c30.B), 0.0),
                new GradientStop(Color.FromArgb(238, c30.R, c30.G, c30.B), 0.7),
                new GradientStop(Color.FromArgb(252, c30.R, c30.G, c30.B), 1.0),
            }
        };
        if (HeroScrimBorder is not null) HeroScrimBorder.Background = grad;
        if (ArtHeroScrimBorder is not null) ArtHeroScrimBorder.Background = grad;
    }

    private void OnSettingsTocClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string sec }) return;

        void UpdateTocBtn(Button b, string t)
        {
            bool active = string.Equals(t, sec, StringComparison.Ordinal);
            b.Classes.Set("active", active);
            if (b.Content is StackPanel sp && sp.Children.Count > 0 && sp.Children[0] is PathIcon icon)
            {
                icon.Foreground = active
                    ? ResBrush("AccentBrush", "#71717A")
                    : ResBrush("TextMutedBrush", "#A1A1AA");
            }
        }

        UpdateTocBtn(SettingsTocAppearanceBtn, "appearance");
        UpdateTocBtn(SettingsTocLibraryBtn, "library");
        UpdateTocBtn(SettingsTocDeviceBtn, "device");
        UpdateTocBtn(SettingsTocReaderBtn, "reader");
        UpdateTocBtn(SettingsTocUpdatesBtn, "updates");

        Control? target = sec switch
        {
            "library" => SettingsSecLibrary,
            "device" => SettingsSecDevice,
            "reader" => SettingsSecReader,
            "updates" => SettingsSecUpdates,
            _ => SettingsSecAppearance
        };
        target?.BringIntoView();
    }

    // --- Self-Updater ("Download Latest Version") ---

    private async Task RunStartupUpdateCheckAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1.5), _appCts.Token);
            if (_appCts.IsCancellationRequested) return;
            await CheckForUpdatesAsync(manual: false);
        }
        catch (OperationCanceledException) { }
    }

    private async void OnCheckForUpdatesClicked(object? sender, RoutedEventArgs e)
        => await CheckForUpdatesAsync(manual: true);

    private void OnDismissUpdateBannerClicked(object? sender, RoutedEventArgs e)
    {
        if (!_isInstallingUpdate)
            UpdateBanner.IsVisible = false;
    }

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_isCheckingUpdate || _isInstallingUpdate || _appCts.IsCancellationRequested) return;
        _isCheckingUpdate = true;

        try
        {
            if (manual)
            {
                CheckUpdatesBtn.IsEnabled = false;
                CheckUpdatesBtn.Content = "Checking…";
                AppUpdateStatusText.Text = "Checking GitHub Releases for updates…";
                InstallUpdateBtn.IsVisible = false;
            }

            AppUpdateCheckResult res = await _updater.CheckForUpdateAsync(_buildInfo, _appCts.Token);
            if (_appCts.IsCancellationRequested) return;

            if (res.UpdateAvailable && res.Manifest is not null)
            {
                _pendingUpdate = res;
                string verDisp = AppVersionInfo.FormatDisplay(res.Manifest.Version);
                string sizeStr = res.ExpectedSizeBytes > 0 ? $" ({FmtBytes(res.ExpectedSizeBytes)})" : "";
                AppUpdateStatusText.Text = $"Update available: {verDisp}{sizeStr}. Click Download & Install to update.";
                InstallUpdateBtn.Content = $"Download & Install {verDisp}";
                InstallUpdateBtn.IsVisible = true;

                UpdateBannerText.Text = $"Pocket Shelf {verDisp} is available{sizeStr}";
                UpdateBannerProgress.IsVisible = false;
                BannerInstallUpdateBtn.Content = "Download & Install";
                BannerInstallUpdateBtn.IsEnabled = true;
                BannerInstallUpdateBtn.IsVisible = true;
                BannerDismissBtn.IsEnabled = true;
                UpdateBanner.IsVisible = true;

                if (manual) ShowToast($"Update available: {verDisp}");
            }
            else
            {
                _pendingUpdate = null;
                AppUpdateStatusText.Text = res.Message;
                InstallUpdateBtn.IsVisible = false;
                if (manual)
                {
                    BannerInstallUpdateBtn.IsVisible = false;
                    UpdateBanner.IsVisible = false;
                    ShowToast(res.Message);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppUpdateStatusText.Text = $"Update check failed: {ex.Message}";
            if (manual) ShowToast($"Update check failed: {ex.Message}");
        }
        finally
        {
            _isCheckingUpdate = false;
            if (CheckUpdatesBtn is not null)
            {
                CheckUpdatesBtn.IsEnabled = !_isInstallingUpdate;
                CheckUpdatesBtn.Content = "Check for Updates";
            }
        }
    }

    private async void OnInstallUpdateClicked(object? sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is null || _isInstallingUpdate) return;
        _isInstallingUpdate = true;

        CheckUpdatesBtn.IsEnabled = false;
        InstallUpdateBtn.IsEnabled = false;
        BannerInstallUpdateBtn.IsEnabled = false;
        BannerDismissBtn.IsEnabled = false;
        UpdateBanner.IsVisible = true;
        UpdateBannerProgress.IsVisible = true;
        UpdateBannerProgress.Value = 0;
        SettingsUpdateProgress.IsVisible = true;
        SettingsUpdateProgress.Value = 0;

        try
        {
            AppInstallUpdateResult installRes = await _updater.DownloadAndInstallAsync(
                _pendingUpdate,
                (msg, pct) => Dispatcher.UIThread.Post(() =>
                {
                    UpdateBannerText.Text = msg;
                    UpdateBannerProgress.Value = pct;
                    AppUpdateStatusText.Text = msg;
                    SettingsUpdateProgress.Value = pct;
                }),
                _appCts.Token);

            if (installRes.ShouldExitForSwap)
            {
                await Task.Delay(300);
                Environment.Exit(0);
            }
        }
        catch (Exception ex)
        {
            _isInstallingUpdate = false;
            UpdateBannerProgress.IsVisible = false;
            SettingsUpdateProgress.IsVisible = false;
            CheckUpdatesBtn.IsEnabled = true;
            InstallUpdateBtn.IsEnabled = true;
            BannerInstallUpdateBtn.IsEnabled = true;
            BannerDismissBtn.IsEnabled = true;
            UpdateBannerText.Text = $"Update failed: {ex.Message}";
            AppUpdateStatusText.Text = $"Update failed: {ex.Message}";
            ShowToast($"Update failed: {ex.Message}");
        }
    }

    private void ShowToast(string msg)
    {
        ToastText.Text = msg;
        ToastBanner.IsVisible = true;
        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.6) };
        _toastTimer.Tick += (_, _) =>
        {
            ToastBanner.IsVisible = false;
            _toastTimer.Stop();
        };
        _toastTimer.Start();
    }

    private static string FmtBytes(long b)
    {
        string[] u = { "B", "KB", "MB", "GB" };
        int i = 0;
        double v = Math.Abs(b);
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        string s = $"{v.ToString(i >= 2 ? "0.00" : "0")} {u[i]}";
        return b < 0 ? $"-{s}" : s;
    }

    private static IBrush Brush(string hex) => SolidColorBrush.Parse(hex);

    private bool IsDeviceConnected => !string.IsNullOrWhiteSpace(_activeRoot) && _devicePayload is not null;

    // --- Window Chrome ---
    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void OnMinimizeClicked(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClicked(object? sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Close();

    // --- Navigation & Sub-Tabs ---
    private void OnSidebarToggleClicked(object? sender, RoutedEventArgs e)
    {
        _sidebarCollapsed = !_sidebarCollapsed;
        SidebarPanel.Width = _sidebarCollapsed ? 64 : 188;
        ExpandedNavPanel.IsVisible = !_sidebarCollapsed;
        MiniNavPanel.IsVisible = _sidebarCollapsed;
        SidebarBrandWordmark.IsVisible = !_sidebarCollapsed;
        SidebarCollapseText.IsVisible = !_sidebarCollapsed;
        SidebarToggleIcon.Data = Geometry.Parse(_sidebarCollapsed
            ? "M8.59 16.59L10 18l6-6-6-6-1.41 1.41L13.17 12z"
            : "M15.41 7.41L14 6l-6 6 6 6 1.41-1.41L10.83 12z");
    }

    private void OnNavClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
            SwitchView(tag);
    }

    private void OnOpenDeviceTabClicked(object? sender, RoutedEventArgs e) => SwitchView("device");
    private void OnOpenLibraryTabClicked(object? sender, RoutedEventArgs e) => SwitchView("library");

    private void OnLibraryTabClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tab }) return;
        _activeSubNavGroup = "library";
        SwitchLibraryTab(tab);
        if (_currentView != "library")
            SwitchView("library");
        else
            UpdateSidebarSubNavVisuals();
    }

    private void SwitchLibraryTab(string tab)
    {
        if (tab is not ("books" or "sleep" or "fonts")) tab = "books";
        _currentLibraryTab = tab;
        LibBooksPanel.IsVisible = tab == "books";
        LibSleepPanel.IsVisible = tab == "sleep";
        LibFontsPanel.IsVisible = tab == "fonts";
        UpdateTopbarToolbars();
        UpdateSidebarSubNavVisuals();
    }

    private void OnDeviceTabClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tab }) return;
        _activeSubNavGroup = "device";
        SwitchDeviceTab(tab);
        if (_currentView != "device")
            SwitchView("device");
        else
            UpdateSidebarSubNavVisuals();
    }

    private void SwitchDeviceTab(string tab)
    {
        if (tab is not ("transfer" or "captures" or "stats")) tab = "transfer";
        _currentDeviceTab = tab;
        DevTransferPanel.IsVisible = tab == "transfer";
        DevCapturesPanel.IsVisible = tab == "captures";
        DevStatsPanel.IsVisible = tab == "stats";
        UpdateTopbarToolbars();
        UpdateSidebarSubNavVisuals();
    }

    private void SwitchView(string viewTag)
    {
        // Support legacy --initial-view aliases cleanly
        switch (viewTag)
        {
            case "art":
            case "sleep":
                viewTag = "library";
                _currentLibraryTab = "sleep";
                break;
            case "artstudio":
            case "studio":
                viewTag = "artstudio";
                break;
            case "artstudio-cover":
                viewTag = "artstudio";
                _artStudioMode = "cover";
                break;
            case "artstudio-sleep":
                viewTag = "artstudio";
                _artStudioMode = "sleep";
                break;
            case "fonts":
                viewTag = "library";
                _currentLibraryTab = "fonts";
                break;
            case "captures":
                viewTag = "device";
                _currentDeviceTab = "captures";
                break;
            case "stats":
                viewTag = "device";
                _currentDeviceTab = "stats";
                break;
            case "transfer":
                viewTag = "device";
                _currentDeviceTab = "transfer";
                break;
        }

        if (viewTag is not ("library" or "detail" or "artdetail" or "device" or "artstudio" or "settings"))
            viewTag = "library";

        _currentView = viewTag;
        if (viewTag is "library" or "detail" or "artdetail")
            _activeSubNavGroup = "library";
        else if (viewTag == "device")
            _activeSubNavGroup = "device";
        // On "artstudio" and "settings", preserve _activeSubNavGroup so 3 subtabs remain visible and sidebar layout stays standardized

        LibraryView.IsVisible = viewTag == "library";
        BookDetailView.IsVisible = viewTag == "detail";
        ArtDetailView.IsVisible = viewTag == "artdetail";
        DeviceView.IsVisible = viewTag == "device";
        ArtStudioView.IsVisible = viewTag == "artstudio";
        SettingsView.IsVisible = viewTag == "settings";

        if (viewTag == "artdetail" && _activeWallpaper is null && _wallpapers.Count > 0)
        {
            _activeWallpaper = _wallpapers[0];
            PopulateArtDetail(_activeWallpaper);
        }

        if (viewTag == "library")
        {
            LibBooksPanel.IsVisible = _currentLibraryTab == "books";
            LibSleepPanel.IsVisible = _currentLibraryTab == "sleep";
            LibFontsPanel.IsVisible = _currentLibraryTab == "fonts";
        }
        if (viewTag == "device")
        {
            DevTransferPanel.IsVisible = _currentDeviceTab == "transfer";
            DevCapturesPanel.IsVisible = _currentDeviceTab == "captures";
            DevStatsPanel.IsVisible = _currentDeviceTab == "stats";
        }
        if (viewTag == "artstudio")
        {
            UpdateArtStudioModeUi();
        }

        UpdateTopbarToolbars();
        UpdateSidebarSubNavVisuals();
    }

    private void UpdateSidebarSubNavVisuals()
    {
        bool showLibSub = _activeSubNavGroup == "library";
        LibrarySubNavHost.IsVisible = showLibSub;
        DeviceSubNavHost.IsVisible = !showLibSub;
        MiniLibrarySubNavHost.IsVisible = showLibSub;
        MiniDeviceSubNavHost.IsVisible = !showLibSub;

        bool inLib = _currentView is "library" or "detail" or "artdetail";
        bool inDev = _currentView == "device";
        bool inStudio = _currentView == "artstudio";
        bool inSet = _currentView == "settings";

        NavLibraryBtn.Classes.Set("active", inLib);
        NavDeviceBtn.Classes.Set("active", inDev);
        NavArtStudioBtn.Classes.Set("active", inStudio);
        NavSettingsBtn.Classes.Set("active", inSet);

        MiniLibraryBtn.Classes.Set("active", inLib);
        MiniDeviceBtn.Classes.Set("active", inDev);
        MiniArtStudioBtn.Classes.Set("active", inStudio);
        MiniSettingsBtn.Classes.Set("active", inSet);

        bool libBooksAct = inLib && (_currentView == "detail" || (_currentView == "library" && _currentLibraryTab == "books"));
        bool libSleepAct = (_currentView == "library" && _currentLibraryTab == "sleep") || _currentView == "artdetail";
        bool libFontsAct = _currentView == "library" && _currentLibraryTab == "fonts";

        SubNavLibBooksBtn.Classes.Set("active", libBooksAct);
        SubNavLibSleepBtn.Classes.Set("active", libSleepAct);
        SubNavLibFontsBtn.Classes.Set("active", libFontsAct);
        MiniSubLibBooksBtn.Classes.Set("active", libBooksAct);
        MiniSubLibSleepBtn.Classes.Set("active", libSleepAct);
        MiniSubLibFontsBtn.Classes.Set("active", libFontsAct);

        bool devTransferAct = inDev && _currentDeviceTab == "transfer";
        bool devCapturesAct = inDev && _currentDeviceTab == "captures";
        bool devStatsAct = inDev && _currentDeviceTab == "stats";

        SubNavDevTransferBtn.Classes.Set("active", devTransferAct);
        SubNavDevCapturesBtn.Classes.Set("active", devCapturesAct);
        SubNavDevStatsBtn.Classes.Set("active", devStatsAct);
        MiniSubDevTransferBtn.Classes.Set("active", devTransferAct);
        MiniSubDevCapturesBtn.Classes.Set("active", devCapturesAct);
        MiniSubDevStatsBtn.Classes.Set("active", devStatsAct);
    }

    private void UpdateTopbarToolbars()
    {
        TopbarBackBtn.IsVisible = _currentView is "detail" or "artdetail";
        TopbarLibBooksBar.IsVisible = _currentView == "library" && _currentLibraryTab == "books";
        TopbarLibArtBar.IsVisible = _currentView == "library" && _currentLibraryTab == "sleep";
        TopbarArtStudioBar.IsVisible = _currentView == "artstudio";
        TopbarDevTransferBar.IsVisible = _currentView == "device" && _currentDeviceTab == "transfer" && IsDeviceConnected;
    }

    // --- Device Load, Live USB Watch & Sync State ---

    private bool EnsureConnected(bool showToast = true)
    {
        if (!string.IsNullOrWhiteSpace(_activeRoot) && _device.IsDeviceRootAccessible(_activeRoot, 800))
            return true;

        ApplyDisconnectedState();
        if (showToast)
            ShowToast("BOOX Picco is disconnected — enable USB Transfer Mode and click Retry Scan.");
        return false;
    }

    private void ApplyDisconnectedState()
    {
        _activeRoot = null;
        _devicePayload = null;
        _deviceTotalBytes = 0;
        _deviceFreeBytes = 0;
        _syncRoster.Clear();
        _transferQueue.Clear();
        _lastConnectedState = false;

        NavDeviceDot.Fill = Brush("#EF4444");

        // Library controls stay enabled offline! Only Device-only controls disable.
        OpenImportBtn.IsEnabled = true;
        SaveDeviceSettingsBtn.IsEnabled = false;
        SaveDeviceSettingsTocBtn.IsEnabled = false;
        ArtPushAndActivateCheck.IsEnabled = false;
        ArtPushAndActivateCheck.IsChecked = false;
        ImpAlsoPushPiccoCheck.IsEnabled = false;
        ImpAlsoPushPiccoCheck.IsChecked = false;
        ArchiveAllCapturesBtn.IsEnabled = false;

        RecomputeAndRenderAll();
    }

    private sealed record FullLoadSnapshot(
        List<PiccoDriveInfo> Drives,
        string? SelectedRoot,
        string StorageLabel,
        long TotalBytes,
        long FreeBytes,
        bool Connected,
        LocalLibraryPayload Local,
        PiccoDevicePayload? Device
    );

    private FullLoadSnapshot ProbeAndLoadSnapshot(CancellationToken ct)
    {
        LocalLibraryPayload local = _library.LoadLocalLibrary(_libraryRoot, _device, ct);
        ct.ThrowIfCancellationRequested();

        var drives = _device.DetectPiccoDrives();
        string? candidate = null;

        if (!string.IsNullOrWhiteSpace(_explicitRootArg))
        {
            if (_device.IsDeviceRootAccessible(_explicitRootArg))
                candidate = _explicitRootArg;
            else
                return new FullLoadSnapshot(drives, null, "Disconnected", 0, 0, false, local, null);
        }
        else if (!string.IsNullOrWhiteSpace(_activeRoot) && _device.IsDeviceRootAccessible(_activeRoot))
        {
            candidate = _activeRoot;
        }
        else if (drives.Count > 0)
        {
            candidate = drives[0].RootPath;
        }

        if (string.IsNullOrWhiteSpace(candidate))
            return new FullLoadSnapshot(drives, null, "Disconnected", 0, 0, false, local, null);

        long totalBytes = 0, freeBytes = 0;
        string storage;
        try
        {
            (totalBytes, freeBytes) = _device.GetDriveSpace(candidate);
            storage = totalBytes > 0 ? $"{FmtBytes(freeBytes)} free of {FmtBytes(totalBytes)}" : candidate;
        }
        catch
        {
            storage = candidate;
        }

        try
        {
            PiccoDevicePayload devPayload = _device.LoadAllDeviceData(candidate, ct);
            return new FullLoadSnapshot(drives, candidate, storage, totalBytes, freeBytes, true, local, devPayload);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return new FullLoadSnapshot(drives, null, "Disconnected", 0, 0, false, local, null);
        }
    }

    private void SetLoadingUiState(bool loading)
    {
        _isLoadingDevice = loading;
        if (DevRetryScanBtn is not null)
        {
            DevRetryScanBtn.IsEnabled = !loading;
            DevRetryScanBtn.Content = loading ? "Scanning…" : "↻ Retry Scan";
        }
    }

    private void LoadAllSync(string? initialBook = null, string? initialView = null)
    {
        FullLoadSnapshot snap = ProbeAndLoadSnapshot(CancellationToken.None);
        ApplySnapshotToUi(snap, initialBook, initialView, showToastOnChange: false);
    }

    private async Task LoadAllAsync(string? initialBook = null, string? initialView = null, bool showToastOnChange = false)
    {
        if (_appCts.IsCancellationRequested) return;
        if (Interlocked.CompareExchange(ref _loadInFlight, 1, 0) != 0)
        {
            if (showToastOnChange)
            {
                _reloadRequested = true;
                SetLoadingUiState(true);
            }
            return;
        }
        try
        {
            bool firstPass = true;
            do
            {
                _reloadRequested = false;
                int gen = Interlocked.Increment(ref _loadGeneration);
                SetLoadingUiState(true);
                FullLoadSnapshot snap = await Task.Run(() => ProbeAndLoadSnapshot(_appCts.Token), _appCts.Token);
                if (_appCts.IsCancellationRequested) return;
                if (gen != Volatile.Read(ref _loadGeneration)) continue;
                ApplySnapshotToUi(snap, firstPass ? initialBook : null, firstPass ? initialView : null, showToastOnChange);
                firstPass = false;
            }
            while (_reloadRequested && !_appCts.IsCancellationRequested);
        }
        catch (OperationCanceledException) { }
        finally
        {
            Interlocked.Exchange(ref _loadInFlight, 0);
            if (!_appCts.IsCancellationRequested)
                SetLoadingUiState(false);
        }
    }

    private void ApplySnapshotToUi(FullLoadSnapshot snap, string? initialBook, string? initialView, bool showToastOnChange)
    {
        bool? prev = _lastConnectedState;

        ApplyLocalPayload(snap.Local);

        _activeRoot = snap.SelectedRoot;
        _deviceTotalBytes = snap.TotalBytes;
        _deviceFreeBytes = snap.FreeBytes;
        _devicePayload = snap.Connected ? snap.Device : null;

        if (snap.Connected && _devicePayload is PiccoDevicePayload dp)
        {
            _lastConnectedState = true;
            NavDeviceDot.Fill = Brush("#10B981");

            OpenImportBtn.IsEnabled = true;
            SaveDeviceSettingsBtn.IsEnabled = true;
            SaveDeviceSettingsTocBtn.IsEnabled = true;
            ArtPushAndActivateCheck.IsEnabled = true;
            ImpAlsoPushPiccoCheck.IsEnabled = true;
            ArchiveAllCapturesBtn.IsEnabled = dp.Screenshots.Count > 0;

            RecomputeAndRenderAll();
            RenderDeviceSettings();

            if (!string.IsNullOrWhiteSpace(initialBook))
            {
                PiccoBookEntry? match = _books.FirstOrDefault(b => string.Equals(b.Filename, initialBook, StringComparison.OrdinalIgnoreCase));
                if (match is not null) OpenBookDetail(match);
            }
            else if (!string.IsNullOrWhiteSpace(initialView))
            {
                SwitchView(initialView);
            }

            if (showToastOnChange && prev == false)
            {
                string label = snap.Drives.FirstOrDefault(d => string.Equals(d.RootPath, _activeRoot, StringComparison.OrdinalIgnoreCase))?.ToString()
                    ?? _activeRoot
                    ?? "BOOX Picco";
                ShowToast($"Connected: {label}");
            }
        }
        else
        {
            ApplyDisconnectedState();
            if (!string.IsNullOrWhiteSpace(initialView))
                SwitchView(initialView);
            if (showToastOnChange && prev == true)
                ShowToast("BOOX Picco disconnected — working in offline Library mode.");
            else if (showToastOnChange && prev != true)
                ShowToast("No BOOX Picco found — working in offline Library mode.");
        }
    }

    private void ApplyLocalPayload(LocalLibraryPayload local)
    {
        _localPayload = local;
        _books = local.Books;
        _bookCoverPngs = local.BookCoverPngs;
        _wallpapers = local.Wallpapers;
        _wallpaperPngs = local.WallpaperPngs;
        _customFonts = local.CustomFonts;
        _windowsFonts = local.WindowsFonts;
        _archivedCaptures = local.ArchivedCaptures;
        _archivedCapturePngs = local.ArchivedCapturePngs;
    }

    private async Task RefreshLocalLibraryAsync()
    {
        if (_appCts.IsCancellationRequested) return;
        try
        {
            string libRoot = _libraryRoot;
            LocalLibraryPayload local = await Task.Run(() => _library.LoadLocalLibrary(libRoot, _device, _appCts.Token), _appCts.Token);
            if (_appCts.IsCancellationRequested || !string.Equals(libRoot, _libraryRoot, StringComparison.OrdinalIgnoreCase)) return;
            ApplyLocalPayload(local);
            RecomputeAndRenderAll();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ShowToast($"Library refresh error: {ex.Message}");
        }
    }

    private async Task RefreshDeviceOnlyAsync()
    {
        string? root = _activeRoot;
        if (string.IsNullOrWhiteSpace(root) || _appCts.IsCancellationRequested) return;
        try
        {
            (PiccoDevicePayload payload, long total, long free) = await Task.Run(() =>
            {
                var p = _device.LoadAllDeviceData(root, _appCts.Token);
                long tb = 0, fb = 0;
                try
                {
                    (tb, fb) = _device.GetDriveSpace(root);
                }
                catch { }
                return (p, tb, fb);
            }, _appCts.Token);

            if (_appCts.IsCancellationRequested || !string.Equals(root, _activeRoot, StringComparison.OrdinalIgnoreCase)) return;
            _devicePayload = payload;
            _deviceTotalBytes = total;
            _deviceFreeBytes = free;
            ArchiveAllCapturesBtn.IsEnabled = payload.Screenshots.Count > 0;
            RecomputeAndRenderAll();
            RenderDeviceSettings();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            ApplyDisconnectedState();
        }
    }

    private void RecomputeAndRenderAll()
    {
        if (IsDeviceConnected && _localPayload is not null && _devicePayload is not null)
        {
            _syncRoster = _library.BuildSyncRoster(_libraryRoot, _localPayload, _activeRoot!, _devicePayload);
            PruneTransferQueue();
        }
        else
        {
            _syncRoster.Clear();
            _transferQueue.Clear();
        }

        UpdateTopbarToolbars();
        RenderAllInMemoryViews();
    }

    private void RenderAllInMemoryViews()
    {
        RenderLibDeviceHintBanner();
        RenderBookCards();
        if (_activeBook is not null)
        {
            PiccoBookEntry? refreshed = _books.FirstOrDefault(b => string.Equals(b.Filename, _activeBook.Filename, StringComparison.OrdinalIgnoreCase));
            if (refreshed is not null)
            {
                _activeBook = refreshed;
                PopulateBookDetail(refreshed);
            }
        }
        if (_activeWallpaper is not null)
        {
            PiccoWallpaperEntry? refreshedWp = _wallpapers.FirstOrDefault(w => string.Equals(w.Filename, _activeWallpaper.Filename, StringComparison.OrdinalIgnoreCase));
            if (refreshedWp is not null)
            {
                _activeWallpaper = refreshedWp;
                PopulateArtDetail(refreshedWp);
            }
        }
        RefreshArtTargetBookCombo();
        RenderWallpapers();
        RenderFonts();
        RenderDeviceTransferView();
        RenderCapturesView();
        RenderStatsView();
    }

    private void PruneTransferQueue()
    {
        var rosterMap = _syncRoster.ToDictionary(
            i => PocketLibraryService.MakeSyncKey(i.Kind, i.Filename),
            StringComparer.OrdinalIgnoreCase
        );

        foreach (string key in _transferQueue.Keys.ToList())
        {
            if (!rosterMap.TryGetValue(key, out DeviceSyncItem? item))
            {
                _transferQueue.Remove(key);
                continue;
            }
            TransferAction act = _transferQueue[key].Action;
            bool valid = (item.Status, act) switch
            {
                (SyncItemStatus.LibraryOnly, TransferAction.Push) => true,
                (SyncItemStatus.DeviceOnly, TransferAction.Pull or TransferAction.RemoveFromDevice) => true,
                (SyncItemStatus.Modified, TransferAction.UpdateOnDevice or TransferAction.Pull or TransferAction.RemoveFromDevice) => true,
                (SyncItemStatus.OnBoth, TransferAction.RemoveFromDevice) => true,
                _ => false
            };
            if (!valid) _transferQueue.Remove(key);
        }
    }

    private DeviceSyncItem? FindSyncItem(SyncItemKind kind, string filename)
        => _syncRoster.FirstOrDefault(i => i.Kind == kind && string.Equals(i.Filename, filename, StringComparison.OrdinalIgnoreCase));

    private async void OnUsbPollTick(object? sender, EventArgs e)
    {
        if (_appCts.IsCancellationRequested || _loadInFlight != 0 || _isTransferring) return;
        if (Interlocked.CompareExchange(ref _pollInFlight, 1, 0) != 0) return;
        try
        {
            string? explicitRoot = _explicitRootArg;
            string? activeRoot = _activeRoot;
            (bool connected, string? root) = await Task.Run<(bool, string?)>(() =>
            {
                if (!string.IsNullOrWhiteSpace(explicitRoot))
                {
                    bool ok = _device.IsDeviceRootAccessible(explicitRoot, 700);
                    return ok ? (true, explicitRoot) : (false, null);
                }
                bool curAccessible = !string.IsNullOrWhiteSpace(activeRoot) && _device.IsDeviceRootAccessible(activeRoot, 700);
                if (curAccessible) return (true, activeRoot);
                var drives = _device.DetectPiccoDrives(700);
                return drives.Count > 0 ? (true, drives[0].RootPath) : (false, null);
            }, _appCts.Token);

            if (_appCts.IsCancellationRequested) return;
            bool changed = connected != (_lastConnectedState ?? false)
                || (connected && !string.Equals(root, _activeRoot, StringComparison.OrdinalIgnoreCase));

            if (changed)
            {
                await LoadAllAsync(showToastOnChange: true);
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _pollInFlight, 0);
        }
    }

    private void OnRefreshClicked(object? sender, RoutedEventArgs e) => _ = LoadAllAsync(showToastOnChange: true);

    // --- Shared Transfer Execution Pipeline ---

    private async Task RunTransfersAsync(IReadOnlyList<TransferOperation> ops, bool clearQueueOnFinish)
    {
        if (ops.Count == 0 || _isTransferring || !EnsureConnected()) return;
        string deviceRoot = _activeRoot!;
        string libRoot = _libraryRoot;

        _isTransferring = true;
        ApplyTransferBtn.IsEnabled = false;
        ClearTransferQueueBtn.IsEnabled = false;
        TransferProgressRow.IsVisible = true;
        TransferProgressBar.Value = 0;
        TransferStatusText.Text = "Starting…";

        try
        {
            TransferBatchResult res = await Task.Run(() =>
                _library.ExecuteTransfers(
                    libRoot,
                    deviceRoot,
                    ops,
                    _device,
                    (done, total, msg) =>
                    {
                        double pct = total > 0 ? (done * 100.0) / total : 100.0;
                        Dispatcher.UIThread.Post(() =>
                        {
                            TransferProgressBar.Value = pct;
                            TransferStatusText.Text = msg;
                        });
                    },
                    _appCts.Token
                ), _appCts.Token);

            if (clearQueueOnFinish) _transferQueue.Clear();

            var parts = new List<string>();
            if (res.Pushed > 0) parts.Add($"sent {res.Pushed}");
            if (res.Updated > 0) parts.Add($"updated {res.Updated}");
            if (res.Pulled > 0) parts.Add($"pulled {res.Pulled}");
            if (res.Removed > 0) parts.Add($"removed {res.Removed}");
            string summary = parts.Count > 0 ? $"Transfer complete: {string.Join(", ", parts)}" : "Transfer finished";
            if (res.ProgressBackedUp > 0) summary += $" · {res.ProgressBackedUp} progress backed up";
            if (res.ProgressRestored > 0) summary += $" · {res.ProgressRestored} progress restored";
            if (res.Errors.Count > 0) summary += $" · {res.Errors.Count} error(s)";
            ShowToast(summary);

            // Reload both local library and live device payload
            _isTransferring = false;
            await LoadAllAsync(showToastOnChange: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ShowToast($"Transfer failed: {ex.Message}");
        }
        finally
        {
            _isTransferring = false;
            TransferProgressRow.IsVisible = false;
            UpdateTransferBar();
        }
    }

    private Task RunSingleTransferAsync(TransferOperation op)
        => RunTransfersAsync(new[] { op }, clearQueueOnFinish: false);

    private async void OnPullAllDeviceOnlyClicked(object? sender, RoutedEventArgs e)
    {
        if (!EnsureConnected()) return;
        var ops = _syncRoster
            .Where(i => i.Status == SyncItemStatus.DeviceOnly)
            .Select(i => new TransferOperation(i.Kind, i.Filename, TransferAction.Pull, i.IsBundledFont))
            .ToList();
        if (ops.Count == 0)
        {
            ShowToast("Nothing device-only left to pull.");
            return;
        }
        await RunTransfersAsync(ops, clearQueueOnFinish: false);
    }

    // --- Library Books Grid ---

    private void RenderLibDeviceHintBanner()
    {
        if (!IsDeviceConnected)
        {
            LibDeviceHintBanner.IsVisible = false;
            return;
        }
        int devOnlyBooks = _syncRoster.Count(i => i.Kind == SyncItemKind.Book && i.Status == SyncItemStatus.DeviceOnly);
        int devOnlyWps = _syncRoster.Count(i => i.Kind == SyncItemKind.Wallpaper && i.Status == SyncItemStatus.DeviceOnly);
        int devOnlyFonts = _syncRoster.Count(i => i.Kind == SyncItemKind.Font && i.Status == SyncItemStatus.DeviceOnly);
        int total = devOnlyBooks + devOnlyWps + devOnlyFonts;
        if (total == 0)
        {
            LibDeviceHintBanner.IsVisible = false;
            return;
        }
        var bits = new List<string>();
        if (devOnlyBooks > 0) bits.Add($"{devOnlyBooks} book{(devOnlyBooks == 1 ? "" : "s")}");
        if (devOnlyWps > 0) bits.Add($"{devOnlyWps} sleep screen{(devOnlyWps == 1 ? "" : "s")}");
        if (devOnlyFonts > 0) bits.Add($"{devOnlyFonts} font{(devOnlyFonts == 1 ? "" : "s")}");
        LibDeviceHintText.Text = $"On connected Picco (not in Library yet): {string.Join(", ", bits)}";
        LibDeviceHintBanner.IsVisible = true;
    }

    private void OnSearchChanged(object? sender, TextChangedEventArgs e) => RenderBookCards();

    private void UpdateSortButtonVisuals()
    {
        void UpdateSortBtn(Button b, string m, string label)
        {
            bool active = _sortMode == m;
            b.Classes.Set("active", active);
            b.Content = $"{label} {(active ? (_sortAsc ? "↑" : "↓") : "↕")}";
        }
        UpdateSortBtn(SortTitleBtn, "title", "Title");
        UpdateSortBtn(SortAuthorBtn, "author", "Author");
        UpdateSortBtn(SortProgressBtn, "progress", "Progress");
    }

    private void OnSortClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string mode }) return;
        if (_sortMode == mode) _sortAsc = !_sortAsc;
        else
        {
            _sortMode = mode;
            _sortAsc = mode is "title" or "author";
        }

        UpdateSortButtonVisuals();
        RenderBookCards();
    }

    private static string MakeMonogram(string title)
    {
        string[] words = title.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => char.IsLetterOrDigit(w[0]))
            .ToArray();
        if (words.Length >= 2) return $"{char.ToUpperInvariant(words[0][0])}{char.ToUpperInvariant(words[1][0])}";
        if (words.Length == 1) return words[0].Length >= 2 ? words[0][..2].ToUpperInvariant() : words[0].ToUpperInvariant();
        return "BK";
    }

    private void RenderBookCards()
    {
        BooksWrapPanel.Children.Clear();
        string q = (SearchBox.Text ?? "").Trim();

        IEnumerable<PiccoBookEntry> list = _books;
        if (!string.IsNullOrEmpty(q))
        {
            list = list.Where(b =>
                b.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                b.Author.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                b.Filename.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        IOrderedEnumerable<PiccoBookEntry> sorted = _sortMode switch
        {
            "author" => _sortAsc ? list.OrderBy(b => b.Author, StringComparer.OrdinalIgnoreCase) : list.OrderByDescending(b => b.Author, StringComparer.OrdinalIgnoreCase),
            "progress" => _sortAsc ? list.OrderBy(b => b.ProgressPercent) : list.OrderByDescending(b => b.ProgressPercent),
            _ => _sortAsc ? list.OrderBy(b => b.Title, StringComparer.OrdinalIgnoreCase) : list.OrderByDescending(b => b.Title, StringComparer.OrdinalIgnoreCase),
        };

        var items = sorted.ToList();

        if (_books.Count == 0 && string.IsNullOrEmpty(q))
        {
            RenderEmptyLibraryCard();
            return;
        }

        foreach (PiccoBookEntry book in items)
        {
            BooksWrapPanel.Children.Add(BuildBookCard(book));
        }
    }

    private void RenderEmptyLibraryCard()
    {
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
        var importBtn = new Button { Classes = { "primaryPillBtn" }, Content = "+ Import Book" };
        importBtn.Click += OnOpenImportModalClicked;
        actions.Children.Add(importBtn);

        if (IsDeviceConnected && _syncRoster.Any(i => i.Kind == SyncItemKind.Book && i.Status == SyncItemStatus.DeviceOnly))
        {
            var pullBtn = new Button { Classes = { "secondaryPillBtn" }, Content = "Pull Books from Picco" };
            pullBtn.Click += OnPullAllDeviceOnlyClicked;
            actions.Children.Add(pullBtn);
        }

        BooksWrapPanel.Children.Add(new Border
        {
            Width = 540,
            Background = ResBrush("BgCardBrush", "#18181B"),
            BorderBrush = ResBrush("BorderBrushToken", "#2A2F3E"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(28, 24),
            Margin = new Thickness(0, 22, 0, 0),
            Child = new StackPanel
            {
                Spacing = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = "Your Pocket Shelf Library is empty", FontSize = 16, FontWeight = FontWeight.Bold, Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA"), HorizontalAlignment = HorizontalAlignment.Center },
                    new TextBlock
                    {
                        Text = "Import EPUB, Markdown, TXT, or RTF files into your local Library to edit covers, metadata, and convert to .opub offline — then push to your Picco from the Device tab.",
                        FontSize = 12,
                        Foreground = ResBrush("TextMutedBrush", "#A1A1AA"),
                        TextAlignment = TextAlignment.Center,
                        TextWrapping = TextWrapping.Wrap
                    },
                    new TextBlock { Text = _libraryRoot, FontSize = 10.5, FontFamily = new FontFamily("Consolas, monospace"), Foreground = ResBrush("TextMutedBrush", "#71717A"), HorizontalAlignment = HorizontalAlignment.Center },
                    actions
                }
            }
        });
    }

    private Control BuildBookCard(PiccoBookEntry book)
    {
        bool isEpub = book.Format == "EPUB";
        bool isTxt = book.Format == "TXT";
        Color accent = isEpub ? Color.Parse("#10B981") : isTxt ? Color.Parse("#F59E0B") : Color.Parse("#3B82F6");
        Color badgeFg = isEpub ? Color.Parse("#6EE7B7") : isTxt ? Color.Parse("#FCD34D") : Color.Parse("#93C5FD");

        var artHost = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 255,
            Background = ResBrush("PanelInnerBrush", "#0D1018"),
            ClipToBounds = true
        };

        _bookCoverPngs.TryGetValue(book.Filename, out byte[]? covPng);
        Bitmap? avCov = PngBytesToBitmap(covPng);
        if (avCov is not null)
        {
            var img = new Image
            {
                Source = avCov,
                Stretch = Stretch.UniformToFill,
            };
            RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
            artHost.Children.Add(img);
        }
        else
        {
            Color c60 = Color.Parse(ThemeService.Current.C60);
            Color c30 = Color.Parse(ThemeService.Current.C30);
            var grad = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(65, accent.R, accent.G, accent.B), 0),
                    new GradientStop(c30, 0.55),
                    new GradientStop(c60, 1.0),
                }
            };
            var monoBadge = new Border
            {
                Width = 48, Height = 48, CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(Color.FromArgb(40, accent.R, accent.G, accent.B)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(115, accent.R, accent.G, accent.B)),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new TextBlock
                {
                    Text = MakeMonogram(book.Title), FontSize = 16, FontWeight = FontWeight.ExtraBold,
                    Foreground = new SolidColorBrush(badgeFg),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            };
            var placeholderStack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(12),
                Spacing = 8,
                Children =
                {
                    monoBadge,
                    new Border
                    {
                        Width = 36, Height = 1,
                        Background = new SolidColorBrush(Color.FromArgb(95, accent.R, accent.G, accent.B)),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 2)
                    },
                    new TextBlock
                    {
                        Text = book.Title,
                        FontSize = 13.5,
                        FontWeight = FontWeight.Bold,
                        Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA"),
                        TextAlignment = TextAlignment.Center,
                        TextWrapping = TextWrapping.Wrap,
                        MaxLines = 4,
                        LineHeight = 18,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                }
            };
            if (!string.IsNullOrWhiteSpace(book.Author) && !string.Equals(book.Author, "Unknown", StringComparison.OrdinalIgnoreCase))
            {
                placeholderStack.Children.Add(new TextBlock
                {
                    Text = book.Author,
                    FontSize = 11.5,
                    FontWeight = FontWeight.Medium,
                    Foreground = ResBrush("TextMutedBrush", "#A1A1AA"),
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    MaxLines = 2,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }
            artHost.Children.Add(new Border
            {
                Background = grad,
                Padding = new Thickness(8),
                Child = new Border
                {
                    BorderBrush = new SolidColorBrush(Color.FromArgb(55, accent.R, accent.G, accent.B)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Child = placeholderStack
                }
            });
        }

        var surface = new Border
        {
            Classes = { "gameCoverSurface" },
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Child = artHost
        };

        var btn = new Button
        {
            Classes = { "gameCoverCardBtn" },
            Width = 170,
            Margin = new Thickness(0, 0, 14, 16),
            Content = surface
        };
        string tip = string.IsNullOrWhiteSpace(book.Author) || string.Equals(book.Author, "Unknown", StringComparison.OrdinalIgnoreCase)
            ? book.Title
            : $"{book.Title} — {book.Author}";
        ToolTip.SetTip(btn, tip);
        btn.Click += (_, _) => OpenBookDetail(book);
        return btn;
    }

    // --- Book Detail Hero Workspace (Local Library) ---
    private void OpenBookDetail(PiccoBookEntry book)
    {
        _activeBook = book;
        MetaSavedText.Text = "";

        PopulateBookDetail(book);
        SwitchDetailTab("info");
        SwitchView("detail");
    }

    private void PopulateBookDetail(PiccoBookEntry book)
    {
        bool isEpub = book.Format == "EPUB";
        bool isTxt = book.Format == "TXT";
        bool canConvertToOpub = isEpub || isTxt;
        HeroTitleText.Text = book.Title;
        HeroFormatText.Text = book.Format;
        HeroFormatBadge.Background = Brush(isEpub ? "#0B291E" : isTxt ? "#291F0B" : "#111D35");
        HeroFormatBadge.BorderBrush = Brush(isEpub ? "#10B981" : isTxt ? "#F59E0B" : "#3B82F6");
        HeroFormatText.Foreground = Brush(isEpub ? "#6EE7B7" : isTxt ? "#FCD34D" : "#93C5FD");
        HeroSubtitleText.Text = $"{book.Author} · {FmtBytes(book.SizeBytes)} · {book.ProgressPercent:0.0}% read";
        HeroMiniFallback.Text = MakeMonogram(book.Title);
        DetailMonogramText.Text = MakeMonogram(book.Title);

        _bookCoverPngs.TryGetValue(book.Filename, out byte[]? covPng);
        Bitmap? av = PngBytesToBitmap(covPng);
        if (av is not null)
        {
            HeroBackdropImage.Source = av;
            HeroBackdropImage.IsVisible = true;
            HeroMiniImage.Source = av;
            HeroMiniImage.IsVisible = true;
            HeroMiniFallback.IsVisible = false;
            DetailCoverImage.Source = av;
            DetailCoverImage.IsVisible = true;
            DetailCoverFallback.IsVisible = false;
        }
        else
        {
            HeroBackdropImage.IsVisible = false;
            HeroMiniImage.IsVisible = false;
            HeroMiniFallback.IsVisible = true;
            DetailCoverImage.IsVisible = false;
            DetailCoverFallback.IsVisible = true;
        }

        // Device Sync action in hero bar
        if (!IsDeviceConnected)
        {
            DetailSyncActionBtn.Content = "Send to Picco";
            DetailSyncActionBtn.IsEnabled = false;
            ToolTip.SetTip(DetailSyncActionBtn, "Connect BOOX Picco via USB Transfer Mode");
        }
        else
        {
            DeviceSyncItem? sync = FindSyncItem(SyncItemKind.Book, book.Filename);
            DetailSyncActionBtn.IsEnabled = true;
            switch (sync?.Status)
            {
                case SyncItemStatus.OnBoth:
                    DetailSyncActionBtn.Content = "Remove from Picco";
                    ToolTip.SetTip(DetailSyncActionBtn, "On BOOX Picco — click to remove (reading progress is backed up)");
                    break;
                case SyncItemStatus.Modified:
                    DetailSyncActionBtn.Content = "Update on Picco";
                    ToolTip.SetTip(DetailSyncActionBtn, "Modified in Library — click to update copy on Picco");
                    break;
                default:
                    DetailSyncActionBtn.Content = "Send to Picco";
                    ToolTip.SetTip(DetailSyncActionBtn, "Send this book to your connected BOOX Picco");
                    break;
            }
        }

        MetaTitleBox.Text = book.Title;
        MetaAuthorBox.Text = book.Author;
        MetaTitleBox.IsEnabled = isEpub;
        MetaAuthorBox.IsEnabled = isEpub;
        SaveMetaBtn.IsEnabled = isEpub;
        DetailOptBtn.IsEnabled = isEpub;
        DetailOptConvertBtn.IsEnabled = true;
        DOptDeleteEpubCheck.IsEnabled = true;
        DetailOptConvertBtn.Content = canConvertToOpub ? "Convert to Native .opub" : "Convert to Standard .epub";
        DOptDeleteEpubCheck.Content = book.Format switch
        {
            "EPUB" => "Delete original .epub after verified .opub conversion",
            "TXT" => "Delete original .txt after verified .opub conversion",
            _ => "Delete original .opub after verified .epub conversion"
        };
        DetailOptDescText.Text = isEpub
            ? "Shrinks embedded images to max 460px grayscale, enforces clean left-aligned CSS 2.1, or compiles directly to native .opub (works offline in Library)."
            : isTxt
                ? "Compiles this plain text file into a chaptered native .opub binary with table of contents and cover."
                : "This file is a compiled .opub binary. Convert back to standard .epub anytime while carrying over reading progress & stats.";

        KvFormatText.Text = book.Format;
        KvSizeText.Text = FmtBytes(book.SizeBytes);
        KvProgressText.Text = $"{book.ProgressPercent:0.0}%";
        KvCacheText.Text = book.HasCache ? $"Cached ({book.BookKey})" : "Local Library";
    }

    private async void OnDetailSyncActionClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeBook is null || !EnsureConnected()) return;
        DeviceSyncItem? sync = FindSyncItem(SyncItemKind.Book, _activeBook.Filename);
        TransferAction act = sync?.Status switch
        {
            SyncItemStatus.OnBoth => TransferAction.RemoveFromDevice,
            SyncItemStatus.Modified => TransferAction.UpdateOnDevice,
            _ => TransferAction.Push
        };
        await RunSingleTransferAsync(new TransferOperation(SyncItemKind.Book, _activeBook.Filename, act));
    }

    private void OnBackToLibraryClicked(object? sender, RoutedEventArgs e)
    {
        if (_currentView == "artdetail")
            _currentLibraryTab = "sleep";
        else
            _currentLibraryTab = "books";
        SwitchView("library");
    }

    private void OnDetailTabClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag }) SwitchDetailTab(tag);
    }

    private void SwitchDetailTab(string tag)
    {
        DetailInfoPanel.IsVisible = tag == "info";
        DetailOptimizePanel.IsVisible = tag == "optimize";
        DTabInfoBtn.Classes.Set("active", tag == "info");
        DTabOptBtn.Classes.Set("active", tag == "optimize");
    }

    private void OnEditBookCoverInStudioClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeBook is null) return;
        if (_isArtAdjusting) ExitArtAdjustMode(restoreSaved: true);
        _artTargetBookFilename = _activeBook.Filename;
        _artStudioMode = "cover";
        RefreshArtTargetBookCombo();

        var sidecar = _library.TryLoadArtSidecar(_libraryRoot, "cover", _activeBook.Filename);
        if (sidecar is { } sc)
        {
            _artSourceBmp?.Dispose();
            _artSourceBmp = sc.Master;
            _artLoadedSidecarKind = "cover";
            _artLoadedSidecarTarget = _activeBook.Filename;
            ApplyArtParamsToUi(sc.Params, isSleep: false);
            ArtPickedFileText.Text = string.IsNullOrWhiteSpace(sc.Params.SourceLabel)
                ? $"{_activeBook.Filename} (original preserved)"
                : sc.Params.SourceLabel;
        }

        SwitchView("artstudio");
    }

    private async void OnSaveMetadataClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeBook is null) return;
        string fn = _activeBook.Filename;
        string title = MetaTitleBox.Text ?? "";
        string author = MetaAuthorBox.Text ?? "";
        try
        {
            await Task.Run(() => _device.UpdateBookMetadata(_libraryRoot, fn, title, author), _appCts.Token);
            MetaSavedText.Text = "Saved ✓";
            ShowToast(IsDeviceConnected ? "Saved in Library — marked Modified for Picco" : "Metadata saved in Library");
            await RefreshLocalLibraryAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"Save failed: {ex.Message}");
        }
    }

    private async void OnDeleteBookClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeBook is null) return;
        string name = _activeBook.Filename;
        await Task.Run(() => _device.DeleteBook(_libraryRoot, name), _appCts.Token);
        _activeBook = null;
        ShowToast($"Deleted {name} from Library");
        await RefreshLocalLibraryAsync();
        SwitchView("library");
    }

    private async void OnDetailConvertOpubClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeBook is null) return;
        PiccoBookEntry srcBook = _activeBook;
        bool isToOpub = srcBook.Format is "EPUB" or "TXT";
        bool deleteOrig = DOptDeleteEpubCheck.IsChecked ?? false;
        bool stripToc = DOptTocCheck.IsChecked ?? false;
        bool carryProgress = _appSettings.CarryOverProgressOnConvert;

        DetailOptConvertBtn.IsEnabled = false;
        DetailOptConvertBtn.Content = "Converting…";
        try
        {
            OpubConvertResult res;
            if (isToOpub)
            {
                var opts = new OpubConvertOptions(AlignMode: "left", TextIndentEm: 0f, CoverStyle: "smart", StripToc: stripToc);
                res = await Task.Run(() =>
                    _device.ConvertDeviceEpubToOpub(_libraryRoot, srcBook.Filename, opts, deleteOrig, carryProgress), _appCts.Token);
            }
            else
            {
                res = await Task.Run(() =>
                    _device.ConvertDeviceOpubToEpub(_libraryRoot, srcBook.Filename, deleteOrig, carryProgress), _appCts.Token);
            }

            await RefreshLocalLibraryAsync();
            string newFilename = Path.GetFileName(res.OutputPath);
            PiccoBookEntry? newEntry = _books.FirstOrDefault(b => string.Equals(b.Filename, newFilename, StringComparison.OrdinalIgnoreCase));
            if (newEntry is not null) OpenBookDetail(newEntry);
            ShowToast($"Compiled {newFilename} ({res.ChapterCount} ch, {FmtBytes(res.OutputBytes)}) in Library");
        }
        catch (Exception ex)
        {
            ShowToast($"Convert failed: {ex.Message}");
        }
        finally
        {
            DetailOptConvertBtn.IsEnabled = true;
            if (_activeBook is not null)
                DetailOptConvertBtn.Content = _activeBook.Format is "EPUB" or "TXT" ? "Convert to Native .opub" : "Convert to Standard .epub";
        }
    }

    private async void OnOptimizeBookClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeBook is null) return;
        string fn = _activeBook.Filename;
        var opts = new PiccoOptimizeOptions(
            DOptImagesCheck.IsChecked ?? true,
            DOptCssCheck.IsChecked ?? true,
            DOptTocCheck.IsChecked ?? false
        );
        try
        {
            var stats = await Task.Run(() => _device.OptimizeExistingBook(_libraryRoot, fn, opts), _appCts.Token);
            ShowToast($"Optimized in Library: {FmtBytes(stats.OriginalBytes)} → {FmtBytes(stats.OptimizedBytes)} ({stats.ImagesOptimized} imgs)");
            await RefreshLocalLibraryAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"Optimize failed: {ex.Message}");
        }
    }

    // --- Art Studio (Book Covers 480×720 & Sleep Art 480×800 .opg) ---
    private static string ComboTag(ComboBox cb, string fallback)
        => (cb.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? fallback;

    private void OnOpenArtStudioSleepClicked(object? sender, RoutedEventArgs e)
    {
        _artStudioMode = "sleep";
        SwitchView("artstudio");
    }

    private void OnArtStudioModeClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string mode }) return;
        _artStudioMode = mode == "sleep" ? "sleep" : "cover";
        UpdateArtStudioModeUi();
    }

    private void UpdateArtStudioModeUi()
    {
        if (_isArtAdjusting) ExitArtAdjustMode(restoreSaved: true);
        bool isSleep = _artStudioMode == "sleep";
        ArtModeCoverBtn.Classes.Set("active", !isSleep);
        ArtModeSleepBtn.Classes.Set("active", isSleep);

        ArtCoverTargetPanel.IsVisible = !isSleep;
        ArtCoverFooterPanel.IsVisible = !isSleep;
        ArtSleepTargetPanel.IsVisible = isSleep;
        ArtSleepFooterPanel.IsVisible = isSleep;

        ArtPreviewFrame.Width = isSleep ? 204 : 210;
        ArtPreviewFrame.Height = isSleep ? 340 : 315;

        UpdateArtStudioPreview();
        UpdateArtStudioButtons();
    }

    private void RefreshArtTargetBookCombo()
    {
        if (ArtTargetBookCombo is null) return;
        _suppressArtEvents = true;
        try
        {
            ArtTargetBookCombo.Items.Clear();
            if (_books.Count == 0)
            {
                ArtTargetBookCombo.Items.Add(new ComboBoxItem { Content = "No books in Library", Tag = "" });
                ArtTargetBookCombo.SelectedIndex = 0;
                ArtTargetBookCombo.IsEnabled = false;
                _artTargetBookFilename = null;
                return;
            }

            ArtTargetBookCombo.IsEnabled = true;
            int selectIdx = 0;
            for (int i = 0; i < _books.Count; i++)
            {
                PiccoBookEntry b = _books[i];
                ArtTargetBookCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"{b.Title} ({b.Format})",
                    Tag = b.Filename
                });
                if (!string.IsNullOrWhiteSpace(_artTargetBookFilename) &&
                    string.Equals(b.Filename, _artTargetBookFilename, StringComparison.OrdinalIgnoreCase))
                {
                    selectIdx = i;
                }
            }
            ArtTargetBookCombo.SelectedIndex = selectIdx;
            _artTargetBookFilename = _books[selectIdx].Filename;
        }
        finally
        {
            _suppressArtEvents = false;
        }
        UpdateArtStudioButtons();
    }

    private PiccoBookEntry? GetSelectedArtTargetBook()
    {
        if (string.IsNullOrWhiteSpace(_artTargetBookFilename)) return null;
        return _books.FirstOrDefault(b => string.Equals(b.Filename, _artTargetBookFilename, StringComparison.OrdinalIgnoreCase));
    }

    private void OnArtTargetBookChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressArtEvents || ArtTargetBookCombo is null) return;
        string? tag = (ArtTargetBookCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        _artTargetBookFilename = string.IsNullOrWhiteSpace(tag) ? null : tag;
        UpdateArtStudioButtons();
    }

    private async void OnArtPickImageClicked(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose Image or .opg for Art Studio",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Images & BOOX .opg") { Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp", "*.gif", "*.opg" } },
                FilePickerFileTypes.ImageAll
            }
        });
        if (files.Count == 0) return;
        string? local = files[0].TryGetLocalPath();
        if (string.IsNullOrEmpty(local)) return;
        SKBitmap? decoded;
        if (Path.GetExtension(local).Equals(".opg", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                OpgDecoded dec = PiccoFormatsService.DecodeOpg(File.ReadAllBytes(local));
                dec.Middle.Dispose();
                dec.Small.Dispose();
                dec.Tiny.Dispose();
                decoded = dec.Origin;
            }
            catch (Exception ex)
            {
                ShowToast($"Could not decode .opg file: {ex.Message}");
                return;
            }
        }
        else
        {
            decoded = SKBitmap.Decode(local);
        }
        if (decoded is null)
        {
            ShowToast("Could not decode image file.");
            return;
        }
        if (_isArtAdjusting) ExitArtAdjustMode(restoreSaved: true);
        _artSourceBmp?.Dispose();
        _artSourceBmp = decoded;
        _artPanX = 0.0;
        _artPanY = 0.0;
        _artZoom = 1.0;
        _artLoadedSidecarKind = null;
        _artLoadedSidecarTarget = null;
        ArtPickedFileText.Text = Path.GetFileName(local);
        if (string.IsNullOrWhiteSpace(ArtWpNameBox.Text))
            ArtWpNameBox.Text = Path.GetFileNameWithoutExtension(local);
        UpdateArtStudioPreview();
        UpdateArtStudioButtons();
    }

    private ArtEditParameters BuildCurrentArtParams()
    {
        bool isSleep = _artStudioMode == "sleep";
        return new ArtEditParameters(
            PanX: _artPanX,
            PanY: _artPanY,
            Zoom: _artZoom,
            Fit: ComboTag(ArtFitCombo, "cover"),
            Style: ComboTag(ArtStyleCombo, "smart"),
            Invert: ArtInvertCheck.IsChecked ?? false,
            Frame: ArtFrameCheck.IsChecked ?? false,
            AutoTrim: ArtAutoTrimCheck?.IsChecked ?? _appSettings.AutoTrimArtBorders,
            Title: isSleep ? (ArtWpCaptionBox.Text ?? "") : (ArtBannerTitleBox.Text ?? ""),
            Author: isSleep ? "" : (ArtBannerAuthorBox.Text ?? ""),
            SourceLabel: ArtPickedFileText.Text ?? ""
        );
    }

    private void SelectComboByTag(ComboBox cb, string tag)
    {
        for (int i = 0; i < cb.Items.Count; i++)
        {
            if (cb.Items[i] is ComboBoxItem cbi &&
                string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedIndex = i;
                return;
            }
        }
    }

    private void ApplyArtParamsToUi(ArtEditParameters p, bool isSleep)
    {
        _suppressArtEvents = true;
        try
        {
            _artPanX = Math.Clamp(p.PanX, -1.0, 1.0);
            _artPanY = Math.Clamp(p.PanY, -1.0, 1.0);
            _artZoom = Math.Clamp(p.Zoom, 1.0, 3.0);
            SelectComboByTag(ArtFitCombo, p.Fit);
            SelectComboByTag(ArtStyleCombo, p.Style);
            ArtInvertCheck.IsChecked = p.Invert;
            ArtFrameCheck.IsChecked = p.Frame;
            if (ArtAutoTrimCheck is not null)
                ArtAutoTrimCheck.IsChecked = p.AutoTrim;
            if (isSleep)
            {
                ArtWpCaptionBox.Text = p.Title;
            }
            else
            {
                ArtBannerTitleBox.Text = p.Title;
                ArtBannerAuthorBox.Text = p.Author;
            }
        }
        finally
        {
            _suppressArtEvents = false;
        }
    }

    private (string Kind, string? Target) GetCurrentArtSidecarKey()
    {
        if (_artStudioMode == "sleep")
        {
            string raw = (ArtWpNameBox?.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(raw)) return ("sleep", null);
            string fn = raw.EndsWith(".opg", StringComparison.OrdinalIgnoreCase) ? raw : raw + ".opg";
            return ("sleep", fn);
        }
        return ("cover", GetSelectedArtTargetBook()?.Filename);
    }

    private bool HasCurrentTargetSidecar()
    {
        var (kind, target) = GetCurrentArtSidecarKey();
        return target is not null && _library.HasArtSidecar(_libraryRoot, kind, target);
    }

    private bool TrySilentReinjectSidecar()
    {
        var (kind, target) = GetCurrentArtSidecarKey();
        if (target is null) return false;

        bool shouldReinject = _artSourceBmp is null ||
            (string.Equals(_artLoadedSidecarKind, kind, StringComparison.OrdinalIgnoreCase) &&
             string.Equals(_artLoadedSidecarTarget, target, StringComparison.OrdinalIgnoreCase));
        if (!shouldReinject) return false;

        var loaded = _library.TryLoadArtSidecar(_libraryRoot, kind, target);
        if (loaded is not { } sc) return false;

        bool wasEmpty = _artSourceBmp is null;
        _artSourceBmp?.Dispose();
        _artSourceBmp = sc.Master;
        _artLoadedSidecarKind = kind;
        _artLoadedSidecarTarget = target;
        if (wasEmpty)
        {
            ApplyArtParamsToUi(sc.Params, isSleep: kind == "sleep");
            ArtPickedFileText.Text = string.IsNullOrWhiteSpace(sc.Params.SourceLabel)
                ? $"{target} (original preserved)"
                : sc.Params.SourceLabel;
        }
        else
        {
            _artPanX = Math.Clamp(sc.Params.PanX, -1.0, 1.0);
            _artPanY = Math.Clamp(sc.Params.PanY, -1.0, 1.0);
            _artZoom = Math.Clamp(sc.Params.Zoom, 1.0, 3.0);
        }
        return true;
    }

    private void PrepareAdjustWorkBitmap()
    {
        _adjustWorkBmp?.Dispose();
        _adjustWorkBmp = null;
        if (_artSourceBmp is null) return;

        SKBitmap gray;
        if (_artSourceBmp.ColorType == SKColorType.Gray8)
        {
            gray = _artSourceBmp.Copy();
        }
        else
        {
            gray = new SKBitmap(_artSourceBmp.Width, _artSourceBmp.Height, SKColorType.Gray8, SKAlphaType.Opaque);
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
            canvas.DrawBitmap(_artSourceBmp, 0, 0, paint);
        }

        bool autoTrim = ArtAutoTrimCheck?.IsChecked ?? _appSettings.AutoTrimArtBorders;
        if (autoTrim)
        {
            SKBitmap? trimmed = PiccoFormatsService.TrimSolidBorders(gray);
            if (trimmed is not null)
            {
                gray.Dispose();
                gray = trimmed;
            }
        }
        _adjustWorkBmp = gray;
    }

    private void UpdateAdjustHintText()
    {
        if (ArtAdjustHintText is not null)
            ArtAdjustHintText.Text = $"Drag to move · Scroll to zoom · {Math.Round(_artZoom * 100)}%";
    }

    private void RenderAdjustPreviewFast()
    {
        if (!_isArtAdjusting || _adjustWorkBmp is null) return;
        bool isSleep = _artStudioMode == "sleep";
        int w = isSleep ? 240 : 240;
        int h = isSleep ? 400 : 360;
        using SKBitmap fast = PiccoFormatsService.RenderFastAdjustFrame(
            _adjustWorkBmp, w, h,
            ComboTag(ArtFitCombo, "cover"),
            _artPanX, _artPanY, _artZoom,
            ArtInvertCheck.IsChecked ?? false
        );
        ArtPreviewImg.Source = PiccoFormatsService.ToAvaloniaBitmap(fast);
        ArtPreviewImg.IsVisible = true;
        ArtPreviewEmpty.IsVisible = false;
    }

    private void OnArtAdjustClicked(object? sender, RoutedEventArgs e)
    {
        TrySilentReinjectSidecar();
        if (_artSourceBmp is null) return;

        _savedPanX = _artPanX;
        _savedPanY = _artPanY;
        _savedZoom = _artZoom;
        _isArtAdjusting = true;

        PrepareAdjustWorkBitmap();

        ArtAdjustBtn.IsVisible = false;
        ArtAdjustActivePanel.IsVisible = true;
        ArtAdjustHintText.IsVisible = true;
        ArtAdjustGridOverlay.IsVisible = true;
        ArtPreviewFrame.Cursor = new Cursor(StandardCursorType.SizeAll);
        UpdateAdjustHintText();
        RenderAdjustPreviewFast();
    }

    private async void OnArtAdjustSaveClicked(object? sender, RoutedEventArgs e)
    {
        ExitArtAdjustMode(restoreSaved: false);
        UpdateArtStudioPreview();

        if (_artSourceBmp is null) return;
        var (kind, target) = GetCurrentArtSidecarKey();
        if (target is not null &&
            string.Equals(_artLoadedSidecarKind, kind, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_artLoadedSidecarTarget, target, StringComparison.OrdinalIgnoreCase))
        {
            if (kind == "sleep" && File.Exists(Path.Combine(_libraryRoot, "images", target)))
            {
                await SaveCurrentSleepArtAsync(target, pushAndActivate: false, silentToastPrefix: "Saved framing to");
                return;
            }
            if (kind == "cover" && GetSelectedArtTargetBook() is PiccoBookEntry book)
            {
                await ApplyCurrentCoverAsync(book, customToast: $"Saved cover framing to {book.Title}");
                return;
            }
        }
        ShowToast(_artStudioMode == "sleep"
            ? "Framing updated — click Save .opg to Art Library when ready"
            : "Framing updated — click Apply Cover to Book when ready");
    }

    private void OnArtAdjustCancelClicked(object? sender, RoutedEventArgs e)
    {
        ExitArtAdjustMode(restoreSaved: true);
        UpdateArtStudioPreview();
    }

    private void ExitArtAdjustMode(bool restoreSaved)
    {
        if (restoreSaved)
        {
            _artPanX = _savedPanX;
            _artPanY = _savedPanY;
            _artZoom = _savedZoom;
        }
        _isArtAdjusting = false;
        _isArtDragging = false;
        _adjustWorkBmp?.Dispose();
        _adjustWorkBmp = null;

        if (ArtAdjustBtn is not null) ArtAdjustBtn.IsVisible = true;
        if (ArtAdjustActivePanel is not null) ArtAdjustActivePanel.IsVisible = false;
        if (ArtAdjustHintText is not null) ArtAdjustHintText.IsVisible = false;
        if (ArtAdjustGridOverlay is not null) ArtAdjustGridOverlay.IsVisible = false;
        if (ArtPreviewFrame is not null) ArtPreviewFrame.Cursor = Cursor.Default;
    }

    private void OnArtPreviewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_isArtAdjusting || _adjustWorkBmp is null) return;
        if (!e.GetCurrentPoint(ArtPreviewFrame).Properties.IsLeftButtonPressed) return;
        _isArtDragging = true;
        _artDragLastPos = e.GetPosition(ArtPreviewFrame);
        e.Pointer.Capture(ArtPreviewFrame);
        e.Handled = true;
    }

    private void OnArtPreviewPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isArtAdjusting || !_isArtDragging || _adjustWorkBmp is null) return;
        Point cur = e.GetPosition(ArtPreviewFrame);
        double dx = cur.X - _artDragLastPos.X;
        double dy = cur.Y - _artDragLastPos.Y;
        _artDragLastPos = cur;

        double targetW = ArtPreviewFrame.Width;
        double targetH = ArtPreviewFrame.Height;
        string fit = ComboTag(ArtFitCombo, "cover");
        double z = Math.Clamp(_artZoom, 1.0, 3.0);

        if (fit == "contain")
        {
            double fullH = _artStudioMode == "sleep" ? 800.0 : 720.0;
            double padX = 24.0 * (targetW / 480.0);
            double padY = 24.0 * (targetH / fullH);
            double scale = Math.Min((targetW - padX) / _adjustWorkBmp.Width, (targetH - padY) / _adjustWorkBmp.Height) * z;
            double travelX = Math.Abs(_adjustWorkBmp.Width * scale - targetW);
            double travelY = Math.Abs(_adjustWorkBmp.Height * scale - targetH);
            if (travelX > 0.5) _artPanX = Math.Clamp(_artPanX + (2.0 * dx) / travelX, -1.0, 1.0);
            if (travelY > 0.5) _artPanY = Math.Clamp(_artPanY + (2.0 * dy) / travelY, -1.0, 1.0);
        }
        else
        {
            double scale = Math.Max(targetW / _adjustWorkBmp.Width, targetH / _adjustWorkBmp.Height) * z;
            double overflowX = _adjustWorkBmp.Width * scale - targetW;
            double overflowY = _adjustWorkBmp.Height * scale - targetH;
            if (overflowX > 0.5) _artPanX = Math.Clamp(_artPanX + (2.0 * dx) / overflowX, -1.0, 1.0);
            if (overflowY > 0.5) _artPanY = Math.Clamp(_artPanY + (2.0 * dy) / overflowY, -1.0, 1.0);
        }

        RenderAdjustPreviewFast();
        e.Handled = true;
    }

    private void OnArtPreviewPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isArtDragging) return;
        _isArtDragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnArtPreviewPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!_isArtAdjusting || _adjustWorkBmp is null) return;
        double step = e.Delta.Y > 0 ? 0.1 : -0.1;
        _artZoom = Math.Clamp(Math.Round(_artZoom + step, 2), 1.0, 3.0);
        UpdateAdjustHintText();
        RenderAdjustPreviewFast();
        e.Handled = true;
    }

    private void OnArtPreviewDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (!_isArtAdjusting || _adjustWorkBmp is null) return;
        _artPanX = 0.0;
        _artPanY = 0.0;
        _artZoom = 1.0;
        UpdateAdjustHintText();
        RenderAdjustPreviewFast();
    }

    private void OnArtOptionChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressArtEvents) return;
        if (_isArtAdjusting)
        {
            PrepareAdjustWorkBitmap();
            RenderAdjustPreviewFast();
            return;
        }
        UpdateArtStudioPreview();
    }

    private void OnArtOptionTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressArtEvents || _isArtAdjusting) return;
        UpdateArtStudioPreview();
    }

    private void UpdateArtStudioPreview()
    {
        if (ArtPreviewImg is null || ArtPreviewEmpty is null) return;
        if (_isArtAdjusting)
        {
            RenderAdjustPreviewFast();
            return;
        }
        if (_artSourceBmp is null)
        {
            ArtPreviewImg.IsVisible = false;
            ArtPreviewEmpty.IsVisible = true;
            return;
        }

        bool isSleep = _artStudioMode == "sleep";
        int w = 480;
        int h = isSleep ? 800 : 720;
        string title = isSleep ? (ArtWpCaptionBox.Text ?? "") : (ArtBannerTitleBox.Text ?? "");
        string author = isSleep ? "" : (ArtBannerAuthorBox.Text ?? "");

        using SKBitmap preview = PiccoFormatsService.ProcessEinkImage(
            _artSourceBmp, w, h,
            ComboTag(ArtFitCombo, "cover"),
            ComboTag(ArtStyleCombo, "smart"),
            ArtInvertCheck.IsChecked ?? false,
            title, author,
            ArtFrameCheck.IsChecked ?? true,
            autoTrimBorders: ArtAutoTrimCheck?.IsChecked ?? _appSettings.AutoTrimArtBorders,
            panX: _artPanX,
            panY: _artPanY,
            zoom: _artZoom
        );
        ArtPreviewImg.Source = PiccoFormatsService.ToAvaloniaBitmap(preview);
        ArtPreviewImg.IsVisible = true;
        ArtPreviewEmpty.IsVisible = false;
    }

    private void UpdateArtStudioButtons()
    {
        if (ArtApplyCoverBtn is not null)
            ArtApplyCoverBtn.IsEnabled = _artSourceBmp is not null && GetSelectedArtTargetBook() is not null;
        if (ArtSaveSleepBtn is not null)
            ArtSaveSleepBtn.IsEnabled = _artSourceBmp is not null;
        if (ArtAdjustBtn is not null)
            ArtAdjustBtn.IsEnabled = _artSourceBmp is not null || HasCurrentTargetSidecar();
    }

    private async Task ApplyCurrentCoverAsync(PiccoBookEntry targetBook, string? customToast = null)
    {
        if (_artSourceBmp is null) return;
        ArtEditParameters editParams = BuildCurrentArtParams();
        using SKBitmap processed = PiccoFormatsService.ProcessEinkImage(
            _artSourceBmp, 480, 720,
            editParams.Fit,
            editParams.Style,
            editParams.Invert,
            editParams.Title,
            editParams.Author,
            editParams.Frame,
            autoTrimBorders: editParams.AutoTrim,
            panX: editParams.PanX,
            panY: editParams.PanY,
            zoom: editParams.Zoom
        );
        using SKBitmap masterCopy = _artSourceBmp.Copy();
        await Task.Run(() =>
        {
            _device.ApplyCustomCover(_libraryRoot, targetBook, processed);
            _library.SaveArtSidecar(_libraryRoot, "cover", targetBook.Filename, masterCopy, editParams);
        }, _appCts.Token);
        _artLoadedSidecarKind = "cover";
        _artLoadedSidecarTarget = targetBook.Filename;

        bool onPicco = FindSyncItem(SyncItemKind.Book, targetBook.Filename) is { Status: SyncItemStatus.OnBoth or SyncItemStatus.Modified };
        ShowToast(customToast ?? (onPicco ? "Cover updated in Library — marked Modified for Picco" : "Cover applied in Library"));
        await RefreshLocalLibraryAsync();
    }

    private async void OnArtApplyCoverClicked(object? sender, RoutedEventArgs e)
    {
        if (_isArtAdjusting) ExitArtAdjustMode(restoreSaved: false);
        PiccoBookEntry? targetBook = GetSelectedArtTargetBook();
        if (targetBook is null || _artSourceBmp is null) return;
        await ApplyCurrentCoverAsync(targetBook);
    }

    private async Task SaveCurrentSleepArtAsync(string name, bool pushAndActivate, string? silentToastPrefix = null)
    {
        if (_artSourceBmp is null) return;
        ArtEditParameters editParams = BuildCurrentArtParams();
        using SKBitmap processed = PiccoFormatsService.ProcessEinkImage(
            _artSourceBmp, 480, 800,
            editParams.Fit,
            editParams.Style,
            editParams.Invert,
            editParams.Title, "",
            editParams.Frame,
            autoTrimBorders: editParams.AutoTrim,
            panX: editParams.PanX,
            panY: editParams.PanY,
            zoom: editParams.Zoom
        );
        using SKBitmap masterCopy = _artSourceBmp.Copy();
        string outName = await Task.Run(() =>
        {
            string saved = _device.SaveWallpaperOpg(_libraryRoot, name, processed, setAsSleep: false);
            _library.SaveArtSidecar(_libraryRoot, "sleep", saved, masterCopy, editParams);
            return saved;
        }, _appCts.Token);
        _artLoadedSidecarKind = "sleep";
        _artLoadedSidecarTarget = outName;

        ShowToast(silentToastPrefix is not null
            ? $"{silentToastPrefix} {outName}"
            : $"Saved {outName} to Art Library (502,864 B)");
        await RefreshLocalLibraryAsync();

        if (pushAndActivate && IsDeviceConnected)
        {
            await RunSingleTransferAsync(new TransferOperation(SyncItemKind.Wallpaper, outName, TransferAction.Push));
            if (IsDeviceConnected)
            {
                await Task.Run(() => _device.SetActiveSleepWallpaper(_activeRoot!, outName), _appCts.Token);
                await RefreshDeviceOnlyAsync();
            }
        }
    }

    private async void OnArtSaveSleepClicked(object? sender, RoutedEventArgs e)
    {
        if (_isArtAdjusting) ExitArtAdjustMode(restoreSaved: false);
        if (_artSourceBmp is null) return;
        string name = string.IsNullOrWhiteSpace(ArtWpNameBox.Text) ? "wallpaper" : ArtWpNameBox.Text.Trim();
        bool pushAndActivate = IsDeviceConnected && (ArtPushAndActivateCheck.IsChecked ?? false);
        await SaveCurrentSleepArtAsync(name, pushAndActivate);
    }

    // --- Online Cover Picker Overlay (loads into Art Studio) ---
    private void OnOpenOnlineCoverPickerClicked(object? sender, RoutedEventArgs e)
    {
        PiccoBookEntry? target = _artStudioMode == "cover" ? GetSelectedArtTargetBook() : null;
        if (target is not null)
        {
            string clean = target.Title.StartsWith("BW ", StringComparison.OrdinalIgnoreCase) ? target.Title[3..].Trim() : target.Title;
            OlQueryBox.Text = target.Author == "Unknown" ? clean : $"{clean} {target.Author}";
            OlModalSubText.Text = $"Target: {target.Filename} · Click any cover to load into Art Studio";
        }
        else
        {
            OlQueryBox.Text = (ArtWpNameBox.Text ?? "").Trim();
            OlModalSubText.Text = "Click any cover to load into Art Studio";
        }
        OlModalTitleText.Text = $"Choose Cover Online · {PiccoAppSettings.DescribeSource(_appSettings.CoverScraperSource)}";
        OnlineCoverOverlay.IsVisible = true;
        _ = RunOnlineSearchAsync();
    }

    private void OnCloseOnlineCoverClicked(object? sender, RoutedEventArgs e) => OnlineCoverOverlay.IsVisible = false;
    private void OnCloseOnlineCoverBackdrop(object? sender, PointerPressedEventArgs e) => OnlineCoverOverlay.IsVisible = false;
    private void OnOlSearchClicked(object? sender, RoutedEventArgs e) => _ = RunOnlineSearchAsync();
    private void OnOlQueryKeyDown(object? sender, KeyEventArgs e) { if (e.Key == Key.Enter) _ = RunOnlineSearchAsync(); }

    private async Task RunOnlineSearchAsync()
    {
        string q = (OlQueryBox.Text ?? "").Trim();
        OlResultsWrapPanel.Children.Clear();
        if (string.IsNullOrEmpty(q)) return;
        string srcMode = _appSettings.CoverScraperSource;
        OlStatusText.Text = $"Searching {PiccoAppSettings.DescribeSource(srcMode)}…";
        try
        {
            var hits = await PiccoFormatsService.SearchCoversAsync(q, srcMode, 12, _appCts.Token);
            OlStatusText.Text = hits.Count > 0 ? $"Found {hits.Count} cover(s) — click any to load into Art Studio:" : "No covers found.";
            foreach (CoverSearchHit hit in hits)
            {
                var thumbImg = new Image { Width = 122, Height = 183, Stretch = Stretch.UniformToFill };
                var card = new Button
                {
                    Classes = { "gameCoverCardBtn" },
                    Width = 136,
                    Margin = new Thickness(0, 0, 10, 10),
                    Content = new Border
                    {
                        Background = ResBrush("PanelInnerBrush", "#0F1118"),
                        BorderBrush = ResBrush("BorderBrushToken", "#252834"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(6),
                        Child = new StackPanel
                        {
                            Spacing = 4,
                            Children =
                            {
                                thumbImg,
                                new TextBlock { Text = hit.Title, FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = ResBrush("TextPrimaryBrush", "#F8FAFC"), TextTrimming = TextTrimming.CharacterEllipsis },
                                new TextBlock { Text = $"{hit.Author} {hit.Year} · {hit.Source}".Trim(), FontSize = 9.5, Foreground = ResBrush("TextMutedBrush", "#64748B"), TextTrimming = TextTrimming.CharacterEllipsis }
                            }
                        }
                    }
                };
                card.Click += async (_, _) =>
                {
                    OlStatusText.Text = $"Downloading cover from {hit.Source}…";
                    try
                    {
                        SKBitmap raw = await PiccoFormatsService.FetchCoverBitmapAsync(hit, _appCts.Token);
                        if (_isArtAdjusting) ExitArtAdjustMode(restoreSaved: false);
                        _artSourceBmp?.Dispose();
                        _artSourceBmp = raw;
                        _artPanX = 0.0;
                        _artPanY = 0.0;
                        _artZoom = 1.0;
                        _artLoadedSidecarKind = null;
                        _artLoadedSidecarTarget = null;
                        ArtPickedFileText.Text = $"{hit.Title} ({hit.Source})";
                        if (string.IsNullOrWhiteSpace(ArtWpNameBox.Text))
                            ArtWpNameBox.Text = hit.Title;
                        OnlineCoverOverlay.IsVisible = false;
                        UpdateArtStudioPreview();
                        UpdateArtStudioButtons();
                        ShowToast("Loaded cover into Art Studio");
                    }
                    catch (Exception ex)
                    {
                        OlStatusText.Text = $"Download failed: {ex.Message}";
                    }
                };
                OlResultsWrapPanel.Children.Add(card);
                _ = LoadRemoteThumbAsync(hit.ThumbUrl, thumbImg, _appCts.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            OlStatusText.Text = $"Search failed: {ex.Message}";
        }
    }

    private static async Task LoadRemoteThumbAsync(string url, Image target, CancellationToken ct)
    {
        try
        {
            using SKBitmap? bmp = await PiccoFormatsService.TryFetchBytesImageAsync(url, ct);
            if (bmp is not null)
            {
                Bitmap av = PiccoFormatsService.ToAvaloniaBitmap(bmp);
                Dispatcher.UIThread.Post(() => target.Source = av);
            }
        }
        catch { }
    }

    // --- Import Book Modal (to Local Library, optional push to Picco) ---
    private void OnOpenImportModalClicked(object? sender, RoutedEventArgs e)
    {
        ImpConvertOpubCheck.IsChecked = _appSettings.ConvertToOpubOnImport;
        ImpAlsoPushPiccoCheck.IsEnabled = IsDeviceConnected;
        if (!IsDeviceConnected) ImpAlsoPushPiccoCheck.IsChecked = false;
        ImportModalOverlay.IsVisible = true;
    }

    private void OnCloseImportModalClicked(object? sender, RoutedEventArgs e) => ImportModalOverlay.IsVisible = false;
    private void OnCloseImportModalBackdrop(object? sender, PointerPressedEventArgs e) => ImportModalOverlay.IsVisible = false;

    private static bool IsDropApprovedBookPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return DocumentImportService.IsSupportedInputPath(path) || ext == ".opub";
    }

    private static List<string> ExtractLocalDropPaths(DragEventArgs e)
    {
        var files = e.Data.GetFiles();
        if (files is null) return new List<string>();
        var list = new List<string>();
        foreach (IStorageItem item in files)
        {
            string? local = item.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(local))
                list.Add(local);
        }
        return list;
    }

    private void OnLibraryBooksDragEnter(object? sender, DragEventArgs e)
    {
        var paths = ExtractLocalDropPaths(e);
        if (paths.Count > 0 && paths.Any(IsDropApprovedBookPath))
        {
            e.DragEffects = DragDropEffects.Copy;
            LibDropOverlay.IsVisible = true;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnLibraryBooksDragOver(object? sender, DragEventArgs e)
    {
        var paths = ExtractLocalDropPaths(e);
        if (paths.Count > 0 && paths.Any(IsDropApprovedBookPath))
        {
            e.DragEffects = DragDropEffects.Copy;
            LibDropOverlay.IsVisible = true;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
            LibDropOverlay.IsVisible = false;
        }
        e.Handled = true;
    }

    private void OnLibraryBooksDragLeave(object? sender, DragEventArgs e)
    {
        LibDropOverlay.IsVisible = false;
    }

    private async void OnLibraryBooksDrop(object? sender, DragEventArgs e)
    {
        LibDropOverlay.IsVisible = false;
        e.Handled = true;

        var allPaths = ExtractLocalDropPaths(e);
        var validPaths = allPaths.Where(IsDropApprovedBookPath).ToList();
        if (validPaths.Count == 0)
        {
            ShowToast("Unsupported file type. Drop EPUB, MD, TXT, RTF, or OPUB files.");
            return;
        }

        await ImportBookFilesAsync(
            validPaths,
            convertToOpub: _appSettings.ConvertToOpubOnImport,
            optimizeEpub: true,
            optOpts: new PiccoOptimizeOptions(OptimizeImages: true, OptimizeCss: true, StripToc: false),
            alsoPush: false);
    }

    private async void OnPickAndImportEpubClicked(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select Book(s) to Import into Library",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Supported Books (EPUB, MD, TXT, RTF, OPUB)") { Patterns = new[] { "*.epub", "*.md", "*.markdown", "*.txt", "*.rtf", "*.opub" } }
            }
        });
        if (files.Count == 0) return;

        var localPaths = files
            .Select(f => f.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p!)
            .ToList();
        if (localPaths.Count == 0) return;

        bool convertToOpub = ImpConvertOpubCheck.IsChecked ?? _appSettings.ConvertToOpubOnImport;
        bool optEnable = ImpOptEnableCheck.IsChecked ?? true;
        var optOpts = new PiccoOptimizeOptions(ImpOptImgsCheck.IsChecked ?? true, ImpOptCssCheck.IsChecked ?? true, ImpOptTocCheck.IsChecked ?? false);
        bool alsoPush = IsDeviceConnected && (ImpAlsoPushPiccoCheck.IsChecked ?? false);
        ImportModalOverlay.IsVisible = false;

        await ImportBookFilesAsync(localPaths, convertToOpub, optEnable, optOpts, alsoPush);
    }

    private async Task ImportBookFilesAsync(
        IReadOnlyList<string> paths,
        bool convertToOpub,
        bool optimizeEpub,
        PiccoOptimizeOptions optOpts,
        bool alsoPush)
    {
        var imported = new List<string>();
        int failed = 0;

        foreach (string local in paths)
        {
            if (_appCts.IsCancellationRequested) break;
            string ext = Path.GetExtension(local).ToLowerInvariant();
            string leaf = Path.GetFileName(local);

            try
            {
                if (ext == ".opub")
                {
                    OpubValidationReport vr = await Task.Run(() => OpubConverterService.ValidateOpub(local), _appCts.Token);
                    if (!vr.Valid)
                        throw new InvalidDataException(vr.Summary);
                    string booksDir = Path.Combine(_libraryRoot, "books");
                    Directory.CreateDirectory(booksDir);
                    string dst = Path.Combine(booksDir, leaf);
                    if (!string.Equals(Path.GetFullPath(local), Path.GetFullPath(dst), StringComparison.OrdinalIgnoreCase))
                    {
                        await Task.Run(() => File.Copy(local, dst, overwrite: true), _appCts.Token);
                    }
                    imported.Add(leaf);
                    if (paths.Count == 1)
                        ShowToast($"Added {leaf} ({FmtBytes(new FileInfo(dst).Length)}) to Library");
                    continue;
                }

                bool forceOpub = ext is ".md" or ".markdown" or ".rtf";
                bool asOpub = forceOpub || convertToOpub;
                if (asOpub)
                {
                    ShowToast($"Converting {leaf} → .opub in Library…");
                    var opts = new OpubConvertOptions(AlignMode: "left", TextIndentEm: 0f, CoverStyle: "smart", StripToc: optOpts.StripToc);
                    OpubConvertResult res = await Task.Run(() => _device.ImportDocumentAsOpub(_libraryRoot, local, opts), _appCts.Token);
                    OpubValidationReport vr = OpubConverterService.ValidateOpub(res.OutputPath);
                    if (!vr.Valid)
                        throw new InvalidDataException(vr.Summary);
                    string outName = Path.GetFileName(res.OutputPath);
                    imported.Add(outName);
                    if (paths.Count == 1)
                        ShowToast($"Added {outName} ({res.ChapterCount} ch, {FmtBytes(res.OutputBytes)}) to Library");
                }
                else if (ext == ".txt")
                {
                    long txtLen = await Task.Run(() => _device.ImportTxtRaw(_libraryRoot, local), _appCts.Token);
                    imported.Add(leaf);
                    if (paths.Count == 1)
                        ShowToast($"Added {leaf} ({FmtBytes(txtLen)}) to Library");
                }
                else
                {
                    var stats = await Task.Run(() => _device.ImportEpub(_libraryRoot, local, optimizeEpub, optOpts), _appCts.Token);
                    imported.Add(leaf);
                    if (paths.Count == 1)
                        ShowToast($"Added {leaf} ({FmtBytes(stats.OptimizedBytes)}) to Library");
                }
            }
            catch (Exception ex)
            {
                failed++;
                ShowToast($"Import failed ({leaf}): {ex.Message}");
            }
        }

        if (imported.Count == 0) return;

        await RefreshLocalLibraryAsync();

        if (paths.Count > 1)
        {
            string failSuffix = failed > 0 ? $" ({failed} failed)" : "";
            ShowToast($"Imported {imported.Count} book(s) into Library{failSuffix}");
        }

        if (alsoPush && IsDeviceConnected)
        {
            var ops = imported.Select(fn => new TransferOperation(SyncItemKind.Book, fn, TransferAction.Push)).ToList();
            await RunTransfersAsync(ops, clearQueueOnFinish: false);
        }
    }

    // --- Library Art Collection (.opg) ---
    private void OnArtSearchChanged(object? sender, TextChangedEventArgs e) => RenderWallpapers();

    private void RenderWallpapers()
    {
        WallpapersWrapPanel.Children.Clear();
        string q = (ArtSearchBox?.Text ?? "").Trim();

        if (_wallpapers.Count == 0 && string.IsNullOrEmpty(q))
        {
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
            var openStudioBtn = new Button { Classes = { "primaryPillBtn" }, Content = "Open Art Studio" };
            openStudioBtn.Click += OnOpenArtStudioSleepClicked;
            actions.Children.Add(openStudioBtn);

            if (IsDeviceConnected && _syncRoster.Any(i => i.Kind == SyncItemKind.Wallpaper && i.Status == SyncItemStatus.DeviceOnly))
            {
                var pullBtn = new Button { Classes = { "secondaryPillBtn" }, Content = "Pull Art from Picco" };
                pullBtn.Click += OnPullAllDeviceOnlyClicked;
                actions.Children.Add(pullBtn);
            }

            WallpapersWrapPanel.Children.Add(new Border
            {
                Width = 500,
                Background = ResBrush("BgCardBrush", "#18181B"),
                BorderBrush = ResBrush("BorderBrushToken", "#2A2F3E"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(28, 24),
                Margin = new Thickness(0, 22, 0, 0),
                Child = new StackPanel
                {
                    Spacing = 10,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = "Your Art collection is empty", FontSize = 16, FontWeight = FontWeight.Bold, Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA"), HorizontalAlignment = HorizontalAlignment.Center },
                        new TextBlock
                        {
                            Text = "Create 480×800 E-Ink sleep screens in Art Studio, or pull existing art from your connected BOOX Picco.",
                            FontSize = 12,
                            Foreground = ResBrush("TextMutedBrush", "#A1A1AA"),
                            TextAlignment = TextAlignment.Center,
                            TextWrapping = TextWrapping.Wrap
                        },
                        actions
                    }
                }
            });
            return;
        }

        IEnumerable<PiccoWallpaperEntry> filtered = _wallpapers;
        if (!string.IsNullOrEmpty(q))
            filtered = filtered.Where(w => w.Filename.Contains(q, StringComparison.OrdinalIgnoreCase));

        var list = filtered.ToList();
        if (list.Count == 0)
        {
            WallpapersWrapPanel.Children.Add(new TextBlock
            {
                Text = "No art matches your search.",
                FontSize = 12.5,
                Foreground = ResBrush("TextMutedBrush", "#A1A1AA"),
                Margin = new Thickness(4, 12, 0, 0)
            });
            return;
        }

        foreach (PiccoWallpaperEntry w in list)
        {
            WallpapersWrapPanel.Children.Add(BuildArtCard(w));
        }
    }

    private Control BuildArtCard(PiccoWallpaperEntry w)
    {
        DeviceSyncItem? sync = IsDeviceConnected ? FindSyncItem(SyncItemKind.Wallpaper, w.Filename) : null;
        bool isActive = sync?.IsActiveSleep ?? false;

        var artHost = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 260,
            Background = ResBrush("PanelInnerBrush", "#0D1018"),
            ClipToBounds = true
        };

        if (_wallpaperPngs.TryGetValue(w.Filename, out byte[]? png))
        {
            Bitmap? av = PngBytesToBitmap(png);
            if (av is not null)
            {
                var img = new Image { Source = av, Stretch = Stretch.UniformToFill };
                RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
                artHost.Children.Add(img);
            }
        }
        else
        {
            artHost.Children.Add(new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 6,
                Margin = new Thickness(10),
                Children =
                {
                    new TextBlock { Text = "OPG", FontSize = 15, FontWeight = FontWeight.ExtraBold, Foreground = ResBrush("AccentBrush", "#A1A1AA"), HorizontalAlignment = HorizontalAlignment.Center },
                    new TextBlock { Text = w.Filename, FontSize = 11.5, Foreground = ResBrush("TextMutedBrush", "#94A3B8"), TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap }
                }
            });
        }

        var surface = new Border
        {
            Classes = { "gameCoverSurface" },
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Child = artHost
        };
        if (isActive)
            surface.BorderBrush = ResBrush("AccentBrush", "#10B981");

        var btn = new Button
        {
            Classes = { "gameCoverCardBtn" },
            Width = 156,
            Margin = new Thickness(0, 0, 14, 16),
            Content = surface
        };
        ToolTip.SetTip(btn, isActive ? $"{w.Filename} — Active on Picco" : $"{w.Filename} ({FmtBytes(w.SizeBytes)})");
        btn.Click += (_, _) => OpenArtDetail(w);
        return btn;
    }

    // --- Art Detail Workspace ---
    private void OpenArtDetail(PiccoWallpaperEntry wp)
    {
        _activeWallpaper = wp;
        ArtRenameSavedText.Text = "";
        PopulateArtDetail(wp);
        SwitchView("artdetail");
    }

    private void PopulateArtDetail(PiccoWallpaperEntry wp)
    {
        ArtHeroTitleText.Text = wp.Filename;
        ArtDetailNameBox.Text = Path.GetFileNameWithoutExtension(wp.Filename);

        _wallpaperPngs.TryGetValue(wp.Filename, out byte[]? png);
        Bitmap? av = PngBytesToBitmap(png);
        if (av is not null)
        {
            ArtHeroBackdropImage.Source = av;
            ArtHeroBackdropImage.IsVisible = true;
            ArtHeroMiniImage.Source = av;
            ArtHeroMiniImage.IsVisible = true;
            ArtHeroMiniFallback.IsVisible = false;
            ArtDetailPreviewImage.Source = av;
            ArtDetailPreviewImage.IsVisible = true;
            ArtDetailPreviewFallback.IsVisible = false;
        }
        else
        {
            ArtHeroBackdropImage.IsVisible = false;
            ArtHeroMiniImage.IsVisible = false;
            ArtHeroMiniFallback.IsVisible = true;
            ArtDetailPreviewImage.IsVisible = false;
            ArtDetailPreviewFallback.IsVisible = true;
        }

        DeviceSyncItem? sync = IsDeviceConnected ? FindSyncItem(SyncItemKind.Wallpaper, wp.Filename) : null;
        bool isActive = sync?.IsActiveSleep ?? false;
        bool hasMaster = _library.HasArtSidecar(_libraryRoot, "sleep", wp.Filename);

        ArtHeroActiveBadge.IsVisible = isActive;
        ArtHeroSubtitleText.Text = $"480×800 · {FmtBytes(wp.SizeBytes)}{(hasMaster ? " · Original preserved" : "")}";
        ArtKvSizeText.Text = FmtBytes(wp.SizeBytes);
        ArtKvMasterText.Text = hasMaster ? "Preserved ✓" : "Decoded .opg";
        ArtKvPathText.Text = $"library/images/{wp.Filename}";
        ArtKvSyncText.Text = isActive
            ? "Active Sleep Screen on Picco"
            : sync?.Status switch
            {
                SyncItemStatus.OnBoth => "On Picco",
                SyncItemStatus.Modified => "Modified in Library (needs update on Picco)",
                _ => "Local Library"
            };

        if (!IsDeviceConnected)
        {
            ArtDetailSyncBtn.Content = "Send to Picco";
            ArtDetailSyncBtn.IsEnabled = false;
            ToolTip.SetTip(ArtDetailSyncBtn, "Connect BOOX Picco via USB Transfer Mode");
        }
        else if (isActive)
        {
            ArtDetailSyncBtn.Content = "Active on Picco ✓";
            ArtDetailSyncBtn.IsEnabled = false;
            ToolTip.SetTip(ArtDetailSyncBtn, "Currently set as sleep screen on your BOOX Picco");
        }
        else
        {
            ArtDetailSyncBtn.IsEnabled = true;
            switch (sync?.Status)
            {
                case SyncItemStatus.OnBoth:
                    ArtDetailSyncBtn.Content = "Set Active on Picco";
                    ToolTip.SetTip(ArtDetailSyncBtn, "Already on Picco — click to set as active sleep screen");
                    break;
                case SyncItemStatus.Modified:
                    ArtDetailSyncBtn.Content = "Update on Picco";
                    ToolTip.SetTip(ArtDetailSyncBtn, "Modified in Library — click to update copy on Picco");
                    break;
                default:
                    ArtDetailSyncBtn.Content = "Send to Picco";
                    ToolTip.SetTip(ArtDetailSyncBtn, "Send this sleep screen to your connected BOOX Picco");
                    break;
            }
        }

        ArtDetailRemovePiccoBtn.IsVisible = IsDeviceConnected && sync is { Status: SyncItemStatus.OnBoth or SyncItemStatus.Modified };
    }

    private void OnArtDetailEditInStudioClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeWallpaper is null) return;
        OpenWallpaperInArtStudio(_activeWallpaper.Filename);
    }

    private async void OnArtDetailSyncActionClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeWallpaper is null || !EnsureConnected()) return;
        string fn = _activeWallpaper.Filename;
        DeviceSyncItem? sync = FindSyncItem(SyncItemKind.Wallpaper, fn);
        if (sync?.Status == SyncItemStatus.OnBoth)
        {
            await Task.Run(() => _device.SetActiveSleepWallpaper(_activeRoot!, fn), _appCts.Token);
            ShowToast($"Set {fn} as active sleep screen");
            await RefreshDeviceOnlyAsync();
            return;
        }
        TransferAction act = sync?.Status == SyncItemStatus.Modified ? TransferAction.UpdateOnDevice : TransferAction.Push;
        await RunSingleTransferAsync(new TransferOperation(SyncItemKind.Wallpaper, fn, act));
    }

    private async void OnArtDetailRemoveFromPiccoClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeWallpaper is null || !EnsureConnected()) return;
        await RunSingleTransferAsync(new TransferOperation(SyncItemKind.Wallpaper, _activeWallpaper.Filename, TransferAction.RemoveFromDevice));
    }

    private async void OnArtDetailDeleteClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeWallpaper is null) return;
        string delFn = _activeWallpaper.Filename;
        await Task.Run(() =>
        {
            _device.DeleteWallpaper(_libraryRoot, delFn);
            _library.DeleteArtSidecar(_libraryRoot, "sleep", delFn);
        }, _appCts.Token);
        _activeWallpaper = null;
        ShowToast($"Deleted {delFn} from Library");
        await RefreshLocalLibraryAsync();
        _currentLibraryTab = "sleep";
        SwitchView("library");
    }

    private async void OnArtDetailRenameClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeWallpaper is null) return;
        string oldFn = _activeWallpaper.Filename;
        string newName = ArtDetailNameBox.Text ?? "";
        try
        {
            string newFn = await Task.Run(() =>
            {
                string renamed = _device.RenameWallpaper(_libraryRoot, oldFn, newName);
                _library.RenameArtSidecar(_libraryRoot, "sleep", oldFn, renamed);
                return renamed;
            }, _appCts.Token);
            await RefreshLocalLibraryAsync();
            PiccoWallpaperEntry? match = _wallpapers.FirstOrDefault(w => string.Equals(w.Filename, newFn, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                _activeWallpaper = match;
                PopulateArtDetail(match);
            }
            ArtRenameSavedText.Text = "Renamed ✓";
            ShowToast($"Renamed to {newFn}");
        }
        catch (Exception ex)
        {
            ShowToast($"Rename failed: {ex.Message}");
        }
    }

    private void OpenWallpaperInArtStudio(string filename)
    {
        if (_isArtAdjusting) ExitArtAdjustMode(restoreSaved: true);
        var sidecar = _library.TryLoadArtSidecar(_libraryRoot, "sleep", filename);
        if (sidecar is { } sc)
        {
            _artSourceBmp?.Dispose();
            _artSourceBmp = sc.Master;
            _artLoadedSidecarKind = "sleep";
            _artLoadedSidecarTarget = filename;
            _suppressArtEvents = true;
            try
            {
                _artStudioMode = "sleep";
                ArtWpNameBox.Text = Path.GetFileNameWithoutExtension(filename);
                ArtPickedFileText.Text = string.IsNullOrWhiteSpace(sc.Params.SourceLabel)
                    ? $"{filename} (original preserved)"
                    : sc.Params.SourceLabel;
            }
            finally
            {
                _suppressArtEvents = false;
            }
            ApplyArtParamsToUi(sc.Params, isSleep: true);
            SwitchView("artstudio");
            ShowToast($"Loaded {filename} (saved original) into Art Studio");
            return;
        }

        string fullPath = Path.Combine(_libraryRoot, "images", filename);
        if (!File.Exists(fullPath))
        {
            ShowToast($"File not found: {filename}");
            return;
        }
        try
        {
            OpgDecoded dec = PiccoFormatsService.DecodeOpg(File.ReadAllBytes(fullPath));
            dec.Middle.Dispose();
            dec.Small.Dispose();
            dec.Tiny.Dispose();
            _artSourceBmp?.Dispose();
            _artSourceBmp = dec.Origin;
        }
        catch (Exception ex)
        {
            ShowToast($"Could not decode {filename}: {ex.Message}");
            return;
        }

        _suppressArtEvents = true;
        try
        {
            _artStudioMode = "sleep";
            _artPanX = 0.0;
            _artPanY = 0.0;
            _artZoom = 1.0;
            _artLoadedSidecarKind = "sleep";
            _artLoadedSidecarTarget = filename;
            ArtPickedFileText.Text = $"{filename} (existing .opg)";
            ArtWpNameBox.Text = Path.GetFileNameWithoutExtension(filename);
            ArtWpCaptionBox.Text = "";
            ArtFitCombo.SelectedIndex = 0;
            ArtAutoTrimCheck.IsChecked = _appSettings.AutoTrimArtBorders;
            ArtFrameCheck.IsChecked = false;
        }
        finally
        {
            _suppressArtEvents = false;
        }

        SwitchView("artstudio");
        ShowToast($"Loaded {filename} into Art Studio");
    }

    // --- Library Fonts (Custom + Windows + Bundled Pack) ---
    private void RenderFonts()
    {
        var devFontNames = new HashSet<string>(
            (_devicePayload?.DeviceFonts ?? Enumerable.Empty<PiccoFontEntry>()).Select(f => f.Filename),
            StringComparer.OrdinalIgnoreCase
        );

        LibraryFontsPanel.Children.Clear();
        if (_customFonts.Count == 0)
        {
            LibraryFontsPanel.Children.Add(new TextBlock { Text = "No custom fonts in library/fonts/ yet.", FontSize = 12, Foreground = ResBrush("TextMutedBrush", "#94A3B8") });
        }
        else
        {
            foreach (PiccoFontEntry f in _customFonts)
            {
                bool onPicco = IsDeviceConnected && devFontNames.Contains(f.Filename);
                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
                if (IsDeviceConnected && !onPicco)
                {
                    var sendBtn = new Button { Classes = { "secondaryPillBtn" }, Content = "Send to Picco", MinHeight = 24, Padding = new Thickness(9, 2), FontSize = 11 };
                    string sendFn = f.Filename;
                    sendBtn.Click += async (_, _) => await RunSingleTransferAsync(new TransferOperation(SyncItemKind.Font, sendFn, TransferAction.Push));
                    actions.Children.Add(sendBtn);
                }
                var del = new Button { Classes = { "dangerPillBtn" }, Content = "Delete", MinHeight = 24, Padding = new Thickness(9, 2), FontSize = 11 };
                string delFn = f.Filename;
                del.Click += async (_, _) =>
                {
                    await Task.Run(() => _device.DeleteFont(_libraryRoot, delFn), _appCts.Token);
                    ShowToast($"Removed {delFn} from Library");
                    await RefreshLocalLibraryAsync();
                };
                actions.Children.Add(del);

                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                string suffix = onPicco ? " · On Picco ✓" : "";
                var lbl = new TextBlock { Text = $"{f.Filename} ({FmtBytes(f.SizeBytes)}){suffix}", FontSize = 12, Foreground = ResBrush("TextPrimaryBrush", "#E2E8F0"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetColumn(lbl, 0);
                Grid.SetColumn(actions, 1);
                row.Children.Add(lbl);
                row.Children.Add(actions);
                LibraryFontsPanel.Children.Add(new Border { Background = ResBrush("PanelInnerBrush", "#0F1118"), BorderBrush = ResBrush("PanelRowBorderBrush", "#1C202B"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6), Child = row });
            }
        }

        BundledFontsPanel.Children.Clear();
        int bundledOnDevice = 0;
        foreach (BundledFontInfo bf in BundledFontsService.All)
        {
            bool isOnPicco = IsDeviceConnected && devFontNames.Contains(bf.Filename);
            if (isOnPicco) bundledOnDevice++;

            var categoryBadge = new Border
            {
                Background = ResBrush("SidebarActiveBgBrush", "#2A71717A"),
                BorderBrush = ResBrush("SidebarActiveBorderBrush", "#7371717A"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = bf.Category, FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = ResBrush("AccentBrush", "#71717A") }
            };

            var titleStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = bf.DisplayName, FontSize = 13, FontWeight = FontWeight.Bold, Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA"), VerticalAlignment = VerticalAlignment.Center },
                    categoryBadge
                }
            };

            var actionBtn = new Button
            {
                Classes = { "secondaryPillBtn" },
                Content = !IsDeviceConnected ? "In Library" : (isOnPicco ? "On Picco ✓" : "Send to Picco"),
                IsEnabled = IsDeviceConnected && !isOnPicco,
                MinHeight = 26,
                Padding = new Thickness(11, 3),
                FontSize = 11.5
            };
            BundledFontInfo capturedFont = bf;
            actionBtn.Click += async (_, _) =>
                await RunSingleTransferAsync(new TransferOperation(SyncItemKind.Font, capturedFont.Filename, TransferAction.Push, IsBundledFont: true));

            var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            Grid.SetColumn(titleStack, 0);
            Grid.SetColumn(actionBtn, 1);
            topRow.Children.Add(titleStack);
            topRow.Children.Add(actionBtn);

            var specimen = new TextBlock
            {
                Text = "The quick brown fox jumps over the lazy dog — 0123456789",
                FontSize = 15,
                FontFamily = new FontFamily(BundledFontsService.GetAvaloniaFontUri(bf)),
                Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 4, 0, 2)
            };

            long sizeBytes = BundledFontsService.GetFontSizeBytes(bf);
            var metaLine = new TextBlock
            {
                Text = $"{bf.Description} · {bf.Filename} ({FmtBytes(sizeBytes)}) · {bf.License}",
                FontSize = 11,
                Foreground = ResBrush("TextMutedBrush", "#94A3B8"),
                TextWrapping = TextWrapping.Wrap
            };

            BundledFontsPanel.Children.Add(new Border
            {
                Background = ResBrush("PanelInnerBrush", "#121216"),
                BorderBrush = isOnPicco ? ResBrush("AccentBrush", "#71717A") : ResBrush("PanelRowBorderBrush", "#1C202B"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 10),
                Child = new StackPanel { Spacing = 2, Children = { topRow, specimen, metaLine } }
            });
        }

        if (InstallAllBundledFontsBtn is not null)
        {
            bool allOnPicco = IsDeviceConnected && bundledOnDevice == BundledFontsService.All.Count;
            InstallAllBundledFontsBtn.Content = !IsDeviceConnected ? "Connect Picco to Send" : (allOnPicco ? "All 7 On Picco ✓" : "Send All to Picco");
            InstallAllBundledFontsBtn.IsEnabled = IsDeviceConnected && !allOnPicco;
        }

        WinFontsWrapPanel.Children.Clear();
        foreach (PiccoFontEntry wf in _windowsFonts)
        {
            var btn = new Button
            {
                Classes = { "secondaryPillBtn" },
                Content = wf.Recommended ? $"★ {wf.Filename}" : wf.Filename,
                Margin = new Thickness(0, 0, 6, 6),
                FontSize = 11.5
            };
            string wfName = wf.Filename;
            string wfPath = !string.IsNullOrWhiteSpace(wf.FullPath)
                ? wf.FullPath
                : Path.Combine(@"C:\Windows\Fonts", wfName);
            btn.Click += async (_, _) =>
            {
                await Task.Run(() => _device.InstallFontFile(_libraryRoot, wfPath), _appCts.Token);
                ShowToast($"Added {wfName} to Library");
                await RefreshLocalLibraryAsync();
            };
            WinFontsWrapPanel.Children.Add(btn);
        }
    }

    private async void OnInstallAllBundledFontsClicked(object? sender, RoutedEventArgs e)
    {
        if (!EnsureConnected()) return;
        var existing = new HashSet<string>(_devicePayload!.DeviceFonts.Select(f => f.Filename), StringComparer.OrdinalIgnoreCase);
        var ops = BundledFontsService.All
            .Where(bf => !existing.Contains(bf.Filename))
            .Select(bf => new TransferOperation(SyncItemKind.Font, bf.Filename, TransferAction.Push, IsBundledFont: true))
            .ToList();
        if (ops.Count == 0)
        {
            ShowToast("All 7 bundled fonts are already on your Picco.");
            return;
        }
        await RunTransfersAsync(ops, clearQueueOnFinish: false);
    }

    private async void OnUploadFontClicked(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose Font File for Library",
            AllowMultiple = false,
            FileTypeFilter = new[] { new FilePickerFileType("Fonts") { Patterns = new[] { "*.ttf", "*.otf", "*.ttc" } } }
        });
        if (files.Count == 0) return;
        string? local = files[0].TryGetLocalPath();
        if (string.IsNullOrEmpty(local)) return;
        await Task.Run(() => _device.InstallFontFile(_libraryRoot, local), _appCts.Token);
        ShowToast($"Added {Path.GetFileName(local)} to Library");
        await RefreshLocalLibraryAsync();
    }

    // --- Device Hub: Transfer Roster ---

    private void OnDevFilterChanged(object? sender, TextChangedEventArgs e) => RenderDeviceTransferView();

    private void OnDevCategoryClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string cat }) return;
        _devCatFilter = cat;
        UpdateDevFilterVisuals();
        RenderDeviceTransferView();
    }

    private void OnDevStatusClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string st }) return;
        _devStatusFilter = st;
        UpdateDevFilterVisuals();
        RenderDeviceTransferView();
    }

    private void UpdateDevFilterVisuals()
    {
        DevCatAllBtn.Classes.Set("active", _devCatFilter == "all");
        DevCatBooksBtn.Classes.Set("active", _devCatFilter == "book");
        DevCatSleepBtn.Classes.Set("active", _devCatFilter == "wallpaper");
        DevCatFontsBtn.Classes.Set("active", _devCatFilter == "font");

        DevStatAllBtn.Classes.Set("active", _devStatusFilter == "all");
        DevStatOnBothBtn.Classes.Set("active", _devStatusFilter == "onboth");
        DevStatLibOnlyBtn.Classes.Set("active", _devStatusFilter == "libonly");
        DevStatDevOnlyBtn.Classes.Set("active", _devStatusFilter == "devonly");
        DevStatModBtn.Classes.Set("active", _devStatusFilter == "modified");
    }

    private void RenderDeviceTransferView()
    {
        bool connected = IsDeviceConnected;
        DevDisconnectedHost.IsVisible = !connected;
        DevConnectedTransferGrid.IsVisible = connected;

        if (!connected)
            return;

        int devOnlyCount = _syncRoster.Count(i => i.Status == SyncItemStatus.DeviceOnly);
        DevPullAllBtn.IsVisible = devOnlyCount > 0;
        DevPullAllBtn.Content = $"Pull All Device-Only ({devOnlyCount})";

        string q = (DevSearchBox.Text ?? "").Trim();
        IEnumerable<DeviceSyncItem> filtered = _syncRoster;

        filtered = _devCatFilter switch
        {
            "book" => filtered.Where(i => i.Kind == SyncItemKind.Book),
            "wallpaper" => filtered.Where(i => i.Kind == SyncItemKind.Wallpaper),
            "font" => filtered.Where(i => i.Kind == SyncItemKind.Font),
            _ => filtered
        };

        filtered = _devStatusFilter switch
        {
            "onboth" => filtered.Where(i => i.Status == SyncItemStatus.OnBoth),
            "libonly" => filtered.Where(i => i.Status == SyncItemStatus.LibraryOnly),
            "devonly" => filtered.Where(i => i.Status == SyncItemStatus.DeviceOnly),
            "modified" => filtered.Where(i => i.Status == SyncItemStatus.Modified),
            _ => filtered
        };

        if (!string.IsNullOrEmpty(q))
        {
            filtered = filtered.Where(i =>
                i.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.Filename.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                i.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        DeviceRosterPanel.Children.Clear();
        var list = filtered.ToList();
        if (list.Count == 0)
        {
            DeviceRosterPanel.Children.Add(new Border
            {
                Background = ResBrush("BgCardBrush", "#18181B"),
                BorderBrush = ResBrush("BorderBrushToken", "#2A2F3E"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(20),
                Child = new TextBlock { Text = "No items match the current filters.", FontSize = 12.5, Foreground = ResBrush("TextMutedBrush", "#A1A1AA"), HorizontalAlignment = HorizontalAlignment.Center }
            });
        }
        else
        {
            foreach (DeviceSyncItem item in list)
            {
                DeviceRosterPanel.Children.Add(BuildSyncRosterRow(item));
            }
        }

        UpdateTransferBar();
    }

    private Control BuildSyncRosterRow(DeviceSyncItem item)
    {
        string key = PocketLibraryService.MakeSyncKey(item.Kind, item.Filename);
        _transferQueue.TryGetValue(key, out TransferOperation? queued);

        // Thumbnail
        Control thumb;
        if (item.Kind == SyncItemKind.Font)
        {
            thumb = new Border
            {
                Width = 38, Height = 38, CornerRadius = new CornerRadius(7),
                Background = ResBrush("PanelInnerBrush", "#121216"),
                BorderBrush = ResBrush("PanelRowBorderBrush", "#1C202B"),
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "Aa", FontSize = 14, FontWeight = FontWeight.Bold, Foreground = ResBrush("AccentBrush", "#A1A1AA"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            };
        }
        else
        {
            var inner = new Panel();
            Bitmap? av = PngBytesToBitmap(item.PreviewPng);
            if (av is not null)
            {
                var img = new Image { Source = av, Stretch = Stretch.UniformToFill };
                RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
                inner.Children.Add(img);
            }
            else
            {
                inner.Children.Add(new TextBlock
                {
                    Text = item.Kind == SyncItemKind.Wallpaper ? "OPG" : MakeMonogram(item.DisplayName),
                    FontSize = 10, FontWeight = FontWeight.Bold,
                    Foreground = ResBrush("TextMutedBrush", "#A1A1AA"),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                });
            }
            thumb = new Border
            {
                Width = 36, Height = 52, CornerRadius = new CornerRadius(5),
                Background = ResBrush("PanelInnerBrush", "#121216"),
                BorderBrush = ResBrush("PanelRowBorderBrush", "#1C202B"),
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                VerticalAlignment = VerticalAlignment.Center,
                Child = inner
            };
        }

        // Info column
        string kindBadgeText = item.Kind switch
        {
            SyncItemKind.Book => "BOOK",
            SyncItemKind.Wallpaper => "SLEEP ART",
            _ => "FONT"
        };
        string sizeText = item.Status switch
        {
            SyncItemStatus.LibraryOnly => $"Lib: {FmtBytes(item.LibrarySizeBytes)}",
            SyncItemStatus.DeviceOnly => $"Picco: {FmtBytes(item.DeviceSizeBytes)}",
            SyncItemStatus.Modified => $"Lib: {FmtBytes(item.LibrarySizeBytes)} → Picco: {FmtBytes(item.DeviceSizeBytes)}",
            _ => FmtBytes(item.DeviceSizeBytes > 0 ? item.DeviceSizeBytes : item.LibrarySizeBytes)
        };

        var titleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 7,
            Children =
            {
                new TextBlock { Text = item.DisplayName, FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA"), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 390 },
                new Border
                {
                    Background = ResBrush("PanelInnerBrush", "#121216"),
                    BorderBrush = ResBrush("PanelRowBorderBrush", "#1C202B"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(5, 1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = kindBadgeText, FontSize = 8.5, FontWeight = FontWeight.Bold, Foreground = ResBrush("TextMutedBrush", "#A1A1AA") }
                }
            }
        };
        if (item.IsActiveSleep)
        {
            titleRow.Children.Add(new Border
            {
                Background = Brush("#0B291E"),
                BorderBrush = Brush("#10B981"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "ACTIVE SLEEP", FontSize = 8.5, FontWeight = FontWeight.Bold, Foreground = Brush("#6EE7B7") }
            });
        }

        var infoStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 12, 0),
            Children =
            {
                titleRow,
                new TextBlock { Text = $"{item.Subtitle} · {sizeText}", FontSize = 11, Foreground = ResBrush("TextMutedBrush", "#94A3B8"), TextTrimming = TextTrimming.CharacterEllipsis }
            }
        };

        // Status pill
        (string statLabel, string statBg, string statBorder, string statFg) = item.Status switch
        {
            SyncItemStatus.OnBoth => ("On Both", "#0B291E", "#10B981", "#6EE7B7"),
            SyncItemStatus.LibraryOnly => ("Library Only", "#111D35", "#3B82F6", "#93C5FD"),
            SyncItemStatus.DeviceOnly => ("Device Only", "#291F0B", "#F59E0B", "#FCD34D"),
            _ => ("Modified", "#2B1810", "#EA580C", "#FDBA74")
        };
        var statusPill = new Border
        {
            Background = Brush(statBg),
            BorderBrush = Brush(statBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
            Child = new TextBlock { Text = statLabel, FontSize = 10.5, FontWeight = FontWeight.Bold, Foreground = Brush(statFg) }
        };

        // Queue & Quick Action buttons
        var actionsPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };

        Button MakeQueueBtn(string label, TransferAction act, bool dangerStyle = false)
        {
            bool isQueued = queued?.Action == act;
            var b = new Button
            {
                Classes = { dangerStyle ? "dangerPillBtn" : (isQueued ? "primaryPillBtn" : "secondaryPillBtn") },
                Content = isQueued ? $"✓ {label}" : label,
                MinHeight = 27,
                Padding = new Thickness(9, 2),
                FontSize = 11
            };
            b.Click += (_, _) =>
            {
                if (_transferQueue.TryGetValue(key, out var cur) && cur.Action == act)
                    _transferQueue.Remove(key);
                else
                    _transferQueue[key] = new TransferOperation(item.Kind, item.Filename, act, item.IsBundledFont);
                RenderDeviceTransferView();
            };
            return b;
        }

        Button MakeQuickBtn(string label, TransferAction act)
        {
            var b = new Button
            {
                Classes = { "secondaryPillBtn" },
                Content = label,
                MinHeight = 27,
                Padding = new Thickness(9, 2),
                FontSize = 11
            };
            b.Click += async (_, _) => await RunSingleTransferAsync(new TransferOperation(item.Kind, item.Filename, act, item.IsBundledFont));
            return b;
        }

        switch (item.Status)
        {
            case SyncItemStatus.LibraryOnly:
                actionsPanel.Children.Add(MakeQueueBtn("Queue Push", TransferAction.Push));
                actionsPanel.Children.Add(MakeQuickBtn("Push Now", TransferAction.Push));
                break;
            case SyncItemStatus.DeviceOnly:
                actionsPanel.Children.Add(MakeQueueBtn("Queue Pull", TransferAction.Pull));
                actionsPanel.Children.Add(MakeQuickBtn("Pull Now", TransferAction.Pull));
                actionsPanel.Children.Add(MakeQueueBtn("Remove", TransferAction.RemoveFromDevice, dangerStyle: true));
                break;
            case SyncItemStatus.Modified:
                actionsPanel.Children.Add(MakeQueueBtn("Queue Update", TransferAction.UpdateOnDevice));
                actionsPanel.Children.Add(MakeQueueBtn("Queue Pull", TransferAction.Pull));
                actionsPanel.Children.Add(MakeQueueBtn("Remove", TransferAction.RemoveFromDevice, dangerStyle: true));
                break;
            case SyncItemStatus.OnBoth:
                if (item.Kind == SyncItemKind.Wallpaper && !item.IsActiveSleep)
                {
                    var actBtn = new Button { Classes = { "secondaryPillBtn" }, Content = "Set Active", MinHeight = 27, Padding = new Thickness(9, 2), FontSize = 11 };
                    string wpFn = item.Filename;
                    actBtn.Click += async (_, _) =>
                    {
                        if (!EnsureConnected()) return;
                        await Task.Run(() => _device.SetActiveSleepWallpaper(_activeRoot!, wpFn), _appCts.Token);
                        ShowToast($"Set {wpFn} as active sleep screen");
                        await RefreshDeviceOnlyAsync();
                    };
                    actionsPanel.Children.Add(actBtn);
                }
                actionsPanel.Children.Add(MakeQueueBtn("Remove", TransferAction.RemoveFromDevice, dangerStyle: true));
                break;
        }

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };
        Grid.SetColumn(thumb, 0);
        Grid.SetColumn(infoStack, 1);
        Grid.SetColumn(statusPill, 2);
        Grid.SetColumn(actionsPanel, 3);
        grid.Children.Add(thumb);
        grid.Children.Add(infoStack);
        grid.Children.Add(statusPill);
        grid.Children.Add(actionsPanel);

        return new Border
        {
            Background = queued is not null ? ResBrush("SidebarActiveBgBrush", "#2210B981") : ResBrush("BgCardBrush", "#18181B"),
            BorderBrush = queued is not null ? ResBrush("AccentBrush", "#10B981") : ResBrush("BorderBrushToken", "#2A2F3E"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(12, 8),
            Child = grid
        };
    }

    private void UpdateTransferBar()
    {
        if (!IsDeviceConnected) return;

        var rosterMap = _syncRoster.ToDictionary(
            i => PocketLibraryService.MakeSyncKey(i.Kind, i.Filename),
            StringComparer.OrdinalIgnoreCase
        );

        int nPush = 0, nUpd = 0, nPull = 0, nRem = 0;
        long deltaDeviceBytes = 0;
        long ioBytes = 0;

        foreach (var (key, op) in _transferQueue)
        {
            if (!rosterMap.TryGetValue(key, out DeviceSyncItem? item)) continue;
            switch (op.Action)
            {
                case TransferAction.Push:
                    nPush++;
                    deltaDeviceBytes += item.LibrarySizeBytes;
                    ioBytes += item.LibrarySizeBytes;
                    break;
                case TransferAction.UpdateOnDevice:
                    nUpd++;
                    deltaDeviceBytes += item.LibrarySizeBytes - item.DeviceSizeBytes;
                    ioBytes += item.LibrarySizeBytes;
                    break;
                case TransferAction.Pull:
                    nPull++;
                    ioBytes += item.DeviceSizeBytes;
                    break;
                case TransferAction.RemoveFromDevice:
                    nRem++;
                    deltaDeviceBytes -= item.DeviceSizeBytes;
                    break;
            }
        }

        if (_deviceTotalBytes > 0)
        {
            long used = Math.Max(0, _deviceTotalBytes - _deviceFreeBytes);
            double pct = Math.Clamp((used / (double)_deviceTotalBytes) * 100.0, 0, 100);
            DevStorageFillBorder.Width = 220.0 * (pct / 100.0);
            string deltaStr = deltaDeviceBytes == 0 ? "" : $" · After transfer: {(deltaDeviceBytes > 0 ? "+" : "")}{FmtBytes(deltaDeviceBytes)}";
            DevStorageBarText.Text = $"{FmtBytes(_deviceFreeBytes)} free of {FmtBytes(_deviceTotalBytes)}{deltaStr}";
        }
        else
        {
            DevStorageBarText.Text = "Storage: —";
            DevStorageFillBorder.Width = 0;
        }

        int totalOps = nPush + nUpd + nPull + nRem;
        if (totalOps == 0)
        {
            TransferQueueSummaryText.Text = "Select items above to queue a batch transfer";
            ClearTransferQueueBtn.IsEnabled = false;
            ApplyTransferBtn.IsEnabled = false;
            ApplyTransferBtn.Content = "Apply Transfer";
        }
        else
        {
            var bits = new List<string>();
            if (nPush > 0) bits.Add($"Push {nPush}");
            if (nUpd > 0) bits.Add($"Update {nUpd}");
            if (nPull > 0) bits.Add($"Pull {nPull}");
            if (nRem > 0) bits.Add($"Remove {nRem}");
            int estSec = Math.Max(1, (int)Math.Ceiling(ioBytes / UsbReadBytesPerSec));
            string eta = ioBytes > 0 ? $" · ~{estSec}s over USB" : "";
            TransferQueueSummaryText.Text = $"Queued: {string.Join(" · ", bits)}{eta}";
            ClearTransferQueueBtn.IsEnabled = !_isTransferring;
            ApplyTransferBtn.IsEnabled = !_isTransferring;
            ApplyTransferBtn.Content = $"Apply Transfer ({totalOps})";
        }
    }

    private void OnClearTransferQueueClicked(object? sender, RoutedEventArgs e)
    {
        _transferQueue.Clear();
        RenderDeviceTransferView();
    }

    private async void OnApplyTransferClicked(object? sender, RoutedEventArgs e)
    {
        var ops = _transferQueue.Values.ToList();
        if (ops.Count == 0) return;
        await RunTransfersAsync(ops, clearQueueOnFinish: true);
    }

    // --- Device Hub: Captures (On Device + Archived in Library) ---
    private void RenderCapturesView()
    {
        DeviceCapturesWrapPanel.Children.Clear();
        if (!IsDeviceConnected)
        {
            DeviceCapturesWrapPanel.Children.Add(new TextBlock
            {
                Text = "Connect BOOX Picco via USB Transfer Mode to view and archive device screenshots.",
                FontSize = 12, Foreground = ResBrush("TextMutedBrush", "#94A3B8")
            });
        }
        else if (_devicePayload!.Screenshots.Count == 0)
        {
            DeviceCapturesWrapPanel.Children.Add(new TextBlock
            {
                Text = "No screenshots found in screenshots/ on the Picco.",
                FontSize = 12, Foreground = ResBrush("TextMutedBrush", "#94A3B8")
            });
        }
        else
        {
            foreach (PiccoScreenshotEntry s in _devicePayload.Screenshots)
            {
                var img = new Image { Width = 136, Height = 226, Stretch = Stretch.UniformToFill };
                if (_devicePayload.ScreenshotPngs.TryGetValue(s.Filename, out byte[]? png))
                {
                    Bitmap? av = PngBytesToBitmap(png);
                    if (av is not null) img.Source = av;
                }
                string archName = Path.GetFileNameWithoutExtension(s.Filename) + ".png";
                bool alreadyArchived = _archivedCaptures.Any(c => string.Equals(c.Filename, archName, StringComparison.OrdinalIgnoreCase));

                var archBtn = new Button
                {
                    Classes = { "secondaryPillBtn" },
                    Content = alreadyArchived ? "Archived ✓" : "Archive to Library",
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    MinHeight = 26, Padding = new Thickness(8, 2), FontSize = 11
                };
                string capFn = s.Filename;
                archBtn.Click += async (_, _) => await ArchiveSingleCaptureAsync(capFn);

                DeviceCapturesWrapPanel.Children.Add(new Border
                {
                    Width = 152,
                    Background = ResBrush("BgCardBrush", "#13151D"),
                    BorderBrush = ResBrush("BorderBrushToken", "#252834"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(8),
                    Margin = new Thickness(0, 0, 12, 12),
                    Child = new StackPanel
                    {
                        Spacing = 5,
                        Children =
                        {
                            img,
                            new TextBlock { Text = s.Filename, FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = ResBrush("TextPrimaryBrush", "#F8FAFC"), TextTrimming = TextTrimming.CharacterEllipsis },
                            archBtn
                        }
                    }
                });
            }
        }

        ArchivedCapturesWrapPanel.Children.Clear();
        if (_archivedCaptures.Count == 0)
        {
            ArchivedCapturesWrapPanel.Children.Add(new TextBlock
            {
                Text = "No archived captures in library/captures/ yet.",
                FontSize = 12, Foreground = ResBrush("TextMutedBrush", "#94A3B8")
            });
        }
        else
        {
            foreach (ArchivedCaptureEntry c in _archivedCaptures)
            {
                var img = new Image { Width = 136, Height = 226, Stretch = Stretch.UniformToFill };
                if (_archivedCapturePngs.TryGetValue(c.Filename, out byte[]? png))
                {
                    Bitmap? av = PngBytesToBitmap(png);
                    if (av is not null) img.Source = av;
                }
                var delBtn = new Button
                {
                    Classes = { "dangerPillBtn" },
                    Content = "Delete",
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    MinHeight = 26, Padding = new Thickness(8, 2), FontSize = 11
                };
                string delName = c.Filename;
                delBtn.Click += async (_, _) =>
                {
                    await Task.Run(() => _library.DeleteArchivedCapture(_libraryRoot, delName), _appCts.Token);
                    ShowToast($"Deleted archived capture {delName}");
                    await RefreshLocalLibraryAsync();
                };

                ArchivedCapturesWrapPanel.Children.Add(new Border
                {
                    Width = 152,
                    Background = ResBrush("BgCardBrush", "#13151D"),
                    BorderBrush = ResBrush("BorderBrushToken", "#252834"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(8),
                    Margin = new Thickness(0, 0, 12, 12),
                    Child = new StackPanel
                    {
                        Spacing = 5,
                        Children =
                        {
                            img,
                            new TextBlock { Text = c.Filename, FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = ResBrush("TextPrimaryBrush", "#F8FAFC"), TextTrimming = TextTrimming.CharacterEllipsis },
                            delBtn
                        }
                    }
                });
            }
        }
    }

    private async Task ArchiveSingleCaptureAsync(string filename)
    {
        if (!EnsureConnected()) return;
        try
        {
            string outName = await Task.Run(() => _library.ArchiveDeviceCapture(_activeRoot!, _libraryRoot, filename, _device), _appCts.Token);
            ShowToast($"Archived {outName} to Library");
            await RefreshLocalLibraryAsync();
        }
        catch (Exception ex)
        {
            ShowToast($"Archive failed: {ex.Message}");
        }
    }

    private async void OnArchiveAllCapturesClicked(object? sender, RoutedEventArgs e)
    {
        if (!EnsureConnected() || _devicePayload is null) return;
        int count = 0;
        foreach (PiccoScreenshotEntry s in _devicePayload.Screenshots.ToList())
        {
            try
            {
                await Task.Run(() => _library.ArchiveDeviceCapture(_activeRoot!, _libraryRoot, s.Filename, _device), _appCts.Token);
                count++;
            }
            catch { }
        }
        ShowToast($"Archived {count} capture(s) to library/captures/");
        await RefreshLocalLibraryAsync();
    }

    // --- Device Hub: Stats & Settings ---
    private void RenderStatsView()
    {
        bool connected = IsDeviceConnected && _devicePayload is not null;
        DevStatsDisconnectedNote.IsVisible = !connected;
        StatsContentPanel.IsVisible = connected;
        if (!connected) return;

        PiccoReadingStats st = _devicePayload!.Stats;
        StatsKpiGrid.Children.Clear();

        void AddKpi(int col, string val, string lbl)
        {
            var b = new Border
            {
                Background = ResBrush("BgCardBrush", "#13151D"),
                BorderBrush = ResBrush("BorderBrushToken", "#252834"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(16, 14),
                Child = new StackPanel
                {
                    Spacing = 3,
                    Children =
                    {
                        new TextBlock { Text = val, FontSize = 22, FontWeight = FontWeight.ExtraBold, Foreground = ResBrush("TextPrimaryBrush", "#F8FAFC") },
                        new TextBlock { Text = lbl, FontSize = 11.5, Foreground = ResBrush("TextMutedBrush", "#94A3B8") }
                    }
                }
            };
            Grid.SetColumn(b, col);
            StatsKpiGrid.Children.Add(b);
        }

        AddKpi(0, $"{st.TodayActiveSeconds / 60} min", $"Active Today ({st.TodayDate})");
        AddKpi(2, st.TotalPageTurns.ToString(), "Total Page Turns");
        AddKpi(4, $"{st.WeekActiveSeconds / 60} min", $"This Week · {st.StreakDays}d Streak");
        AddKpi(6, st.ReadingCount.ToString(), "Books In Progress");

        HourlyChartGrid.Children.Clear();
        HourlyChartGrid.ColumnDefinitions.Clear();
        int maxS = Math.Max(1, st.HourlySeconds.Max());
        for (int hr = 0; hr < 24; hr++)
        {
            HourlyChartGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            double barH = Math.Max(3.0, (st.HourlySeconds[hr] / (double)maxS) * 100.0);
            var colStack = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(2, 0), Spacing = 4 };
            colStack.Children.Add(new Border { Height = barH, Background = ResBrush("AccentBrush", "#3B82F6"), CornerRadius = new CornerRadius(2, 2, 0, 0) });
            colStack.Children.Add(new TextBlock { Text = hr % 3 == 0 ? hr.ToString() : "", FontSize = 10, Foreground = ResBrush("TextMutedBrush", "#64748B"), HorizontalAlignment = HorizontalAlignment.Center });
            Grid.SetColumn(colStack, hr);
            HourlyChartGrid.Children.Add(colStack);
        }
    }

    private void RenderDeviceSettings()
    {
        if (_devicePayload?.Settings is not PiccoSettingsBundle b) return;
        SetSleepModeCombo.SelectedIndex = Math.Clamp(b.SleepScreenCoverMode, 0, 1);
        SetSleepPathBox.Text = b.SleepWallpaperPath;
        SetRefreshBox.Text = b.RefreshFrequency.ToString();
        SetTimeoutBox.Text = b.SleepTimeout.ToString();
        SetShowTitleCheck.IsChecked = b.StatusBarTitle != 0;
        SetHideBattCheck.IsChecked = b.HideBatteryPercentage != 0;

        SetFontSizeBox.Text = b.FontSize.ToString();
        SetEmboldenBox.Text = b.EmboldenLevel.ToString();
        SetLineHeightBox.Text = b.LineHeight.ToString();
        SetMarginBox.Text = b.ScreenMargin.ToString();
        SetTouchTurnCheck.IsChecked = b.TouchPageTurn;
        SetNightModeCheck.IsChecked = b.NightMode;
    }

    private async void OnSaveSettingsClicked(object? sender, RoutedEventArgs e)
    {
        if (!EnsureConnected()) return;
        var b = new PiccoSettingsBundle
        {
            SleepScreenCoverMode = Math.Max(0, SetSleepModeCombo.SelectedIndex),
            SleepWallpaperPath = SetSleepPathBox.Text ?? "",
            RefreshFrequency = int.TryParse(SetRefreshBox.Text, out int rf) ? rf : 3,
            SleepTimeout = int.TryParse(SetTimeoutBox.Text, out int st) ? st : 2,
            StatusBarTitle = (SetShowTitleCheck.IsChecked ?? true) ? 1 : 0,
            HideBatteryPercentage = (SetHideBattCheck.IsChecked ?? true) ? 1 : 0,
            FontSize = int.TryParse(SetFontSizeBox.Text, out int fs) ? fs : 19,
            EmboldenLevel = int.TryParse(SetEmboldenBox.Text, out int eb) ? eb : 2,
            LineHeight = int.TryParse(SetLineHeightBox.Text, out int lh) ? lh : 2,
            ScreenMargin = int.TryParse(SetMarginBox.Text, out int sm) ? sm : 2,
            TouchPageTurn = SetTouchTurnCheck.IsChecked ?? true,
            NightMode = SetNightModeCheck.IsChecked ?? false,
        };
        await Task.Run(() => _device.SaveSettings(_activeRoot!, b), _appCts.Token);
        ShowToast("Saved device & reader settings to Picco");
        await RefreshDeviceOnlyAsync();
    }
}
