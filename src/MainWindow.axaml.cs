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
    private const double AutoCollapseSidebarWidth = 972.0;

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
    private List<FinishedBookRecord> _finishedBooks = new();

    // Connected Device State (null/empty when disconnected)
    private PiccoDevicePayload? _devicePayload;
    private List<DeviceSyncItem> _syncRoster = new();

    private const string QueueCollectionId = "__queue__";
    private const string FictionCollectionId = "__fiction__";
    private const string NonfictionCollectionId = "__nonfiction__";
    private const string DeweyCollectionPrefix = "dewey:";
    private const string UncatalogedCollectionId = "dewey:uncataloged";

    private Dictionary<string, Bitmap> _decodedCoverBitmaps = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, Bitmap> _decodedWallpaperBitmaps = new(StringComparer.OrdinalIgnoreCase);
    private bool _resetCollectionScroll;

    private LibraryCatalogData _catalog = new();
    private PocketLibraryService.CachedDeviceSettingsData _deviceSettingsCache = new();
    private bool _suppressReaderStudioEvents;
    private readonly Dictionary<string, SKTypeface> _readerPreviewTypefaces = new(StringComparer.OrdinalIgnoreCase);
    private string? _activeCollectionId;
    private string _libCategoryFilter = "all";
    private string _libGenreFilter = "";
    private bool _suppressGenreFilterEvent;
    private bool _suppressDeweyClassEvent;
    private bool _stacksSidebarExpanded;
    private string? _promptRenameCollectionId;
    private string? _draggingBookFilename;
    private Control? _dragCandidateCard;
    private string? _dragCandidateFilename;
    private Point _dragStartPt;
    private bool _isInAppDragging;
    private Border? _activeDragGhost;
    private TextBlock? _activeDragGhostPill;
    private string? _dragHoverTargetId;
    private string? _activeQueuePreviewFilename;
    private bool _activeQueuePreviewMini;
    private DateTime _suppressNextCardClickUntilUtc = DateTime.MinValue;
    private readonly List<(Control Target, string TargetId, string DisplayName)> _sidebarDropTargets = new();
    private int _queuePreviewHideGen;
    private bool _isConfirmingQueueDrop;
    private bool _syncRemoveDropdownOpen;
    private readonly List<(string Filename, CheckBox Box, bool IsDeviceOnly)> _syncRemoveChecks = new();
    private PiccoBookEntry? _activeBook;
    private PiccoWallpaperEntry? _activeWallpaper;
    private string _currentView = "library";
    private string _currentLibraryTab = "home";
    private string _returnView = "library";
    private string _returnLibraryTab = "home";
    private string _currentDeviceTab = "home";
    private string _returnDeviceTab = "home";
    private string _sortMode = "title";
    private bool _sortAsc = true;
    private bool _userCollapsedSidebar;
    private bool _autoCollapsedSidebar;
    private bool IsSidebarCollapsed => _userCollapsedSidebar || _autoCollapsedSidebar;
    private sealed record NavState(
        string View,
        string LibraryTab,
        string DeviceTab,
        string? BookFilename,
        string? WallpaperFilename,
        string? CollectionId = null
    );

    private readonly Stack<NavState> _navHistory = new();
    private NavState? _lastRecordedNav;
    private bool _navInitialized;
    private bool _isNavigatingBack;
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
        _navInitialized = true;
        _lastRecordedNav = CaptureNavState();
        UpdateBackButtonState();
        UpdateSortButtonVisuals();

        if (AppUpdateVersionText is not null)
            AppUpdateVersionText.Text = $"Installed version: {AppVersionInfo.FormatDisplay(_buildInfo.Version)}";
        if (AppVersionFooterText is not null)
            AppVersionFooterText.Text = $"Pocket Stacks {AppVersionInfo.FormatDisplay(_buildInfo.Version)}";

        PopulateDetailDeweyCombo();

        LibHomePanel.AddHandler(DragDrop.DragEnterEvent, OnLibraryBooksDragEnter);
        LibHomePanel.AddHandler(DragDrop.DragOverEvent, OnLibraryBooksDragOver);
        LibHomePanel.AddHandler(DragDrop.DragLeaveEvent, OnLibraryBooksDragLeave);
        LibHomePanel.AddHandler(DragDrop.DropEvent, OnLibraryBooksDrop);
        LibBooksPanel.AddHandler(DragDrop.DragEnterEvent, OnLibraryBooksDragEnter);
        LibBooksPanel.AddHandler(DragDrop.DragOverEvent, OnLibraryBooksDragOver);
        LibBooksPanel.AddHandler(DragDrop.DragLeaveEvent, OnLibraryBooksDragLeave);
        LibBooksPanel.AddHandler(DragDrop.DropEvent, OnLibraryBooksDrop);
        AddHandler(InputElement.PointerMovedEvent, OnWindowPointerMovedForDrag, RoutingStrategies.Tunnel);
        AddHandler(InputElement.PointerReleasedEvent, OnWindowPointerReleasedForDrag, RoutingStrategies.Tunnel);
        AddHandler(InputElement.PointerCaptureLostEvent, OnWindowPointerCaptureLostForDrag);
        AddHandler(InputElement.KeyDownEvent, OnWindowKeyDownForDrag, RoutingStrategies.Tunnel);
        SizeChanged += OnWindowSizeChanged;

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

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        UpdateResponsiveSidebar(Bounds.Width > 0 ? Bounds.Width : Width, forceApply: true);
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
        if (AppAutoSyncFontsCheck is not null)
            AppAutoSyncFontsCheck.IsChecked = _appSettings.AutoSyncFonts;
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
        if (AppAutoSyncFontsCheck is not null)
            _appSettings.AutoSyncFonts = AppAutoSyncFontsCheck.IsChecked ?? true;
        if (AppCheckUpdatesOnLaunchCheck is not null)
            _appSettings.CheckForUpdatesOnLaunch = AppCheckUpdatesOnLaunchCheck.IsChecked ?? true;
        if (ArtAutoTrimCheck is not null)
            ArtAutoTrimCheck.IsChecked = _appSettings.AutoTrimArtBorders;
        _appSettings.CoverScraperSource = ComboTag(AppScraperSourceCombo, "auto");
        ImpConvertOpubCheck.IsChecked = _appSettings.ConvertToOpubOnImport;
        try { PiccoAppSettings.Save(_appSettings); } catch { }
        RenderFonts();
        UpdateTransferBar();
    }

    private async void OnBrowseLibraryFolderClicked(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose Pocket Stacks Library Folder",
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

    private Bitmap? GetCachedBookCoverBitmap(string filename)
    {
        if (_decodedCoverBitmaps.TryGetValue(filename, out Bitmap? cached))
            return cached;
        if (!_bookCoverPngs.TryGetValue(filename, out byte[]? png) || png is not { Length: > 0 })
            return null;
        Bitmap? bmp = PngBytesToBitmap(png);
        if (bmp is not null)
            _decodedCoverBitmaps[filename] = bmp;
        return bmp;
    }

    private Bitmap? GetCachedWallpaperBitmap(string filename)
    {
        if (_decodedWallpaperBitmaps.TryGetValue(filename, out Bitmap? cached))
            return cached;
        if (!_wallpaperPngs.TryGetValue(filename, out byte[]? png) || png is not { Length: > 0 })
            return null;
        Bitmap? bmp = PngBytesToBitmap(png);
        if (bmp is not null)
            _decodedWallpaperBitmaps[filename] = bmp;
        return bmp;
    }

    private void ClearDecodedBitmapCaches()
    {
        // Swap fresh dictionaries rather than eagerly disposing bitmaps that may still be mid-frame.
        _decodedCoverBitmaps = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        _decodedWallpaperBitmaps = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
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

    private void OnSettingsTocClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string sec }) return;
        SelectSettingsSection(sec);
    }

    private void SelectSettingsSection(string sec)
    {
        void UpdateTocBtn(Button? b, string t)
        {
            if (b is null) return;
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
        UpdateTocBtn(SettingsTocFontsBtn, "fonts");
        UpdateTocBtn(SettingsTocDeviceBtn, "device");
        UpdateTocBtn(SettingsTocReaderBtn, "reader");
        UpdateTocBtn(SettingsTocUpdatesBtn, "updates");

        Control? target = sec switch
        {
            "library" => SettingsSecLibrary,
            "fonts" => SettingsSecFonts,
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

                UpdateBannerText.Text = $"Pocket Stacks {verDisp} is available{sizeStr}";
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
    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
        => UpdateResponsiveSidebar(e.NewSize.Width);

    private void UpdateResponsiveSidebar(double windowWidth, bool forceApply = false)
    {
        if (windowWidth <= 0) return;
        bool shouldAutoCollapse = windowWidth < AutoCollapseSidebarWidth;
        if (forceApply || shouldAutoCollapse != _autoCollapsedSidebar)
        {
            _autoCollapsedSidebar = shouldAutoCollapse;
            ApplySidebarVisualState();
            RenderLibraryHome();
            if (_currentView == "collection" && string.Equals(_activeCollectionId, NonfictionCollectionId, StringComparison.Ordinal))
                RenderCollectionView();
        }
    }

    private void ApplySidebarVisualState()
    {
        bool collapsed = IsSidebarCollapsed;
        SidebarPanel.Width = collapsed ? 64 : 188;
        ExpandedNavPanel.IsVisible = !collapsed;
        MiniNavPanel.IsVisible = collapsed;
        if (NavSettingsBtn is not null) NavSettingsBtn.IsVisible = !collapsed;
        if (MiniSettingsBtn is not null) MiniSettingsBtn.IsVisible = collapsed;
        SidebarBrandWordmark.IsVisible = !collapsed;
        SidebarCollapseText.IsVisible = !collapsed;
        SidebarToggleIcon.Data = Geometry.Parse(collapsed
            ? "M8.59 16.59L10 18l6-6-6-6-1.41 1.41L13.17 12z"
            : "M15.41 7.41L14 6l-6 6 6 6 1.41-1.41L10.83 12z");
        SidebarToggleBtn.IsEnabled = !_autoCollapsedSidebar;
        ToolTip.SetTip(
            SidebarToggleBtn,
            _autoCollapsedSidebar
                ? "Widen window to expand sidebar"
                : (collapsed ? "Expand sidebar" : "Collapse sidebar"));
    }

    private void OnSidebarToggleClicked(object? sender, RoutedEventArgs e)
    {
        if (_autoCollapsedSidebar) return;
        _userCollapsedSidebar = !_userCollapsedSidebar;
        ApplySidebarVisualState();
    }

    private void OnNavClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        if (tag == "library")
            _currentLibraryTab = "home";
        else if (tag == "device")
            _currentDeviceTab = "home";
        SwitchView(tag);
    }

    private void OnOpenDeviceTabClicked(object? sender, RoutedEventArgs e)
    {
        _currentDeviceTab = "home";
        SwitchView("device");
    }

    private void OnOpenLibraryTabClicked(object? sender, RoutedEventArgs e)
    {
        _currentLibraryTab = "home";
        SwitchView("library");
    }

    private NavState CaptureNavState()
        => new(
            _currentView,
            _currentLibraryTab,
            _currentDeviceTab,
            _currentView == "detail" ? _activeBook?.Filename : null,
            _currentView == "artdetail" ? _activeWallpaper?.Filename : null,
            _currentView == "collection" ? _activeCollectionId : null
        );

    private void UpdateBackButtonState()
    {
        if (TopbarBackBtn is null) return;
        bool canGoBack = _navHistory.Count > 0 || _currentView is "detail" or "artdetail" or "finished";
        TopbarBackBtn.IsEnabled = canGoBack;
        TopbarBackBtn.Opacity = canGoBack ? 1.0 : 0.35;
    }

    private void CommitNavTransition()
    {
        NavState current = CaptureNavState();
        if (!_navInitialized)
        {
            _lastRecordedNav = current;
            UpdateBackButtonState();
            return;
        }
        if (!_isNavigatingBack && _lastRecordedNav is not null && _lastRecordedNav != current)
        {
            _navHistory.Push(_lastRecordedNav);
        }
        _lastRecordedNav = current;
        UpdateBackButtonState();
    }

    private void OnLibraryTabClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tab }) return;
        if (_currentView != "library")
            SwitchView(tab == "books" ? "books" : tab == "sleep" ? "sleep" : "library-home");
        else
            SwitchLibraryTab(tab);
    }

    private void SwitchLibraryTab(string tab)
    {
        if (tab is not ("home" or "books" or "sleep")) tab = "home";
        _currentLibraryTab = tab;
        LibHomePanel.IsVisible = tab == "home";
        LibBooksPanel.IsVisible = tab == "books";
        LibSleepPanel.IsVisible = tab == "sleep";
        UpdateTopbarToolbars();
        UpdateSidebarSubNavVisuals();
        CommitNavTransition();
    }

    private void SwitchView(string viewTag)
    {
        bool scrollToFontsSettings = false;
        // Support legacy --initial-view aliases cleanly
        switch (viewTag)
        {
            case "library":
            case "library-home":
                viewTag = "library";
                _currentLibraryTab = "home";
                break;
            case "books":
            case "library-books":
                viewTag = "library";
                _currentLibraryTab = "books";
                break;
            case "art":
            case "sleep":
            case "images":
                viewTag = "library";
                _currentLibraryTab = "sleep";
                break;
            case "fiction":
                viewTag = "collection";
                _activeCollectionId = FictionCollectionId;
                _resetCollectionScroll = true;
                break;
            case "nonfiction":
                viewTag = "collection";
                _activeCollectionId = NonfictionCollectionId;
                _resetCollectionScroll = true;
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
                viewTag = "settings";
                scrollToFontsSettings = true;
                break;
            case "device":
            case "device-home":
            case "captures":
            case "stats":
            case "quotes":
                viewTag = "device";
                _currentDeviceTab = "home";
                break;
            case "transfer":
            case "device-books":
                viewTag = "device";
                _currentDeviceTab = "books";
                break;
            case "device-images":
                viewTag = "device";
                _currentDeviceTab = "images";
                break;
        }

        if (viewTag is not ("library" or "collection" or "detail" or "artdetail" or "device" or "finished" or "artstudio" or "settings"))
            viewTag = "library";

        _currentView = viewTag;

        LibraryView.IsVisible = viewTag == "library";
        CollectionView.IsVisible = viewTag == "collection";
        BookDetailView.IsVisible = viewTag == "detail";
        ArtDetailView.IsVisible = viewTag == "artdetail";
        DeviceView.IsVisible = viewTag == "device";
        if (FinishedBooksView is not null) FinishedBooksView.IsVisible = viewTag == "finished";
        ArtStudioView.IsVisible = viewTag == "artstudio";
        SettingsView.IsVisible = viewTag == "settings";

        if (viewTag == "collection")
        {
            RenderCollectionView();
        }
        if (viewTag == "artdetail" && _activeWallpaper is null && _wallpapers.Count > 0)
        {
            _activeWallpaper = _wallpapers[0];
            PopulateArtDetail(_activeWallpaper);
        }

        if (viewTag == "library")
        {
            LibHomePanel.IsVisible = _currentLibraryTab == "home";
            LibBooksPanel.IsVisible = _currentLibraryTab == "books";
            LibSleepPanel.IsVisible = _currentLibraryTab == "sleep";
        }
        if (viewTag == "device")
        {
            RenderDeviceHome();
            UpdateTransferBar();
        }
        if (viewTag == "finished")
        {
            RenderFinishedBooksView();
        }
        if (viewTag == "artstudio")
        {
            UpdateArtStudioModeUi();
        }

        UpdateTopbarToolbars();
        UpdateSidebarSubNavVisuals();
        CommitNavTransition();

        if (scrollToFontsSettings)
        {
            Dispatcher.UIThread.Post(() => SelectSettingsSection("fonts"), DispatcherPriority.Background);
        }
    }

    private void UpdateSidebarSubNavVisuals()
    {
        bool inImages = (_currentView == "library" && _currentLibraryTab == "sleep") || _currentView == "artdetail";
        bool inStacks = (_currentView == "library" && _currentLibraryTab != "sleep") || _currentView == "detail";
        bool inCol = _currentView == "collection";
        bool inQueue = inCol && string.Equals(_activeCollectionId, QueueCollectionId, StringComparison.Ordinal);
        bool inDev = _currentView is "device" or "finished";
        bool inStudio = _currentView == "artstudio";
        bool inSet = _currentView == "settings";

        NavLibraryBtn.Classes.Set("active", inStacks);
        if (NavImagesBtn is not null) NavImagesBtn.Classes.Set("active", inImages);
        NavDeviceBtn.Classes.Set("active", inDev);
        NavArtStudioBtn.Classes.Set("active", inStudio);
        NavSettingsBtn.Classes.Set("active", inSet);
        NavTransferQueueBtn.Classes.Set("active", inQueue);

        MiniLibraryBtn.Classes.Set("active", inStacks);
        if (MiniImagesBtn is not null) MiniImagesBtn.Classes.Set("active", inImages);
        MiniDeviceBtn.Classes.Set("active", inDev);
        MiniArtStudioBtn.Classes.Set("active", inStudio);
        MiniSettingsBtn.Classes.Set("active", inSet);
        MiniTransferQueueBtn.Classes.Set("active", inQueue);

        RenderSidebarCollections();
    }

    private void UpdateTopbarToolbars()
    {
        if (TopbarLibraryBar is not null) TopbarLibraryBar.IsVisible = _currentView is "library" or "collection";
        if (TopbarDeviceBar is not null) TopbarDeviceBar.IsVisible = _currentView == "device" && IsDeviceConnected;
        TopbarBookDetailBar.IsVisible = _currentView == "detail";
        if (TopbarArtDetailBar is not null) TopbarArtDetailBar.IsVisible = _currentView == "artdetail";
        if (TopbarFinishedBooksBar is not null) TopbarFinishedBooksBar.IsVisible = _currentView == "finished";
        TopbarArtStudioBar.IsVisible = _currentView == "artstudio";
        UpdateBackButtonState();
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
        _lastConnectedState = false;

        NavDeviceDot.Fill = Brush("#EF4444");
        if (MiniNavDeviceDot is not null) MiniNavDeviceDot.Fill = Brush("#EF4444");

        // Library controls stay enabled offline! Only Device-only controls disable.
        OpenImportBtn.IsEnabled = true;
        SaveDeviceSettingsBtn.IsEnabled = true;
        SaveDeviceSettingsTocBtn.IsEnabled = true;
        ArtPushAndActivateCheck.IsEnabled = false;
        ArtPushAndActivateCheck.IsChecked = false;
        ImpAlsoPushPiccoCheck.IsEnabled = false;
        ImpAlsoPushPiccoCheck.IsChecked = false;

        RecomputeAndRenderAll();
        RenderDeviceSettings();
    }

    private sealed record FullLoadSnapshot(
        List<PiccoDriveInfo> Drives,
        string? SelectedRoot,
        string StorageLabel,
        long TotalBytes,
        long FreeBytes,
        bool Connected,
        LocalLibraryPayload Local,
        PiccoDevicePayload? Device,
        List<FinishedBookRecord> FinishedBooks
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
            {
                var offFin = _library.SyncFinishedBooks(_libraryRoot, local.Books);
                return new FullLoadSnapshot(drives, null, "Disconnected", 0, 0, false, local, null, offFin);
            }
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
        {
            var offFin = _library.SyncFinishedBooks(_libraryRoot, local.Books);
            return new FullLoadSnapshot(drives, null, "Disconnected", 0, 0, false, local, null, offFin);
        }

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
            try { _library.SyncAllReadingProgressFromDevice(candidate, _libraryRoot, _device); } catch { }
            try { _library.BackupReadingVaultFromDevice(candidate, _libraryRoot, _device); } catch { }
            try { _library.UpdateLastKnownDeviceSettings(_libraryRoot, devPayload.Settings); } catch { }
            local = MergeDeviceProgressIntoLocal(local, devPayload);
            var fin = _library.SyncFinishedBooks(_libraryRoot, local.Books.Concat(devPayload.Books), candidate, _device);
            return new FullLoadSnapshot(drives, candidate, storage, totalBytes, freeBytes, true, local, devPayload, fin);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            var offFin = _library.SyncFinishedBooks(_libraryRoot, local.Books);
            return new FullLoadSnapshot(drives, null, "Disconnected", 0, 0, false, local, null, offFin);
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
        _finishedBooks = snap.FinishedBooks;

        _activeRoot = snap.SelectedRoot;
        _deviceTotalBytes = snap.TotalBytes;
        _deviceFreeBytes = snap.FreeBytes;
        _devicePayload = snap.Connected ? snap.Device : null;

        if (snap.Connected && _devicePayload is PiccoDevicePayload dp)
        {
            _lastConnectedState = true;
            NavDeviceDot.Fill = Brush("#10B981");
            if (MiniNavDeviceDot is not null) MiniNavDeviceDot.Fill = Brush("#10B981");

            OpenImportBtn.IsEnabled = true;
            SaveDeviceSettingsBtn.IsEnabled = true;
            SaveDeviceSettingsTocBtn.IsEnabled = true;
            ArtPushAndActivateCheck.IsEnabled = true;
            ImpAlsoPushPiccoCheck.IsEnabled = true;

            RecomputeAndRenderAll();
            RenderDeviceSettings();

            if (!string.IsNullOrWhiteSpace(initialBook))
            {
                PiccoBookEntry? match = _books.FirstOrDefault(b => string.Equals(b.Filename, initialBook, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    OpenBookDetail(match);
                    _navHistory.Clear();
                    _lastRecordedNav = CaptureNavState();
                    UpdateBackButtonState();
                }
            }
            else if (!string.IsNullOrWhiteSpace(initialView))
            {
                SwitchView(initialView);
                _navHistory.Clear();
                _lastRecordedNav = CaptureNavState();
                UpdateBackButtonState();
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
            {
                SwitchView(initialView);
                _navHistory.Clear();
                _lastRecordedNav = CaptureNavState();
                UpdateBackButtonState();
            }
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
        ClearDecodedBitmapCaches();
        _customFonts = local.CustomFonts;
        _windowsFonts = local.WindowsFonts;
        _archivedCaptures = local.ArchivedCaptures;
        _archivedCapturePngs = local.ArchivedCapturePngs;
        _catalog = _library.LoadCatalog(local.LibraryRoot);
        _deviceSettingsCache = _library.LoadDeviceSettingsCache(local.LibraryRoot);
        RefreshGenreFilterCombo();
        UpdateCategoryFilterVisuals();
    }

    private async Task RefreshLocalLibraryAsync()
    {
        if (_appCts.IsCancellationRequested) return;
        try
        {
            string libRoot = _libraryRoot;
            LocalLibraryPayload local = await Task.Run(() => _library.LoadLocalLibrary(libRoot, _device, _appCts.Token), _appCts.Token);
            var fin = await Task.Run(() => _library.SyncFinishedBooks(libRoot, local.Books), _appCts.Token);
            if (_appCts.IsCancellationRequested || !string.Equals(libRoot, _libraryRoot, StringComparison.OrdinalIgnoreCase)) return;
            ApplyLocalPayload(local);
            _finishedBooks = fin;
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
            try { _library.SyncAllReadingProgressFromDevice(root, _libraryRoot, _device); } catch { }
            try { _library.BackupReadingVaultFromDevice(root, _libraryRoot, _device); } catch { }
            try { _deviceSettingsCache = _library.UpdateLastKnownDeviceSettings(_libraryRoot, payload.Settings); } catch { }
            _devicePayload = payload;
            _deviceTotalBytes = total;
            _deviceFreeBytes = free;
            MergeDeviceProgressIntoBooks(_books, payload);
            _finishedBooks = await Task.Run(() => _library.SyncFinishedBooks(_libraryRoot, _books.Concat(payload.Books), root, _device), _appCts.Token);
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
            _library.UpdateKnownDeviceBooks(_libraryRoot, _catalog, _devicePayload.Books.Select(b => b.Filename));
        }
        else
        {
            _syncRoster.Clear();
        }

        UpdateTopbarToolbars();
        RenderAllInMemoryViews();
    }

    private void RenderAllInMemoryViews()
    {
        RenderSidebarCollections();
        RenderLibraryHome();
        RenderBookCards();
        if (_currentView == "collection")
            RenderCollectionView();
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
        RenderDeviceHome();
        if (_currentView == "finished")
            RenderFinishedBooksView();
        UpdateTransferBar();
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
        if (TopbarSyncDeviceBtn is not null) TopbarSyncDeviceBtn.IsEnabled = false;
        TransferBarBorder.IsVisible = true;
        TransferIdleRow.IsVisible = false;
        TransferActiveRow.IsVisible = true;
        TransferProgressBar.Value = 0;
        TransferStatusText.Text = "Preparing sync…";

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

            int nonFontPushed = Math.Max(0, res.Pushed - Math.Min(res.Pushed, res.FontsSynced));
            int nonFontUpdated = Math.Max(0, res.Updated - Math.Max(0, res.FontsSynced - res.Pushed));
            bool hadBookOps = ops.Any(o => o.Kind == SyncItemKind.Book);
            DeviceHygieneResult? hygiene = null;
            if (hadBookOps)
            {
                try
                {
                    hygiene = await Task.Run(() => _device.CleanDeviceHygiene(deviceRoot, invalidateLibraryIndex: true), _appCts.Token);
                }
                catch { }
            }
            var parts = new List<string>();
            if (nonFontPushed + nonFontUpdated > 0) parts.Add($"synced {nonFontPushed + nonFontUpdated} item{(nonFontPushed + nonFontUpdated == 1 ? "" : "s")}");
            if (res.Pulled > 0) parts.Add($"saved {res.Pulled} to Library");
            if (res.Removed > 0) parts.Add($"removed {res.Removed} from Picco");
            if (res.FontsSynced > 0) parts.Add($"synced {res.FontsSynced} font{(res.FontsSynced == 1 ? "" : "s")} from Settings");
            if (hygiene is { PrunedRecentCount: > 0 }) parts.Add($"cleaned {hygiene.PrunedRecentCount} stale recent");
            string summary = parts.Count > 0 ? $"Device synced ✓ ({string.Join(", ", parts)})" : "Device is up to date ✓";
            if (res.Errors.Count > 0) summary += $" · {res.Errors.Count} error(s)";
            ShowToast(summary);

            // Reload both local library and live device payload
            _isTransferring = false;
            await LoadAllAsync(showToastOnChange: false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ShowToast($"Sync failed: {ex.Message}");
        }
        finally
        {
            _isTransferring = false;
            TransferActiveRow.IsVisible = false;
            TransferIdleRow.IsVisible = true;
            UpdateTransferBar();
        }
    }

    private Task RunSingleTransferAsync(TransferOperation op)
        => RunTransfersAsync(new[] { op }, clearQueueOnFinish: false);

    private static LocalLibraryPayload MergeDeviceProgressIntoLocal(LocalLibraryPayload local, PiccoDevicePayload dev)
    {
        if (dev.Books.Count == 0 || local.Books.Count == 0) return local;
        var mergedBooks = new List<PiccoBookEntry>(local.Books);
        MergeDeviceProgressIntoBooks(mergedBooks, dev);
        return local with { Books = mergedBooks };
    }

    private static void MergeDeviceProgressIntoBooks(List<PiccoBookEntry> libBooks, PiccoDevicePayload dev)
    {
        var devByFile = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var devByStem = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (PiccoBookEntry db in dev.Books)
        {
            if (db.ProgressPercent <= 0) continue;
            if (!devByFile.TryGetValue(db.Filename, out double prevF) || db.ProgressPercent > prevF)
                devByFile[db.Filename] = db.ProgressPercent;
            string stem = PocketLibraryService.SafeStem(db.Filename);
            if (!devByStem.TryGetValue(stem, out double prevS) || db.ProgressPercent > prevS)
                devByStem[stem] = db.ProgressPercent;
        }

        for (int i = 0; i < libBooks.Count; i++)
        {
            PiccoBookEntry lb = libBooks[i];
            double devProg = 0;
            if (devByFile.TryGetValue(lb.Filename, out double fp)) devProg = fp;
            else if (devByStem.TryGetValue(PocketLibraryService.SafeStem(lb.Filename), out double sp)) devProg = sp;
            if (devProg > 0 && Math.Abs(devProg - lb.ProgressPercent) > 0.01)
                libBooks[i] = lb with { ProgressPercent = devProg };
        }
    }

    private void AddBookShelfRow(StackPanel host, string title, string? seeAllLabel, Action? onSeeAll, IEnumerable<Control> cards)
    {
        var cardList = cards.ToList();
        if (cardList.Count == 0) return;

        var shelfHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 0, 0, 2) };
        var lbl = new TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeight.Bold,
            Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(lbl, 0);
        shelfHeader.Children.Add(lbl);

        if (!string.IsNullOrWhiteSpace(seeAllLabel) && onSeeAll is not null)
        {
            var seeAllBtn = new Button
            {
                Classes = { "chromeBtn" },
                Content = seeAllLabel,
                FontSize = 11.5,
                Foreground = ResBrush("AccentBrush", "#A1A1AA"),
                Padding = new Thickness(8, 2)
            };
            seeAllBtn.Click += (_, _) => onSeeAll();
            Grid.SetColumn(seeAllBtn, 1);
            shelfHeader.Children.Add(seeAllBtn);
        }

        var rowPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0 };
        foreach (Control c in cardList) rowPanel.Children.Add(c);

        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = rowPanel
        };

        host.Children.Add(new StackPanel
        {
            Spacing = 10,
            Children = { shelfHeader, scroller }
        });
    }

    // --- Stacks Home (15 Latest Books Grid, Virtualized) ---

    private void OnLibHomeSeeAllClicked(object? sender, RoutedEventArgs e)
        => SwitchLibraryTab("books");

    private void RenderLibraryHome()
    {
        if (LibHomeBooksGrid is null || LibHomeEmptyHost is null) return;

        if (_books.Count == 0)
        {
            if (LibHomeHeaderRow is not null) LibHomeHeaderRow.IsVisible = false;
            if (LibHomeSeeAllBtn is not null) LibHomeSeeAllBtn.IsVisible = false;
            LibHomeBooksGrid.Clear();

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) };
            var importBtn = new Button { Classes = { "primaryPillBtn" }, Content = "Import Book" };
            importBtn.Click += OnOpenImportModalClicked;
            actions.Children.Add(importBtn);

            LibHomeEmptyHost.Content = new Border
            {
                Width = 380,
                Background = ResBrush("BgCardBrush", "#18181B"),
                BorderBrush = ResBrush("BorderBrushToken", "#2A2F3E"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(24, 22),
                Child = new StackPanel
                {
                    Spacing = 10,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = "No books yet", FontSize = 16, FontWeight = FontWeight.Bold, Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA"), HorizontalAlignment = HorizontalAlignment.Center },
                        new TextBlock
                        {
                            Text = "Import EPUB, MD, TXT, RTF, or OPUB files — or drop them here.",
                            FontSize = 12,
                            Foreground = ResBrush("TextMutedBrush", "#A1A1AA"),
                            TextAlignment = TextAlignment.Center,
                            TextWrapping = TextWrapping.Wrap
                        },
                        actions
                    }
                }
            };
            LibHomeEmptyHost.IsVisible = true;
            return;
        }

        LibHomeEmptyHost.IsVisible = false;
        LibHomeEmptyHost.Content = null;
        if (LibHomeHeaderRow is not null) LibHomeHeaderRow.IsVisible = true;
        if (LibHomeSeeAllBtn is not null) LibHomeSeeAllBtn.IsVisible = _books.Count > 15;

        var recentlyAdded = _books
            .OrderByDescending(b => b.AddedUtc)
            .ThenBy(b => b.Title, StringComparer.OrdinalIgnoreCase)
            .Take(15)
            .ToList();

        LibHomeBooksGrid.SetItems(recentlyAdded, b => BuildBookCard(b, forVirtualizedGrid: true));
    }

    private Control BuildDeweyStacksHeader(IReadOnlyList<SidebarStackEntry> stackEntries)
    {
        double curW = Bounds.Width > 0 ? Bounds.Width : Width;
        bool useTwoCols = !_autoCollapsedSidebar && curW >= AutoCollapseSidebarWidth && stackEntries.Count >= 2;

        if (useTwoCols)
        {
            int leftCount = (stackEntries.Count + 1) / 2;
            var leftCol = new StackPanel { Spacing = 10 };
            var rightCol = new StackPanel { Spacing = 10 };
            for (int i = 0; i < stackEntries.Count; i++)
            {
                Control card = BuildHomeStackCard(stackEntries[i]);
                if (i < leftCount) leftCol.Children.Add(card);
                else rightCol.Children.Add(card);
            }
            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,14,Auto"),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            Grid.SetColumn(leftCol, 0);
            Grid.SetColumn(rightCol, 2);
            grid.Children.Add(leftCol);
            grid.Children.Add(rightCol);
            return grid;
        }

        var rowsStack = new StackPanel
        {
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        foreach (SidebarStackEntry entry in stackEntries)
            rowsStack.Children.Add(BuildHomeStackCard(entry));
        return rowsStack;
    }

    private Control BuildHomeStackCard(SidebarStackEntry entry)
    {
        List<PiccoBookEntry> stackBooks;
        if (entry.IsUncataloged)
        {
            stackBooks = _books.Where(b => !_library.IsBookFiction(_catalog, b.Filename) && string.IsNullOrEmpty(_library.GetBookDeweyClass(_catalog, b.Filename))).ToList();
        }
        else if (entry.IsDewey)
        {
            string clsCode = entry.TargetId[DeweyCollectionPrefix.Length..];
            stackBooks = _books.Where(b => !_library.IsBookFiction(_catalog, b.Filename) && string.Equals(_library.GetBookDeweyClass(_catalog, b.Filename), clsCode, StringComparison.Ordinal)).ToList();
        }
        else
        {
            BookCollection? col = _catalog.Collections.FirstOrDefault(c => string.Equals(c.Id, entry.CustomId, StringComparison.OrdinalIgnoreCase));
            var stems = new HashSet<string>(col?.BookStems ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            stackBooks = _books.Where(b => stems.Contains(PocketLibraryService.SafeStem(b.Filename))).ToList();
        }

        var recentBooks = stackBooks
            .OrderByDescending(b => b.AddedUtc)
            .ThenBy(b => b.Title, StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();

        var coversStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(12, 0, 0, 0)
        };

        foreach (PiccoBookEntry bk in recentBooks)
        {
            Control thumbContent;
            if (GetCachedBookCoverBitmap(bk.Filename) is Bitmap bmp)
            {
                var img = new Image { Source = bmp, Stretch = Stretch.UniformToFill };
                RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
                thumbContent = img;
            }
            else
            {
                thumbContent = new TextBlock
                {
                    Text = MakeMonogram(bk.Title),
                    FontFamily = new FontFamily("Consolas, monospace"),
                    FontSize = 11.5,
                    FontWeight = FontWeight.Bold,
                    Foreground = ResBrush("AccentBrush", "#10B981"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }

            coversStrip.Children.Add(new Panel
            {
                Width = 48,
                Height = 72,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Border
                    {
                        CornerRadius = new CornerRadius(3),
                        Background = ResBrush("PanelInnerBrush", "#121216"),
                        ClipToBounds = true,
                        Child = thumbContent
                    },
                    new Border
                    {
                        Background = Brushes.Transparent,
                        BorderBrush = ResBrush("BorderBrushToken", "#2A2F3E"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(3),
                        IsHitTestVisible = false
                    }
                }
            });
        }

        string pillLabel = entry.IsDewey ? entry.BadgeText : (entry.IsUncataloged ? "UNCATALOGED" : "CUSTOM");
        var pill = new Border
        {
            Background = ResBrush("PanelInnerBrush", "#121216"),
            BorderBrush = ResBrush("BorderSubtleBrush", "#2A2F3E"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = pillLabel,
                FontFamily = new FontFamily("Consolas, monospace"),
                FontSize = 10.5,
                FontWeight = FontWeight.Bold,
                Foreground = entry.IsUncataloged ? ResBrush("TextMutedBrush", "#A1A1AA") : ResBrush("AccentBrush", "#10B981")
            }
        };

        var titleBlock = new TextBlock
        {
            Text = entry.ShortName,
            FontSize = 15,
            FontWeight = FontWeight.Bold,
            Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 158,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var rowContent = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"),
            VerticalAlignment = VerticalAlignment.Stretch,
            Children = { pill, titleBlock, coversStrip }
        };
        Grid.SetColumn(pill, 0);
        Grid.SetColumn(titleBlock, 1);
        Grid.SetColumn(coversStrip, 2);

        var clipBorder = new Border
        {
            Background = ResBrush("BgCardBrush", "#18181B"),
            CornerRadius = new CornerRadius(10),
            Height = 72,
            Padding = new Thickness(12, 0, 6, 0),
            ClipToBounds = true,
            Child = rowContent
        };
        var frameOverlay = new Border
        {
            Classes = { "gameCoverSurface" },
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            IsHitTestVisible = false
        };

        var btn = new Button
        {
            Classes = { "gameCoverCardBtn" },
            Width = 440,
            HorizontalAlignment = HorizontalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0),
            Content = new Panel { Children = { clipBorder, frameOverlay } }
        };
        ToolTip.SetTip(btn, entry.FullTitle);
        string targetId = entry.TargetId;
        btn.Click += (_, _) => OpenCollectionView(targetId);
        return btn;
    }

    private Control BuildBookShelfCard(PiccoBookEntry book, bool showProgressOverlay)
    {
        Control card = BuildBookCard(book);
        if (!showProgressOverlay) return card;

        if (card is Button btn && btn.Content is Panel surface && surface.Children.Count > 0 && surface.Children[0] is Border clip && clip.Child is Grid artHost)
        {
            double pct = Math.Clamp(book.ProgressPercent, 0, 100);
            artHost.Children.Add(new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Background = Brush("#CC0B0D12"),
                Padding = new Thickness(8, 6),
                Child = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    Children =
                    {
                        new ProgressBar
                        {
                            Minimum = 0,
                            Maximum = 100,
                            Value = pct,
                            Height = 5,
                            MinWidth = 0,
                            HorizontalAlignment = HorizontalAlignment.Stretch,
                            VerticalAlignment = VerticalAlignment.Center,
                            Margin = new Thickness(0, 0, 8, 0),
                            Background = ResBrush("ProgressTrackBrush", "#33FFFFFF"),
                            Foreground = ResBrush("AccentBrush", "#10B981")
                        },
                        new TextBlock
                        {
                            Text = $"{pct:0.#}%",
                            FontSize = 10,
                            FontWeight = FontWeight.Bold,
                            Foreground = Brush("#FAFAFA"),
                            VerticalAlignment = VerticalAlignment.Center,
                            [Grid.ColumnProperty] = 1
                        }
                    }
                }
            });
        }
        return card;
    }

    // --- Library Books Grid (Metadata Filters + Drag Sources) ---

    private void OnSearchChanged(object? sender, TextChangedEventArgs e)
    {
        string q = (SearchBox?.Text ?? "").Trim();
        if (!string.IsNullOrEmpty(q) && _currentView == "library" && _currentLibraryTab == "home")
        {
            SwitchLibraryTab("books");
        }
        RenderBookCards();
        RenderWallpapers();
        if (_currentView == "collection")
            RenderCollectionView();
    }

    private void OnDevSearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (_currentView == "device")
            RenderDeviceHome();
    }

    private void UpdateCategoryFilterVisuals()
    {
        if (FilterCatAllBtn is not null) FilterCatAllBtn.Classes.Set("active", _libCategoryFilter == "all");
        if (FilterCatFictionBtn is not null) FilterCatFictionBtn.Classes.Set("active", string.Equals(_libCategoryFilter, "Fiction", StringComparison.OrdinalIgnoreCase));
        if (FilterCatNonfictionBtn is not null) FilterCatNonfictionBtn.Classes.Set("active", string.Equals(_libCategoryFilter, "Nonfiction", StringComparison.OrdinalIgnoreCase));
    }

    private void OnLibCategoryFilterClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string cat }) return;
        _libCategoryFilter = string.IsNullOrEmpty(cat) ? "all" : cat;
        UpdateCategoryFilterVisuals();
        RenderBookCards();
    }

    private void RefreshGenreFilterCombo()
    {
        if (FilterGenreCombo is null) return;
        var allGenres = _catalog.MetadataByStem.Values
            .SelectMany(m => m.Genres ?? Enumerable.Empty<string>())
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g, StringComparer.OrdinalIgnoreCase)
            .ToList();

        _suppressGenreFilterEvent = true;
        try
        {
            FilterGenreCombo.Items.Clear();
            FilterGenreCombo.Items.Add(new ComboBoxItem { Content = "All Genres", Tag = "" });
            int selIdx = 0;
            foreach (string g in allGenres)
            {
                FilterGenreCombo.Items.Add(new ComboBoxItem { Content = g, Tag = g });
                if (!string.IsNullOrEmpty(_libGenreFilter) && string.Equals(g, _libGenreFilter, StringComparison.OrdinalIgnoreCase))
                    selIdx = FilterGenreCombo.Items.Count - 1;
            }
            if (selIdx == 0) _libGenreFilter = "";
            FilterGenreCombo.SelectedIndex = selIdx;
        }
        finally
        {
            _suppressGenreFilterEvent = false;
        }
    }

    private void OnLibGenreFilterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressGenreFilterEvent || FilterGenreCombo is null) return;
        _libGenreFilter = ComboTag(FilterGenreCombo, "");
        RenderBookCards();
    }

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
        if (BooksGrid is null) return;
        string q = (SearchBox.Text ?? "").Trim();

        IEnumerable<PiccoBookEntry> list = _books;
        if (!string.IsNullOrEmpty(q))
        {
            list = list.Where(b =>
                b.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                b.Author.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                b.Filename.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        if (_libCategoryFilter is "Fiction" or "Nonfiction")
        {
            list = list.Where(b =>
                string.Equals(_library.GetBookMeta(_catalog, b.Filename).Category, _libCategoryFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrEmpty(_libGenreFilter))
        {
            list = list.Where(b =>
                (_library.GetBookMeta(_catalog, b.Filename).Genres ?? new List<string>())
                    .Any(g => string.Equals(g, _libGenreFilter, StringComparison.OrdinalIgnoreCase)));
        }

        IOrderedEnumerable<PiccoBookEntry> sorted = _sortMode switch
        {
            "author" => _sortAsc ? list.OrderBy(b => b.Author, StringComparer.OrdinalIgnoreCase) : list.OrderByDescending(b => b.Author, StringComparer.OrdinalIgnoreCase),
            "progress" => _sortAsc ? list.OrderBy(b => b.ProgressPercent) : list.OrderByDescending(b => b.ProgressPercent),
            _ => _sortAsc ? list.OrderBy(b => b.Title, StringComparer.OrdinalIgnoreCase) : list.OrderByDescending(b => b.Title, StringComparer.OrdinalIgnoreCase),
        };

        var items = sorted.ToList();

        if (_books.Count == 0 && string.IsNullOrEmpty(q) && _libCategoryFilter == "all" && string.IsNullOrEmpty(_libGenreFilter))
        {
            BooksGrid.Clear();
            RenderEmptyLibraryCard();
            return;
        }

        if (items.Count == 0)
        {
            BooksGrid.Clear();
            LibBooksEmptyHost.Content = new TextBlock
            {
                Text = "No books match your filters.",
                FontSize = 12.5,
                Foreground = ResBrush("TextMutedBrush", "#A1A1AA"),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            LibBooksEmptyHost.IsVisible = true;
            return;
        }

        LibBooksEmptyHost.IsVisible = false;
        LibBooksEmptyHost.Content = null;

        BooksGrid.SetItems(items, book => BuildBookCard(book, forVirtualizedGrid: true));
    }

    private void RenderEmptyLibraryCard()
    {
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) };
        var importBtn = new Button { Classes = { "primaryPillBtn" }, Content = "Import Book" };
        importBtn.Click += OnOpenImportModalClicked;
        actions.Children.Add(importBtn);

        LibBooksEmptyHost.Content = new Border
        {
            Width = 380,
            Background = ResBrush("BgCardBrush", "#18181B"),
            BorderBrush = ResBrush("BorderBrushToken", "#2A2F3E"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(24, 22),
            Child = new StackPanel
            {
                Spacing = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = "No books yet", FontSize = 16, FontWeight = FontWeight.Bold, Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA"), HorizontalAlignment = HorizontalAlignment.Center },
                    new TextBlock
                    {
                        Text = "Import EPUB, MD, TXT, RTF, or OPUB files — or drop them here.",
                        FontSize = 12,
                        Foreground = ResBrush("TextMutedBrush", "#A1A1AA"),
                        TextAlignment = TextAlignment.Center,
                        TextWrapping = TextWrapping.Wrap
                    },
                    actions
                }
            }
        };
        LibBooksEmptyHost.IsVisible = true;
    }

    private Control BuildBookCard(PiccoBookEntry book, bool forVirtualizedGrid = false)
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

        Bitmap? avCov = GetCachedBookCoverBitmap(book.Filename);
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

        if (_library.IsBookQueued(_catalog, book.Filename))
        {
            artHost.Children.Add(new Border
            {
                Background = Brush("#CC0B291E"),
                BorderBrush = Brush("#10B981"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(7, 7, 0, 0),
                Child = new TextBlock { Text = "QUEUED", FontSize = 9, FontWeight = FontWeight.Bold, Foreground = Brush("#6EE7B7") }
            });
        }

        var clipBorder = new Border
        {
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Child = artHost
        };
        var frameOverlay = new Border
        {
            Classes = { "gameCoverSurface" },
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(10),
            IsHitTestVisible = false
        };
        var surface = new Panel { Children = { clipBorder, frameOverlay } };

        var btn = new Button
        {
            Classes = { "gameCoverCardBtn" },
            Width = 170,
            Height = forVirtualizedGrid ? 255 : double.NaN,
            Margin = forVirtualizedGrid ? new Thickness(0) : new Thickness(0, 0, 14, 16),
            Content = surface
        };
        btn.Click += (_, _) =>
        {
            if (DateTime.UtcNow < _suppressNextCardClickUntilUtc) return;
            OpenBookDetail(book);
        };
        AttachBookDragSource(btn, book.Filename);
        return btn;
    }

    // --- Pointer-Captured In-App Drag-and-Drop (Smooth Ghost + Spring-Loaded Preview, Never Shows Red 🚫 Cursor) ---

    private void AttachBookDragSource(Control card, string filename)
    {
        card.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(card).Properties.IsLeftButtonPressed)
            {
                _dragCandidateCard = card;
                _dragCandidateFilename = filename;
                _dragStartPt = e.GetPosition(this);
            }
        }, RoutingStrategies.Tunnel);
    }

    private void StartInAppBookDrag(string filename, Point windowPt, IPointer pointer)
    {
        _isInAppDragging = true;
        _draggingBookFilename = filename;
        _dragHoverTargetId = null;
        _activeQueuePreviewFilename = null;
        Cursor = new Cursor(StandardCursorType.Hand);
        pointer.Capture(this);

        PiccoBookEntry? bk = _books.FirstOrDefault(b => string.Equals(b.Filename, filename, StringComparison.OrdinalIgnoreCase));
        string title = bk?.Title ?? Path.GetFileNameWithoutExtension(filename);
        string mono = MakeMonogram(title);

        Bitmap? avCov = GetCachedBookCoverBitmap(filename);

        var coverContent = new Panel();
        if (avCov is not null)
        {
            var img = new Image { Source = avCov, Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
            coverContent.Children.Add(img);
        }
        else
        {
            coverContent.Children.Add(new TextBlock
            {
                Text = mono,
                FontSize = 18,
                FontWeight = FontWeight.ExtraBold,
                Foreground = ResBrush("AccentBrush", "#10B981"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        _activeDragGhostPill = new TextBlock
        {
            Text = "Drag to Queue or Stack",
            FontSize = 10,
            FontWeight = FontWeight.Bold,
            Foreground = Brush("#FAFAFA"),
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var ghostStack = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new Panel
                {
                    Width = 92,
                    Height = 138,
                    Children =
                    {
                        new Border
                        {
                            Background = ResBrush("PanelInnerBrush", "#121216"),
                            CornerRadius = new CornerRadius(8),
                            ClipToBounds = true,
                            Child = coverContent
                        },
                        new Border
                        {
                            Background = Brushes.Transparent,
                            BorderBrush = ResBrush("AccentBrush", "#10B981"),
                            BorderThickness = new Thickness(2),
                            CornerRadius = new CornerRadius(8)
                        }
                    }
                },
                new Border
                {
                    Background = Brush("#E60B0D12"),
                    BorderBrush = ResBrush("AccentBrush", "#10B981"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(7, 3),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Child = _activeDragGhostPill
                }
            }
        };

        _activeDragGhost = new Border
        {
            Opacity = 0.94,
            IsHitTestVisible = false,
            Child = ghostStack
        };

        BookDragOverlayCanvas.Children.Clear();
        BookDragOverlayCanvas.Children.Add(_activeDragGhost);
        Canvas.SetLeft(_activeDragGhost, windowPt.X - 46);
        Canvas.SetTop(_activeDragGhost, windowPt.Y - 69);

        UpdateInAppDragHover(windowPt);
    }

    private Rect? GetControlWindowBounds(Control? ctrl, double pad = 4)
    {
        if (ctrl is null || !ctrl.IsVisible) return null;
        Point? origin = ctrl.TranslatePoint(new Point(0, 0), this);
        if (origin is not Point p) return null;
        double w = ctrl.Bounds.Width;
        double h = ctrl.Bounds.Height;
        if (w <= 0 || h <= 0) return null;
        return new Rect(p.X - pad, p.Y - pad, w + pad * 2, h + pad * 2);
    }

    private void ClearAllDragOverHighlights()
    {
        NavTransferQueueBtn.Classes.Remove("dragOver");
        MiniTransferQueueBtn.Classes.Remove("dragOver");
        foreach (var (target, _, _) in _sidebarDropTargets)
            target.Classes.Remove("dragOver");
    }

    private void UpdateInAppDragHover(Point windowPt)
    {
        if (!_isInAppDragging || string.IsNullOrWhiteSpace(_draggingBookFilename)) return;

        bool isMini = IsSidebarCollapsed;
        Control activeQueueZone = isMini ? MiniTransferQueueDropZone : TransferQueueDropZone;
        Control activeQueueBtn = isMini ? MiniTransferQueueBtn : NavTransferQueueBtn;

        // Generous vertical hit-zone that includes the expanded preview slot so it never flickers
        Rect? qRect = GetControlWindowBounds(activeQueueZone, pad: 6);
        if (qRect is Rect qr && qr.Contains(windowPt))
        {
            if (_dragHoverTargetId != QueueCollectionId)
            {
                ClearAllDragOverHighlights();
                _dragHoverTargetId = QueueCollectionId;
                if (!activeQueueBtn.Classes.Contains("dragOver")) activeQueueBtn.Classes.Add("dragOver");
                ShowTransferQueuePreview(_draggingBookFilename, isMini);
                if (_activeDragGhostPill is not null) _activeDragGhostPill.Text = "Drop to Transfer Queue";
            }
            return;
        }

        // Not over Transfer Queue — collapse preview smoothly and check Dewey / Custom stacks
        if (_dragHoverTargetId == QueueCollectionId)
            HideTransferQueuePreview(delayMs: 0);

        (Control Target, string TargetId, string DisplayName)? matched = null;
        foreach (var item in _sidebarDropTargets)
        {
            Rect? tr = GetControlWindowBounds(item.Target, pad: 2);
            if (tr is Rect r && r.Contains(windowPt))
            {
                matched = item;
                break;
            }
        }

        string? nextTargetId = matched?.TargetId;
        if (!string.Equals(nextTargetId, _dragHoverTargetId, StringComparison.OrdinalIgnoreCase))
        {
            ClearAllDragOverHighlights();
            _dragHoverTargetId = nextTargetId;
            if (matched is { } m)
            {
                if (!m.Target.Classes.Contains("dragOver")) m.Target.Classes.Add("dragOver");
                if (_activeDragGhostPill is not null)
                {
                    _activeDragGhostPill.Text = m.TargetId.StartsWith(DeweyCollectionPrefix, StringComparison.Ordinal)
                        ? $"Move to {m.DisplayName}"
                        : $"Add to {m.DisplayName}";
                }
            }
            else
            {
                if (_activeDragGhostPill is not null)
                    _activeDragGhostPill.Text = "Drag to Queue or Stack";
            }
        }
    }

    private void OnWindowPointerMovedForDrag(object? sender, PointerEventArgs e)
    {
        if (!_isInAppDragging)
        {
            if (_dragCandidateCard is null || _dragCandidateFilename is null) return;
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                _dragCandidateCard = null;
                _dragCandidateFilename = null;
                return;
            }
            Point cur = e.GetPosition(this);
            double dx = cur.X - _dragStartPt.X;
            double dy = cur.Y - _dragStartPt.Y;
            if ((dx * dx + dy * dy) < 49.0) return;

            string fn = _dragCandidateFilename;
            _dragCandidateCard = null;
            _dragCandidateFilename = null;
            StartInAppBookDrag(fn, cur, e.Pointer);
            return;
        }

        Point pt = e.GetPosition(this);
        if (_activeDragGhost is not null)
        {
            Canvas.SetLeft(_activeDragGhost, pt.X - 46);
            Canvas.SetTop(_activeDragGhost, pt.Y - 69);
        }
        UpdateInAppDragHover(pt);
    }

    private void CancelInAppDrag()
    {
        _dragCandidateCard = null;
        _dragCandidateFilename = null;
        if (!_isInAppDragging) return;
        _isInAppDragging = false;
        _draggingBookFilename = null;
        _dragHoverTargetId = null;
        _activeQueuePreviewFilename = null;
        Cursor = Cursor.Default;
        ClearAllDragOverHighlights();
        BookDragOverlayCanvas.Children.Clear();
        _activeDragGhost = null;
        _activeDragGhostPill = null;
        if (!_isConfirmingQueueDrop)
            HideTransferQueuePreview(delayMs: 0);
    }

    private void OnWindowPointerCaptureLostForDrag(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_isInAppDragging) CancelInAppDrag();
    }

    private void OnWindowKeyDownForDrag(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _isInAppDragging)
        {
            CancelInAppDrag();
            e.Handled = true;
        }
    }

    private void OnWindowPointerReleasedForDrag(object? sender, PointerReleasedEventArgs e)
    {
        _dragCandidateCard = null;
        _dragCandidateFilename = null;
        if (!_isInAppDragging) return;

        string? filename = _draggingBookFilename;
        string? targetId = _dragHoverTargetId;
        bool isMini = IsSidebarCollapsed;

        _suppressNextCardClickUntilUtc = DateTime.UtcNow.AddMilliseconds(250);
        if (e.Pointer.Captured == this)
            e.Pointer.Capture(null);

        _isInAppDragging = false;
        _draggingBookFilename = null;
        _dragHoverTargetId = null;
        Cursor = Cursor.Default;
        ClearAllDragOverHighlights();
        BookDragOverlayCanvas.Children.Clear();
        _activeDragGhost = null;
        _activeDragGhostPill = null;

        if (string.IsNullOrWhiteSpace(filename) || string.IsNullOrWhiteSpace(targetId))
        {
            _activeQueuePreviewFilename = null;
            HideTransferQueuePreview(delayMs: 0);
            return;
        }

        PiccoBookEntry? bk = _books.FirstOrDefault(b => string.Equals(b.Filename, filename, StringComparison.OrdinalIgnoreCase));
        string display = bk?.Title ?? Path.GetFileNameWithoutExtension(filename);

        if (targetId == QueueCollectionId)
        {
            if (IsBookOnDeviceOrCached(filename))
            {
                ShowToast($"\"{display}\" is already on your BOOX Picco");
                _activeQueuePreviewFilename = null;
                HideTransferQueuePreview(delayMs: 0);
            }
            else
            {
                bool added = _library.SetBookQueued(_libraryRoot, _catalog, filename, true);
                ShowToast(added ? $"Queued \"{display}\" for Picco sync" : $"\"{display}\" is already in Transfer Queue");
                _isConfirmingQueueDrop = true;
                if (!isMini) TransferQueuePreviewHint.Text = added ? "Queued ✓" : "Already Queued ✓";
                HideTransferQueuePreview(delayMs: 320);
            }
        }
        else if (targetId == FictionCollectionId)
        {
            _activeQueuePreviewFilename = null;
            HideTransferQueuePreview(delayMs: 0);
            _library.SetBookCategory(_libraryRoot, _catalog, filename, "Fiction");
            ShowToast($"Moved \"{display}\" to Fiction");
        }
        else if (targetId == NonfictionCollectionId)
        {
            _activeQueuePreviewFilename = null;
            HideTransferQueuePreview(delayMs: 0);
            _library.SetBookCategory(_libraryRoot, _catalog, filename, "Nonfiction");
            ShowToast($"Moved \"{display}\" to Nonfiction");
        }
        else if (targetId.StartsWith(DeweyCollectionPrefix, StringComparison.Ordinal) && targetId != UncatalogedCollectionId)
        {
            _activeQueuePreviewFilename = null;
            HideTransferQueuePreview(delayMs: 0);
            string code = targetId[DeweyCollectionPrefix.Length..];
            DeweyClassInfo? cls = DeweyDecimalCatalog.FindClass(code);
            _library.SetBookDewey(_libraryRoot, _catalog, filename, code);
            ShowToast(cls is not null ? $"Shelved \"{display}\" in {cls.Code} {cls.ShortName}" : $"Updated Dewey class for \"{display}\"");
        }
        else
        {
            _activeQueuePreviewFilename = null;
            HideTransferQueuePreview(delayMs: 0);
            BookCollection? col = _catalog.Collections.FirstOrDefault(c => string.Equals(c.Id, targetId, StringComparison.OrdinalIgnoreCase));
            if (col is not null)
            {
                bool added = _library.AddBookToCollection(_libraryRoot, _catalog, col.Id, filename);
                ShowToast(added ? $"Added \"{display}\" to {col.Name}" : $"\"{display}\" is already in {col.Name}");
            }
        }

        RenderAllInMemoryViews();
        if (_activeBook is not null && string.Equals(_activeBook.Filename, filename, StringComparison.OrdinalIgnoreCase))
            PopulateBookDetail(_activeBook);
    }

    private void ShowTransferQueuePreview(string filename, bool isMini)
    {
        _queuePreviewHideGen++;
        if (string.Equals(_activeQueuePreviewFilename, filename, StringComparison.OrdinalIgnoreCase) &&
            _activeQueuePreviewMini == isMini)
        {
            if (!isMini)
            {
                TransferQueuePreviewHost.Height = 263;
                TransferQueuePreviewHost.Opacity = 1.0;
            }
            else
            {
                MiniTransferQueuePreviewHost.Height = 72;
                MiniTransferQueuePreviewHost.Opacity = 1.0;
            }
            return;
        }

        _activeQueuePreviewFilename = filename;
        _activeQueuePreviewMini = isMini;

        PiccoBookEntry? bk = _books.FirstOrDefault(b => string.Equals(b.Filename, filename, StringComparison.OrdinalIgnoreCase));
        string title = bk?.Title ?? Path.GetFileNameWithoutExtension(filename);
        string mono = MakeMonogram(title);
        bool alreadyQueued = _library.IsBookQueued(_catalog, filename);

        Bitmap? avCov = GetCachedBookCoverBitmap(filename);

        if (!isMini)
        {
            if (avCov is not null)
            {
                TransferQueuePreviewImage.Source = avCov;
                TransferQueuePreviewImage.IsVisible = true;
                TransferQueuePreviewFallback.IsVisible = false;
            }
            else
            {
                TransferQueuePreviewImage.IsVisible = false;
                TransferQueuePreviewFallback.IsVisible = true;
                TransferQueuePreviewMono.Text = mono;
                TransferQueuePreviewTitle.Text = title;
            }
            TransferQueuePreviewHint.Text = alreadyQueued ? "Already Queued ✓" : "Drop to Queue";
            TransferQueuePreviewHost.Height = 263;
            TransferQueuePreviewHost.Opacity = 1.0;
        }
        else
        {
            if (avCov is not null)
            {
                MiniTransferQueuePreviewImage.Source = avCov;
                MiniTransferQueuePreviewImage.IsVisible = true;
                MiniTransferQueuePreviewMono.IsVisible = false;
            }
            else
            {
                MiniTransferQueuePreviewImage.IsVisible = false;
                MiniTransferQueuePreviewMono.IsVisible = true;
                MiniTransferQueuePreviewMono.Text = mono;
            }
            MiniTransferQueuePreviewHost.Height = 72;
            MiniTransferQueuePreviewHost.Opacity = 1.0;
        }
    }

    private void HideTransferQueuePreview(int delayMs = 0)
    {
        int gen = ++_queuePreviewHideGen;
        if (delayMs <= 0)
        {
            _isConfirmingQueueDrop = false;
            _activeQueuePreviewFilename = null;
            TransferQueuePreviewHost.Height = 0;
            TransferQueuePreviewHost.Opacity = 0;
            MiniTransferQueuePreviewHost.Height = 0;
            MiniTransferQueuePreviewHost.Opacity = 0;
            NavTransferQueueBtn.Classes.Remove("dragOver");
            MiniTransferQueueBtn.Classes.Remove("dragOver");
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(delayMs);
            Dispatcher.UIThread.Post(() =>
            {
                if (gen != _queuePreviewHideGen) return;
                _isConfirmingQueueDrop = false;
                _activeQueuePreviewFilename = null;
                TransferQueuePreviewHost.Height = 0;
                TransferQueuePreviewHost.Opacity = 0;
                MiniTransferQueuePreviewHost.Height = 0;
                MiniTransferQueuePreviewHost.Opacity = 0;
                NavTransferQueueBtn.Classes.Remove("dragOver");
                MiniTransferQueueBtn.Classes.Remove("dragOver");
            });
        });
    }

    private int GetValidQueuedBookCount()
    {
        var libStems = new HashSet<string>(_books.Select(b => PocketLibraryService.SafeStem(b.Filename)), StringComparer.OrdinalIgnoreCase);
        return _catalog.TransferQueueStems.Count(s => libStems.Contains(s));
    }

    private sealed record SidebarStackEntry(
        string TargetId,
        string BadgeText,
        string ShortName,
        string FullTitle,
        int Count,
        bool IsDewey,
        bool IsUncataloged,
        string? CustomId
    );

    private List<SidebarStackEntry> BuildNonfictionDeweyStackEntries()
    {
        var entries = new List<SidebarStackEntry>();
        int uncatalogedCount = 0;
        var countsByClass = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (PiccoBookEntry bk in _books)
        {
            if (_library.IsBookFiction(_catalog, bk.Filename)) continue;
            string cls = _library.GetBookDeweyClass(_catalog, bk.Filename);
            if (string.IsNullOrEmpty(cls)) uncatalogedCount++;
            else countsByClass[cls] = countsByClass.TryGetValue(cls, out int prev) ? prev + 1 : 1;
        }

        foreach (DeweyClassInfo cls in DeweyDecimalCatalog.Classes)
        {
            if (!countsByClass.TryGetValue(cls.Code, out int count) || count <= 0) continue;
            entries.Add(new SidebarStackEntry(
                TargetId: $"{DeweyCollectionPrefix}{cls.Code}",
                BadgeText: cls.Code,
                ShortName: cls.ShortName,
                FullTitle: $"{cls.Code} · {cls.FullName}",
                Count: count,
                IsDewey: true,
                IsUncataloged: false,
                CustomId: null
            ));
        }

        if (uncatalogedCount > 0)
        {
            entries.Add(new SidebarStackEntry(
                TargetId: UncatalogedCollectionId,
                BadgeText: "---",
                ShortName: "Uncataloged",
                FullTitle: "Uncataloged Nonfiction",
                Count: uncatalogedCount,
                IsDewey: false,
                IsUncataloged: true,
                CustomId: null
            ));
        }

        return entries;
    }

    private void RenderSidebarCollections()
    {
        int qCount = GetValidQueuedBookCount();
        if (TransferQueueCountHost is not null) TransferQueueCountHost.IsVisible = qCount > 0;
        if (TransferQueueCountBadge is not null) TransferQueueCountBadge.Text = qCount.ToString();
        if (MiniTransferQueueDot is not null) MiniTransferQueueDot.IsVisible = qCount > 0;

        if (CollectionsSidebarPanel is null || MiniCollectionsPanel is null) return;
        CollectionsSidebarPanel.Children.Clear();
        MiniCollectionsPanel.Children.Clear();
        _sidebarDropTargets.Clear();

        var libStems = new HashSet<string>(_books.Select(b => PocketLibraryService.SafeStem(b.Filename)), StringComparer.OrdinalIgnoreCase);

        // Permanent primary subtabs under Stacks: Fiction & Nonfiction, followed by any custom stacks.
        var entries = new List<(string TargetId, string Label, string Tooltip, string GlyphData, bool IsPrimary, bool IsActive)>
        {
            (
                FictionCollectionId,
                "Fiction",
                "Fiction",
                "M21 5c-1.11-.35-2.33-.5-3.5-.5-1.95 0-4.05.4-5.5 1.5-1.45-1.1-3.55-1.5-5.5-1.5S2.45 4.9 1 6v14.65c0 .25.25.5.5.5.1 0 .15-.05.25-.05C3.1 20.45 5.05 20 6.5 20c1.95 0 4.05.4 5.5 1.5 1.35-.85 3.8-1.5 5.5-1.5 1.65 0 3.35.3 4.75 1.05.1.05.15.05.25.05.25 0 .5-.25.5-.5V6c-.6-.45-1.25-.75-2-1zm0 13.5c-1.1-.35-2.3-.5-3.5-.5-1.7 0-4.15.65-5.5 1.5V8c1.35-.85 3.8-1.5 5.5-1.5 1.2 0 2.4.15 3.5.5v11.5z",
                true,
                _currentView == "collection" && string.Equals(_activeCollectionId, FictionCollectionId, StringComparison.Ordinal)
            ),
            (
                NonfictionCollectionId,
                "Nonfiction",
                "Nonfiction · Dewey Stacks",
                "M4 10h3v7H4zm6.5 0h3v7h-3zM2 19h20v3H2zm15-9h3v7h-3zM12 1L2 6v2h20V6z",
                true,
                _currentView == "collection" && (
                    string.Equals(_activeCollectionId, NonfictionCollectionId, StringComparison.Ordinal) ||
                    string.Equals(_activeCollectionId, UncatalogedCollectionId, StringComparison.Ordinal) ||
                    (_activeCollectionId?.StartsWith(DeweyCollectionPrefix, StringComparison.Ordinal) ?? false))
            )
        };

        foreach (BookCollection col in _catalog.Collections)
        {
            _ = col.BookStems.Count(s => libStems.Contains(s));
            entries.Add((
                col.Id,
                col.Name,
                col.Name,
                "M10 4H4c-1.1 0-1.99.9-1.99 2L2 18c0 1.1.9 2 2 2h16c1.1 0 2-.9 2-2V8c0-1.1-.9-2-2-2h-8l-2-2z",
                false,
                _currentView == "collection" && string.Equals(_activeCollectionId, col.Id, StringComparison.OrdinalIgnoreCase)
            ));
        }

        if (StacksSubNavHost is not null) StacksSubNavHost.IsVisible = true;
        MiniCollectionsPanel.IsVisible = true;

        bool canCollapse = entries.Count >= 3;
        int visibleCount = (canCollapse && !_stacksSidebarExpanded) ? 2 : entries.Count;

        for (int i = 0; i < visibleCount; i++)
        {
            var entry = entries[i];

            var leading = new PathIcon
            {
                Width = 13,
                Height = 13,
                Data = Geometry.Parse(entry.GlyphData),
                Foreground = entry.IsActive ? ResBrush("AccentBrush", "#10B981") : ResBrush("TextMutedBrush", "#A1A1AA"),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };

            var rowGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                Children =
                {
                    leading,
                    new TextBlock
                    {
                        Text = entry.Label,
                        FontSize = 12,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                        [Grid.ColumnProperty] = 1
                    }
                }
            };

            var btn = new Button
            {
                Classes = { "sidebarColBtn" },
                Margin = new Thickness(2, 1, 6, 1),
                Padding = new Thickness(7, 4),
                MinHeight = 28,
                Content = rowGrid
            };
            if (entry.IsActive) btn.Classes.Add("active");
            ToolTip.SetTip(btn, entry.Tooltip);
            string capturedId = entry.TargetId;
            btn.Click += (_, _) => OpenCollectionView(capturedId);
            CollectionsSidebarPanel.Children.Add(btn);
            _sidebarDropTargets.Add((btn, capturedId, entry.Label));

            var miniBtn = new Button
            {
                Classes = { "sidebarMiniColBtn" },
                Content = new PathIcon
                {
                    Width = 15,
                    Height = 15,
                    Data = Geometry.Parse(entry.GlyphData),
                    Foreground = entry.IsActive ? ResBrush("AccentBrush", "#10B981") : ResBrush("TextMutedBrush", "#A1A1AA"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            if (entry.IsActive) miniBtn.Classes.Add("active");
            ToolTip.SetTip(miniBtn, entry.Tooltip);
            miniBtn.Click += (_, _) => OpenCollectionView(capturedId);
            MiniCollectionsPanel.Children.Add(miniBtn);
            _sidebarDropTargets.Add((miniBtn, capturedId, entry.Label));
        }

        if (canCollapse)
        {
            int hiddenCount = entries.Count - 2;
            var toggleRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new PathIcon
                    {
                        Width = 10,
                        Height = 10,
                        Foreground = ResBrush("TextMutedBrush", "#A1A1AA"),
                        Data = Geometry.Parse(_stacksSidebarExpanded
                            ? "M7.41 15.41L12 10.83l4.59 4.58L18 14l-6-6-6 6z"
                            : "M7.41 8.59L12 13.17l4.59-4.58L18 10l-6 6-6-6z")
                    },
                    new TextBlock
                    {
                        Text = _stacksSidebarExpanded ? "Show less" : $"Show more ({hiddenCount})",
                        FontSize = 11,
                        Foreground = ResBrush("TextMutedBrush", "#A1A1AA"),
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            };
            var toggleBtn = new Button
            {
                Classes = { "sidebarColBtn" },
                Margin = new Thickness(2, 1, 6, 1),
                Padding = new Thickness(6, 3),
                MinHeight = 25,
                Content = toggleRow
            };
            toggleBtn.Click += (_, _) =>
            {
                _stacksSidebarExpanded = !_stacksSidebarExpanded;
                RenderSidebarCollections();
            };
            CollectionsSidebarPanel.Children.Add(toggleBtn);

            var miniToggleBtn = new Button
            {
                Classes = { "sidebarMiniColBtn" },
                Content = new PathIcon
                {
                    Width = 13,
                    Height = 13,
                    Foreground = ResBrush("TextMutedBrush", "#A1A1AA"),
                    Data = Geometry.Parse(_stacksSidebarExpanded
                        ? "M7.41 15.41L12 10.83l4.59 4.58L18 14l-6-6-6 6z"
                        : "M7.41 8.59L12 13.17l4.59-4.58L18 10l-6 6-6-6z"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            ToolTip.SetTip(miniToggleBtn, _stacksSidebarExpanded ? "Show fewer stacks" : $"Show {hiddenCount} more stack{(hiddenCount == 1 ? "" : "s")}");
            miniToggleBtn.Click += (_, _) =>
            {
                _stacksSidebarExpanded = !_stacksSidebarExpanded;
                RenderSidebarCollections();
            };
            MiniCollectionsPanel.Children.Add(miniToggleBtn);
        }
    }

    private void OnOpenTransferQueueClicked(object? sender, RoutedEventArgs e)
        => OpenCollectionView(QueueCollectionId);

    private void OpenCollectionView(string collectionId)
    {
        _resetCollectionScroll = !string.Equals(_activeCollectionId, collectionId, StringComparison.OrdinalIgnoreCase);
        _activeCollectionId = collectionId;
        SwitchView("collection");
    }

    private void RenderCollectionView()
    {
        if (CollectionBooksGrid is null || CollectionEmptyHost is null) return;

        bool resetScroll = _resetCollectionScroll;
        _resetCollectionScroll = false;

        bool isQueue = string.Equals(_activeCollectionId, QueueCollectionId, StringComparison.Ordinal);
        bool isFiction = string.Equals(_activeCollectionId, FictionCollectionId, StringComparison.Ordinal);
        bool isNonfiction = string.Equals(_activeCollectionId, NonfictionCollectionId, StringComparison.Ordinal);
        bool isUncataloged = string.Equals(_activeCollectionId, UncatalogedCollectionId, StringComparison.Ordinal);
        bool isDewey = !isUncataloged && (_activeCollectionId?.StartsWith(DeweyCollectionPrefix, StringComparison.Ordinal) ?? false);
        string deweyClassCode = isDewey ? _activeCollectionId![DeweyCollectionPrefix.Length..] : "";
        DeweyClassInfo? deweyClass = isDewey ? DeweyDecimalCatalog.FindClass(deweyClassCode) : null;

        BookCollection? col = (!isQueue && !isFiction && !isNonfiction && !isUncataloged && !isDewey)
            ? _catalog.Collections.FirstOrDefault(c => string.Equals(c.Id, _activeCollectionId, StringComparison.OrdinalIgnoreCase))
            : null;

        if (!isQueue && !isFiction && !isNonfiction && !isUncataloged && !isDewey && col is null)
        {
            SwitchView("library-home");
            return;
        }
        if (isDewey && deweyClass is null)
        {
            SwitchView("library-home");
            return;
        }

        string q = (SearchBox?.Text ?? "").Trim();

        List<PiccoBookEntry> books;
        int uncatNonfictionCount = 0;
        if (isQueue)
        {
            var targetStems = new HashSet<string>(_catalog.TransferQueueStems, StringComparer.OrdinalIgnoreCase);
            books = _books.Where(b => targetStems.Contains(PocketLibraryService.SafeStem(b.Filename))).ToList();
        }
        else if (isFiction)
        {
            books = _books.Where(b => _library.IsBookFiction(_catalog, b.Filename)).ToList();
        }
        else if (isNonfiction)
        {
            books = _books.Where(b => !_library.IsBookFiction(_catalog, b.Filename)).ToList();
            uncatNonfictionCount = books.Count(b => string.IsNullOrEmpty(_library.GetBookDeweyClass(_catalog, b.Filename)));
        }
        else if (isUncataloged)
        {
            books = _books.Where(b => !_library.IsBookFiction(_catalog, b.Filename) && string.IsNullOrEmpty(_library.GetBookDeweyClass(_catalog, b.Filename))).ToList();
        }
        else if (isDewey)
        {
            books = _books.Where(b => !_library.IsBookFiction(_catalog, b.Filename) && string.Equals(_library.GetBookDeweyClass(_catalog, b.Filename), deweyClass!.Code, StringComparison.Ordinal)).ToList();
        }
        else
        {
            var targetStems = new HashSet<string>(col!.BookStems, StringComparer.OrdinalIgnoreCase);
            books = _books.Where(b => targetStems.Contains(PocketLibraryService.SafeStem(b.Filename))).ToList();
        }

        bool isCustom = col is not null;
        ColAutoClassifyBtn.IsVisible = isUncataloged || (isNonfiction && uncatNonfictionCount > 0);
        ColRenameBtn.IsVisible = isCustom;
        ColDeleteBtn.IsVisible = isCustom;
        ColClearQueueBtn.IsVisible = isQueue;
        ColSyncNowBtn.IsVisible = isQueue;
        ColSyncNowBtn.IsEnabled = IsDeviceConnected && !_isTransferring;

        if (!string.IsNullOrEmpty(q))
        {
            books = books.Where(b =>
                b.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                b.Author.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                b.Filename.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        books = (isDewey || isNonfiction)
            ? books.OrderBy(b => _library.GetBookMeta(_catalog, b.Filename).DeweyCode, StringComparer.Ordinal)
                   .ThenBy(b => b.Title, StringComparer.OrdinalIgnoreCase).ToList()
            : books.OrderBy(b => b.Title, StringComparer.OrdinalIgnoreCase).ToList();

        if (isQueue)
        {
            CollectionTitleText.Text = "Transfer Queue";
            CollectionSubtitleText.Text = books.Count == 0
                ? "Drag books here to earmark for your next Picco sync"
                : $"{books.Count} book{(books.Count == 1 ? "" : "s")} earmarked for next sync · auto-clears after sync";
        }
        else if (isFiction)
        {
            CollectionTitleText.Text = "Fiction";
            CollectionSubtitleText.Text = $"{books.Count} book{(books.Count == 1 ? "" : "s")}";
        }
        else if (isNonfiction)
        {
            CollectionTitleText.Text = "Nonfiction";
            CollectionSubtitleText.Text = $"{books.Count} book{(books.Count == 1 ? "" : "s")}";
        }
        else if (isUncataloged)
        {
            CollectionTitleText.Text = "Uncataloged";
            CollectionSubtitleText.Text = $"{books.Count} nonfiction book{(books.Count == 1 ? "" : "s")} without a Dewey Decimal call number";
        }
        else if (isDewey)
        {
            CollectionTitleText.Text = $"{deweyClass!.Code} · {deweyClass.ShortName}";
            CollectionSubtitleText.Text = $"{deweyClass.FullName} · {books.Count} book{(books.Count == 1 ? "" : "s")}";
        }
        else
        {
            CollectionTitleText.Text = col!.Name;
            CollectionSubtitleText.Text = $"{books.Count} book{(books.Count == 1 ? "" : "s")}";
        }

        if (isNonfiction && string.IsNullOrEmpty(q))
        {
            var deweyEntries = BuildNonfictionDeweyStackEntries();
            CollectionBooksGrid.Header = deweyEntries.Count > 0 ? BuildDeweyStacksHeader(deweyEntries) : null;
        }
        else
        {
            CollectionBooksGrid.Header = null;
        }

        if (books.Count == 0)
        {
            CollectionBooksGrid.Clear();
            CollectionEmptyHost.Content = new Border
            {
                Width = 380,
                Background = ResBrush("BgCardBrush", "#18181B"),
                BorderBrush = ResBrush("BorderBrushToken", "#2A2F3E"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(24, 22),
                Child = new StackPanel
                {
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = !string.IsNullOrEmpty(q)
                                ? "No books match your search"
                                : isQueue
                                    ? "Transfer Queue is empty"
                                    : isFiction
                                        ? "No fiction books yet"
                                        : isNonfiction
                                            ? "No nonfiction books yet"
                                            : "No books in this stack",
                            FontSize = 15.5,
                            FontWeight = FontWeight.Bold,
                            Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA"),
                            HorizontalAlignment = HorizontalAlignment.Center
                        },
                        new TextBlock
                        {
                            Text = isQueue
                                ? "Drag any book cover onto Transfer Queue in the sidebar — or click Queue for Picco inside a book."
                                : isFiction
                                    ? "Drag any book cover onto Fiction in the sidebar — or set its Category inside a book."
                                    : isNonfiction
                                        ? "Drag any book cover onto Nonfiction in the sidebar — or set its Category inside a book."
                                        : isDewey
                                            ? "Set a book's Dewey Call # inside a book to shelve it here."
                                            : "Drag any book cover onto this stack in the sidebar — or toggle it inside a book.",
                            FontSize = 12,
                            Foreground = ResBrush("TextMutedBrush", "#A1A1AA"),
                            TextAlignment = TextAlignment.Center,
                            TextWrapping = TextWrapping.Wrap
                        }
                    }
                }
            };
            CollectionEmptyHost.IsVisible = true;
            return;
        }

        CollectionEmptyHost.IsVisible = false;
        CollectionEmptyHost.Content = null;

        CollectionBooksGrid.SetItems(
            books,
            book => BuildCollectionBookCard(book, isQueue, isCustom, isDewey || isNonfiction, col),
            resetScroll: resetScroll
        );
    }

    private Control BuildCollectionBookCard(PiccoBookEntry book, bool isQueue, bool isCustom, bool showDeweyBadge, BookCollection? col)
    {
        var card = BuildBookCard(book, forVirtualizedGrid: true);
        var panel = new Panel { Children = { card } };

        if (isQueue || isCustom)
        {
            var remBtn = new Button
            {
                Classes = { "dangerPillBtn" },
                Content = "✕",
                Width = 24,
                Height = 24,
                MinHeight = 24,
                MinWidth = 24,
                Padding = new Thickness(0),
                FontSize = 10.5,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 6, 6, 0)
            };
            ToolTip.SetTip(remBtn, isQueue ? "Remove from Transfer Queue" : $"Remove from {col!.Name}");
            string fn = book.Filename;
            remBtn.Click += (_, _) =>
            {
                if (isQueue) _library.SetBookQueued(_libraryRoot, _catalog, fn, false);
                else _library.RemoveBookFromCollection(_libraryRoot, _catalog, col!.Id, fn);
                RenderAllInMemoryViews();
            };
            panel.Children.Add(remBtn);
        }
        else if (showDeweyBadge)
        {
            string code = _library.GetBookMeta(_catalog, book.Filename).DeweyCode;
            if (!string.IsNullOrEmpty(code))
            {
                panel.Children.Add(new Border
                {
                    Background = Brush("#CC0B0D12"),
                    BorderBrush = ResBrush("AccentBrush", "#10B981"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(6, 2),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 7, 7, 0),
                    IsHitTestVisible = false,
                    Child = new TextBlock
                    {
                        Text = code,
                        FontFamily = new FontFamily("Consolas, monospace"),
                        FontSize = 9.5,
                        FontWeight = FontWeight.Bold,
                        Foreground = Brush("#FAFAFA")
                    }
                });
            }
        }

        return panel;
    }

    private (string Isbn, List<string>? Subjects) TryReadLocalEpubSignals(string filename)
    {
        try
        {
            if (!filename.EndsWith(".epub", StringComparison.OrdinalIgnoreCase)) return ("", null);
            string full = Path.Combine(_libraryRoot, "books", filename);
            if (!File.Exists(full)) return ("", null);
            EpubMetaResult em = PiccoFormatsService.ReadEpubMeta(full);
            return (em.Isbn, em.Subjects);
        }
        catch
        {
            return ("", null);
        }
    }

    private async void OnAutoClassifyUncatalogedClicked(object? sender, RoutedEventArgs e)
        => await AutoClassifyUncatalogedAsync(ColAutoClassifyBtn);

    private async Task AutoClassifyUncatalogedAsync(Button? triggerBtn)
    {
        var uncataloged = _books
            .Where(b => string.IsNullOrEmpty(_library.GetBookDeweyClass(_catalog, b.Filename)))
            .ToList();
        if (uncataloged.Count == 0)
        {
            ShowToast("All books already have Dewey Decimal classes.");
            return;
        }
        string origLabel = triggerBtn?.Content?.ToString() ?? "Auto-Classify All";
        if (triggerBtn is not null)
        {
            triggerBtn.IsEnabled = false;
            triggerBtn.Content = "Classifying…";
        }
        int updated = 0;
        try
        {
            foreach (PiccoBookEntry bk in uncataloged)
            {
                if (_appCts.IsCancellationRequested) break;
                try
                {
                    var (isbn, subjects) = TryReadLocalEpubSignals(bk.Filename);
                    BookMetaSuggestion? sug = await PiccoFormatsService.SuggestBookMetadataAsync(
                        bk.Title, bk.Author, _appCts.Token, isbn: isbn, localSubjects: subjects);
                    if (sug is null) continue;
                    BookMetaRecord cur = _library.GetBookMeta(_catalog, bk.Filename);
                    string nextCat = !string.IsNullOrEmpty(cur.Category) ? cur.Category : sug.Category;
                    var mergedGenres = (cur.Genres ?? new List<string>()).Concat(sug.Genres).ToList();
                    string nextDewey = !string.IsNullOrEmpty(sug.DeweyCode) ? sug.DeweyCode : cur.DeweyCode;
                    if (!string.IsNullOrEmpty(nextDewey) || nextCat != cur.Category)
                    {
                        _library.SetBookMeta(_libraryRoot, _catalog, bk.Filename, nextCat, mergedGenres, nextDewey);
                        updated++;
                    }
                }
                catch { }
            }
            RefreshGenreFilterCombo();
            RenderAllInMemoryViews();
            ShowToast(updated > 0 ? $"Classified {updated} book{(updated == 1 ? "" : "s")} into Dewey stacks" : "Could not match Dewey classes online — assign manually in Book Detail");
        }
        finally
        {
            if (triggerBtn is not null)
            {
                triggerBtn.IsEnabled = true;
                triggerBtn.Content = origLabel;
            }
        }
    }

    private void OnOpenNewCollectionModalClicked(object? sender, RoutedEventArgs e)
    {
        _promptRenameCollectionId = null;
        CollectionPromptTitleText.Text = "New Stack";
        CollectionPromptSaveBtn.Content = "Create";
        CollectionNameInputBox.Text = "";
        CollectionPromptOverlay.IsVisible = true;
        Dispatcher.UIThread.Post(() => CollectionNameInputBox.Focus(), DispatcherPriority.Background);
    }

    private void OnRenameActiveCollectionClicked(object? sender, RoutedEventArgs e)
    {
        BookCollection? col = _catalog.Collections.FirstOrDefault(c => string.Equals(c.Id, _activeCollectionId, StringComparison.OrdinalIgnoreCase));
        if (col is null) return;
        _promptRenameCollectionId = col.Id;
        CollectionPromptTitleText.Text = "Rename Stack";
        CollectionPromptSaveBtn.Content = "Save";
        CollectionNameInputBox.Text = col.Name;
        CollectionPromptOverlay.IsVisible = true;
        Dispatcher.UIThread.Post(() => CollectionNameInputBox.Focus(), DispatcherPriority.Background);
    }

    private void OnCloseCollectionPromptClicked(object? sender, RoutedEventArgs e) => CollectionPromptOverlay.IsVisible = false;
    private void OnCloseCollectionPromptBackdrop(object? sender, PointerPressedEventArgs e) => CollectionPromptOverlay.IsVisible = false;

    private void OnCollectionNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnSaveCollectionPromptClicked(sender, e);
        else if (e.Key == Key.Escape) CollectionPromptOverlay.IsVisible = false;
    }

    private void OnSaveCollectionPromptClicked(object? sender, RoutedEventArgs e)
    {
        string name = (CollectionNameInputBox.Text ?? "").Trim();
        if (string.IsNullOrEmpty(name))
        {
            ShowToast("Please enter a stack name.");
            return;
        }
        CollectionPromptOverlay.IsVisible = false;
        if (_promptRenameCollectionId is null)
        {
            BookCollection created = _library.CreateCollection(_libraryRoot, _catalog, name);
            ShowToast($"Created stack \"{created.Name}\"");
            RenderAllInMemoryViews();
            if (_activeBook is not null) PopulateBookDetail(_activeBook);
        }
        else
        {
            _library.RenameCollection(_libraryRoot, _catalog, _promptRenameCollectionId, name);
            ShowToast($"Renamed stack to \"{name}\"");
            RenderAllInMemoryViews();
            if (_activeBook is not null) PopulateBookDetail(_activeBook);
        }
    }

    private void OnDeleteActiveCollectionClicked(object? sender, RoutedEventArgs e)
    {
        BookCollection? col = _catalog.Collections.FirstOrDefault(c => string.Equals(c.Id, _activeCollectionId, StringComparison.OrdinalIgnoreCase));
        if (col is null) return;
        string name = col.Name;
        _library.DeleteCollection(_libraryRoot, _catalog, col.Id);
        _activeCollectionId = null;
        ShowToast($"Deleted stack \"{name}\"");
        SwitchView("library-home");
        RenderAllInMemoryViews();
    }

    private void OnClearTransferQueueClicked(object? sender, RoutedEventArgs e)
    {
        if (_catalog.TransferQueueStems.Count == 0) return;
        _library.ClearQueuedStems(_libraryRoot, _catalog, _catalog.TransferQueueStems.ToList());
        ShowToast("Cleared Transfer Queue");
        RenderAllInMemoryViews();
    }

    // --- Book Detail Hero Workspace (Local Library) ---
    private void OpenBookDetail(PiccoBookEntry book)
    {
        _returnView = _currentView == "device" ? "device" : "library";
        _returnLibraryTab = _currentLibraryTab == "home" ? "home" : "books";
        _returnDeviceTab = _currentDeviceTab == "home" ? "home" : "books";
        _activeBook = book;
        MetaSavedText.Text = "";

        PopulateBookDetail(book);
        SwitchView("detail");
    }

    private bool IsBookOnDeviceOrCached(string filename)
    {
        if (IsDeviceConnected)
            return FindSyncItem(SyncItemKind.Book, filename) is { Status: SyncItemStatus.OnBoth or SyncItemStatus.Modified };
        return _library.IsBookKnownOnDevice(_catalog, filename);
    }

    private void PopulateBookDetail(PiccoBookEntry book)
    {
        bool canEditMeta = book.Format is "EPUB" or "OPUB";
        DetailMonogramText.Text = MakeMonogram(book.Title);

        _bookCoverPngs.TryGetValue(book.Filename, out byte[]? covPng);
        Bitmap? av = PngBytesToBitmap(covPng);
        if (av is not null)
        {
            DetailCoverImage.Source = av;
            DetailCoverImage.IsVisible = true;
            DetailCoverFallback.IsVisible = false;
        }
        else
        {
            DetailCoverImage.IsVisible = false;
            DetailCoverFallback.IsVisible = true;
        }

        // Smart Device Cache + Mutually Exclusive Queue vs Remove actions
        bool isOnDevice = IsBookOnDeviceOrCached(book.Filename);
        bool isModifiedOnDevice = IsDeviceConnected && FindSyncItem(SyncItemKind.Book, book.Filename)?.Status == SyncItemStatus.Modified;

        if (isOnDevice)
        {
            DetailQueueToggleBtn.IsVisible = false;
            DetailRemoveDeviceBtn.IsVisible = true;

            if (IsDeviceConnected)
            {
                KvCacheText.Text = isModifiedOnDevice ? "On your BOOX Picco · Update ready" : "On your BOOX Picco";
                DetailRemoveDeviceBtn.Content = "Remove from Device";
                DetailRemoveDeviceBtn.Classes.Set("active", false);
                ToolTip.SetTip(DetailRemoveDeviceBtn, "Remove from BOOX Picco (reading progress is backed up)");
                DetailSyncActionBtn.Content = "Update on Device";
                DetailSyncActionBtn.IsVisible = isModifiedOnDevice;
            }
            else
            {
                bool pendingRem = _library.IsBookPendingRemoval(_catalog, book.Filename);
                KvCacheText.Text = pendingRem ? "On your BOOX Picco · Marked to remove on sync" : "On your BOOX Picco (cached)";
                DetailRemoveDeviceBtn.Content = pendingRem ? "Remove on Next Sync ✓" : "Remove from Device";
                DetailRemoveDeviceBtn.Classes.Set("active", pendingRem);
                ToolTip.SetTip(DetailRemoveDeviceBtn, "Picco is offline — marks this book to be removed on your next sync");
                DetailSyncActionBtn.IsVisible = false;
            }
        }
        else
        {
            DetailRemoveDeviceBtn.IsVisible = false;
            DetailSyncActionBtn.IsVisible = false;

            bool isQueued = _library.IsBookQueued(_catalog, book.Filename);
            KvCacheText.Text = isQueued ? "Queued for next Picco sync" : "Not on your BOOX Picco";
            DetailQueueToggleBtn.IsVisible = true;
            DetailQueueToggleBtn.Content = isQueued ? "Queued ✓" : "Queue for Picco";
            DetailQueueToggleBtn.Classes.Set("active", isQueued);
        }

        // Local catalog metadata (Dewey Decimal + Genres + Custom Stacks)
        BookMetaRecord meta = _library.GetBookMeta(_catalog, book.Filename);
        SyncDetailDeweyControls(meta.DeweyCode);
        if (MetaGenresBox is not null)
            MetaGenresBox.Text = string.Join(", ", meta.Genres ?? new List<string>());

        if (TopbarBookTitleText is not null)
            TopbarBookTitleText.Text = book.Title;
        MetaTitleBox.Text = book.Title;
        MetaAuthorBox.Text = book.Author;
        MetaTitleBox.IsEnabled = canEditMeta;
        MetaAuthorBox.IsEnabled = canEditMeta;
        SaveMetaBtn.IsEnabled = canEditMeta;

        KvFormatText.Text = book.Format;
        KvSizeText.Text = FmtBytes(book.SizeBytes);
        KvProgressText.Text = $"{book.ProgressPercent:0.0}%";
        if (DetailMarkFinishedBtn is not null)
            DetailMarkFinishedBtn.IsVisible = book.ProgressPercent < 98.0;
        if (DetailResetProgressBtn is not null)
            DetailResetProgressBtn.IsVisible = book.ProgressPercent > 0.05;
        SyncDetailCoverHeight();
        Dispatcher.UIThread.Post(SyncDetailCoverHeight, DispatcherPriority.Render);
    }

    private async void OnDetailMarkFinishedClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeBook is null) return;
        PiccoBookEntry book = _activeBook;
        await Task.Run(() =>
        {
            _library.SetBookProgressLocal(_libraryRoot, book.Filename, book.Title, book.Author, 100.0, finished: true);
            if (IsDeviceConnected && !string.IsNullOrWhiteSpace(_activeRoot))
                _device.SetBookProgressOnDevice(_activeRoot, book.Filename, book.Title, book.Author, 100.0, finished: true);
        }, _appCts.Token);

        ShowToast($"Marked \"{book.Title}\" as finished (100%)");
        if (IsDeviceConnected) await RefreshDeviceOnlyAsync();
        await RefreshLocalLibraryAsync();
    }

    private async void OnDetailResetProgressClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeBook is null) return;
        PiccoBookEntry book = _activeBook;
        await Task.Run(() =>
        {
            _library.SetBookProgressLocal(_libraryRoot, book.Filename, book.Title, book.Author, 0.0, finished: false);
            if (IsDeviceConnected && !string.IsNullOrWhiteSpace(_activeRoot))
                _device.SetBookProgressOnDevice(_activeRoot, book.Filename, book.Title, book.Author, 0.0, finished: false);
        }, _appCts.Token);

        ShowToast($"Reset reading progress for \"{book.Title}\" to 0%");
        if (IsDeviceConnected) await RefreshDeviceOnlyAsync();
        await RefreshLocalLibraryAsync();
    }

    private static List<string> ParseGenresInput(string? raw)
        => (raw ?? "")
            .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

    private void SaveDetailGenresFromBox()
    {
        if (_activeBook is null || MetaGenresBox is null) return;
        BookMetaRecord cur = _library.GetBookMeta(_catalog, _activeBook.Filename);
        _library.SetBookMeta(_libraryRoot, _catalog, _activeBook.Filename, cur.Category, ParseGenresInput(MetaGenresBox.Text));
        RefreshGenreFilterCombo();
        RenderBookCards();
    }

    private void OnMetaGenresLostFocus(object? sender, RoutedEventArgs e) => SaveDetailGenresFromBox();

    private void OnMetaGenresKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SaveDetailGenresFromBox();
            ShowToast("Saved genres/topics");
        }
    }

    private void PopulateDetailDeweyCombo()
    {
        if (DetailDeweyClassCombo is null) return;
        _suppressDeweyClassEvent = true;
        try
        {
            DetailDeweyClassCombo.Items.Clear();
            DetailDeweyClassCombo.Items.Add(new ComboBoxItem { Content = "(Uncataloged)", Tag = "" });
            foreach (DeweyClassInfo cls in DeweyDecimalCatalog.Classes)
            {
                DetailDeweyClassCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"{cls.Code} – {cls.ShortName}",
                    Tag = cls.Code
                });
            }
            DetailDeweyClassCombo.SelectedIndex = 0;
        }
        finally
        {
            _suppressDeweyClassEvent = false;
        }
    }

    private void SyncDetailDeweyControls(string? deweyCode)
    {
        string norm = DeweyDecimalCatalog.NormalizeDeweyCode(deweyCode);
        string clsCode = DeweyDecimalCatalog.GetClassCode(norm);
        if (DetailDeweyCodeBox is not null)
            DetailDeweyCodeBox.Text = norm;
        if (DetailDeweyClassCombo is not null)
        {
            _suppressDeweyClassEvent = true;
            try
            {
                int idx = 0;
                for (int i = 0; i < DetailDeweyClassCombo.Items.Count; i++)
                {
                    if (DetailDeweyClassCombo.Items[i] is ComboBoxItem cbi &&
                        string.Equals(cbi.Tag?.ToString(), clsCode, StringComparison.Ordinal))
                    {
                        idx = i;
                        break;
                    }
                }
                DetailDeweyClassCombo.SelectedIndex = idx;
            }
            finally
            {
                _suppressDeweyClassEvent = false;
            }
        }
    }

    private void OnDetailDeweyClassChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressDeweyClassEvent || _activeBook is null || DetailDeweyClassCombo is null) return;
        string pickedCls = ComboTag(DetailDeweyClassCombo, "");
        string curCode = _library.GetBookMeta(_catalog, _activeBook.Filename).DeweyCode;
        string curCls = DeweyDecimalCatalog.GetClassCode(curCode);
        string nextCode = string.IsNullOrEmpty(pickedCls)
            ? ""
            : (curCls == pickedCls && !string.IsNullOrEmpty(curCode) ? curCode : pickedCls);
        _library.SetBookDewey(_libraryRoot, _catalog, _activeBook.Filename, nextCode);
        SyncDetailDeweyControls(nextCode);
        RenderSidebarCollections();
    }

    private void SaveDetailDeweyCodeFromBox()
    {
        if (_activeBook is null || DetailDeweyCodeBox is null) return;
        string norm = DeweyDecimalCatalog.NormalizeDeweyCode(DetailDeweyCodeBox.Text);
        _library.SetBookDewey(_libraryRoot, _catalog, _activeBook.Filename, norm);
        SyncDetailDeweyControls(norm);
        RenderSidebarCollections();
    }

    private void OnDetailDeweyCodeLostFocus(object? sender, RoutedEventArgs e) => SaveDetailDeweyCodeFromBox();

    private void OnDetailDeweyCodeKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SaveDetailDeweyCodeFromBox();
            ShowToast("Saved Dewey call number");
        }
    }

    private void OnDetailQueueToggleClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeBook is null) return;
        if (IsBookOnDeviceOrCached(_activeBook.Filename))
        {
            ShowToast($"\"{_activeBook.Title}\" is already on your BOOX Picco");
            PopulateBookDetail(_activeBook);
            return;
        }
        bool nowQueued = !_library.IsBookQueued(_catalog, _activeBook.Filename);
        _library.SetBookQueued(_libraryRoot, _catalog, _activeBook.Filename, nowQueued);
        PopulateBookDetail(_activeBook);
        RenderAllInMemoryViews();
        ShowToast(nowQueued ? $"Queued \"{_activeBook.Title}\" for Picco sync" : $"Removed \"{_activeBook.Title}\" from Transfer Queue");
    }

    private void SyncDetailCoverHeight()
    {
        if (DetailMetaCard is null || DetailCoverHost is null) return;
        double h = Math.Round(DetailMetaCard.Bounds.Height);
        if (h < 180) return;
        double btnH = (DetailEditCoverBtn?.Bounds.Height > 0 ? DetailEditCoverBtn.Bounds.Height : 32.0) + 10.0;
        double covH = Math.Max(180, Math.Round(h - btnH));
        if (Math.Abs(DetailCoverHost.Height - covH) > 0.5)
        {
            DetailCoverHost.Height = covH;
            DetailCoverHost.Width = Math.Round(covH * (2.0 / 3.0));
        }
    }

    private void OnDetailMetaCardSizeChanged(object? sender, SizeChangedEventArgs e)
        => SyncDetailCoverHeight();

    private async void OnDetailSyncActionClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeBook is null || !EnsureConnected()) return;
        DeviceSyncItem? sync = FindSyncItem(SyncItemKind.Book, _activeBook.Filename);
        TransferAction act = sync?.Status == SyncItemStatus.Modified ? TransferAction.UpdateOnDevice : TransferAction.Push;
        await RunSingleTransferAsync(new TransferOperation(SyncItemKind.Book, _activeBook.Filename, act));
    }

    private async void OnDetailRemoveFromDeviceClicked(object? sender, RoutedEventArgs e)
    {
        if (_activeBook is null) return;
        if (!IsDeviceConnected)
        {
            bool nextPending = !_library.IsBookPendingRemoval(_catalog, _activeBook.Filename);
            _library.SetBookPendingRemoval(_libraryRoot, _catalog, _activeBook.Filename, nextPending);
            PopulateBookDetail(_activeBook);
            ShowToast(nextPending
                ? $"Marked \"{_activeBook.Title}\" to remove on next Picco sync"
                : $"Unmarked \"{_activeBook.Title}\" for removal");
            return;
        }
        await RunSingleTransferAsync(new TransferOperation(SyncItemKind.Book, _activeBook.Filename, TransferAction.RemoveFromDevice));
    }

    private void OnBackToLibraryClicked(object? sender, RoutedEventArgs e)
    {
        _isNavigatingBack = true;
        try
        {
            while (_navHistory.Count > 0)
            {
                NavState target = _navHistory.Pop();
                if (target.View == "detail")
                {
                    PiccoBookEntry? book = _books.FirstOrDefault(b =>
                        string.Equals(b.Filename, target.BookFilename, StringComparison.OrdinalIgnoreCase));
                    if (book is null) continue;
                    _activeBook = book;
                    PopulateBookDetail(book);
                    SwitchView("detail");
                    return;
                }
                if (target.View == "artdetail")
                {
                    PiccoWallpaperEntry? wp = _wallpapers.FirstOrDefault(w =>
                        string.Equals(w.Filename, target.WallpaperFilename, StringComparison.OrdinalIgnoreCase));
                    if (wp is null) continue;
                    _activeWallpaper = wp;
                    PopulateArtDetail(wp);
                    SwitchView("artdetail");
                    return;
                }
                if (target.View == "collection" && !string.IsNullOrEmpty(target.CollectionId))
                {
                    if (target.CollectionId == QueueCollectionId ||
                        target.CollectionId.StartsWith(DeweyCollectionPrefix, StringComparison.Ordinal) ||
                        _catalog.Collections.Any(c => string.Equals(c.Id, target.CollectionId, StringComparison.OrdinalIgnoreCase)))
                    {
                        _activeCollectionId = target.CollectionId;
                        SwitchView("collection");
                        return;
                    }
                    continue;
                }
                if (target.View == "library")
                {
                    SwitchView(target.LibraryTab == "books" ? "books" : target.LibraryTab == "sleep" ? "sleep" : "library-home");
                    return;
                }
                if (target.View == "device")
                {
                    SwitchView(target.DeviceTab == "books" ? "device-books" : target.DeviceTab == "images" ? "device-images" : "device-home");
                    return;
                }
                SwitchView(target.View);
                return;
            }

            if (_currentView == "artdetail")
            {
                SwitchView("sleep");
            }
            else if (_currentView == "finished")
            {
                SwitchView("device");
            }
            else if (_currentView == "detail")
            {
                if (_returnView == "device")
                    SwitchView(_returnDeviceTab == "books" ? "device-books" : _returnDeviceTab == "images" ? "device-images" : "device-home");
                else
                    SwitchView(_returnLibraryTab == "books" ? "books" : _returnLibraryTab == "sleep" ? "sleep" : "library-home");
            }
        }
        finally
        {
            _isNavigatingBack = false;
            UpdateBackButtonState();
        }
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
            : $"Saved {outName} to Images (502,864 B)");
        await RefreshLocalLibraryAsync();

        if (pushAndActivate && IsDeviceConnected)
        {
            await RunSingleTransferAsync(new TransferOperation(SyncItemKind.Wallpaper, outName, TransferAction.Push));
            if (IsDeviceConnected)
            {
                await RefreshDeviceOnlyAsync();
                ShowToast($"Copied {outName} to Picco (/images/) — select it under Settings → Screensaver");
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
            if (_currentLibraryTab == "home") LibHomeDropOverlay.IsVisible = true;
            else LibDropOverlay.IsVisible = true;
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
            if (_currentLibraryTab == "home") LibHomeDropOverlay.IsVisible = true;
            else LibDropOverlay.IsVisible = true;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
            LibHomeDropOverlay.IsVisible = false;
            LibDropOverlay.IsVisible = false;
        }
        e.Handled = true;
    }

    private void OnLibraryBooksDragLeave(object? sender, DragEventArgs e)
    {
        LibHomeDropOverlay.IsVisible = false;
        LibDropOverlay.IsVisible = false;
    }

    private async void OnLibraryBooksDrop(object? sender, DragEventArgs e)
    {
        LibHomeDropOverlay.IsVisible = false;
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
        var importedSignals = new Dictionary<string, (string Isbn, List<string>? Subjects)>(StringComparer.OrdinalIgnoreCase);
        int failed = 0;

        foreach (string local in paths)
        {
            if (_appCts.IsCancellationRequested) break;
            string ext = Path.GetExtension(local).ToLowerInvariant();
            string leaf = Path.GetFileName(local);
            (string Isbn, List<string>? Subjects) epubSig = ("", null);
            if (ext == ".epub")
            {
                try
                {
                    EpubMetaResult em = PiccoFormatsService.ReadEpubMeta(local);
                    epubSig = (em.Isbn, em.Subjects);
                }
                catch { }
            }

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
                    if (!string.IsNullOrEmpty(epubSig.Isbn) || epubSig.Subjects is { Count: > 0 })
                        importedSignals[outName] = epubSig;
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
                    if (!string.IsNullOrEmpty(epubSig.Isbn) || epubSig.Subjects is { Count: > 0 })
                        importedSignals[leaf] = epubSig;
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

        // Best-effort background metadata auto-suggest (ISBN + embedded subjects + multi-source online lookup)
        var importedSnapshot = imported
            .Select(fn => _books.FirstOrDefault(b => string.Equals(b.Filename, fn, StringComparison.OrdinalIgnoreCase)))
            .Where(b => b is not null)
            .Select(b => b!)
            .ToList();
        _ = Task.Run(async () =>
        {
            bool anyUpdated = false;
            foreach (PiccoBookEntry bk in importedSnapshot)
            {
                if (_appCts.IsCancellationRequested) break;
                BookMetaRecord existing = _library.GetBookMeta(_catalog, bk.Filename);
                if (!string.IsNullOrEmpty(existing.Category) && existing.Genres is { Count: > 0 } && !string.IsNullOrEmpty(existing.DeweyCode)) continue;
                try
                {
                    importedSignals.TryGetValue(bk.Filename, out var sig);
                    BookMetaSuggestion? sug = await PiccoFormatsService.SuggestBookMetadataAsync(
                        bk.Title, bk.Author, _appCts.Token, isbn: sig.Isbn, localSubjects: sig.Subjects);
                    if (sug is null) continue;
                    string nextCat = !string.IsNullOrEmpty(existing.Category) ? existing.Category : sug.Category;
                    var mergedGenres = (existing.Genres ?? new List<string>()).Concat(sug.Genres).ToList();
                    string nextDewey = !string.IsNullOrEmpty(existing.DeweyCode) ? existing.DeweyCode : sug.DeweyCode;
                    Dispatcher.UIThread.Post(() =>
                    {
                        _library.SetBookMeta(_libraryRoot, _catalog, bk.Filename, nextCat, mergedGenres, nextDewey);
                        RefreshGenreFilterCombo();
                        RenderBookCards();
                        RenderSidebarCollections();
                        if (_activeBook is not null && string.Equals(_activeBook.Filename, bk.Filename, StringComparison.OrdinalIgnoreCase))
                            PopulateBookDetail(_activeBook);
                    });
                    anyUpdated = true;
                }
                catch { }
            }
            if (anyUpdated)
                Dispatcher.UIThread.Post(() => RenderSidebarCollections());
        });

        if (alsoPush && IsDeviceConnected)
        {
            var ops = imported.Select(fn => new TransferOperation(SyncItemKind.Book, fn, TransferAction.Push)).ToList();
            await RunTransfersAsync(ops, clearQueueOnFinish: false);
        }
    }

    // --- Library Art Collection (.opg) ---
    private void RenderWallpapers()
    {
        if (WallpapersGrid is null) return;
        string q = (SearchBox?.Text ?? "").Trim();

        if (_wallpapers.Count == 0 && string.IsNullOrEmpty(q))
        {
            WallpapersGrid.Clear();
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) };
            var openStudioBtn = new Button { Classes = { "primaryPillBtn" }, Content = "Open Art Studio" };
            openStudioBtn.Click += OnOpenArtStudioSleepClicked;
            actions.Children.Add(openStudioBtn);

            LibImagesEmptyHost.Content = new Border
            {
                Width = 380,
                Background = ResBrush("BgCardBrush", "#18181B"),
                BorderBrush = ResBrush("BorderBrushToken", "#2A2F3E"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(24, 22),
                Child = new StackPanel
                {
                    Spacing = 10,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = "No images yet", FontSize = 16, FontWeight = FontWeight.Bold, Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA"), HorizontalAlignment = HorizontalAlignment.Center },
                        new TextBlock
                        {
                            Text = "Create 480×800 sleep images in Art Studio.",
                            FontSize = 12,
                            Foreground = ResBrush("TextMutedBrush", "#A1A1AA"),
                            TextAlignment = TextAlignment.Center,
                            TextWrapping = TextWrapping.Wrap
                        },
                        actions
                    }
                }
            };
            LibImagesEmptyHost.IsVisible = true;
            return;
        }

        IEnumerable<PiccoWallpaperEntry> filtered = _wallpapers;
        if (!string.IsNullOrEmpty(q))
            filtered = filtered.Where(w => w.Filename.Contains(q, StringComparison.OrdinalIgnoreCase));

        var list = filtered.ToList();
        if (list.Count == 0)
        {
            WallpapersGrid.Clear();
            LibImagesEmptyHost.Content = new TextBlock
            {
                Text = "No images match your search.",
                FontSize = 12.5,
                Foreground = ResBrush("TextMutedBrush", "#A1A1AA"),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            LibImagesEmptyHost.IsVisible = true;
            return;
        }

        LibImagesEmptyHost.IsVisible = false;
        LibImagesEmptyHost.Content = null;

        WallpapersGrid.SetItems(list, w => BuildArtCard(w, forVirtualizedGrid: true));
    }

    private Control BuildArtCard(PiccoWallpaperEntry w, bool forVirtualizedGrid = false)
    {
        DeviceSyncItem? sync = IsDeviceConnected ? FindSyncItem(SyncItemKind.Wallpaper, w.Filename) : null;
        bool isActive = (sync?.IsActiveSleep ?? false) || (sync?.IsActiveReaderSleep ?? false);

        var artHost = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 260,
            Background = ResBrush("PanelInnerBrush", "#0D1018"),
            ClipToBounds = true
        };

        Bitmap? av = GetCachedWallpaperBitmap(w.Filename);
        if (av is not null)
        {
            var img = new Image { Source = av, Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
            artHost.Children.Add(img);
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

        var clipBorder = new Border
        {
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Child = artHost
        };
        var frameOverlay = new Border
        {
            Classes = { "gameCoverSurface" },
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(10),
            IsHitTestVisible = false
        };
        if (isActive)
            frameOverlay.BorderBrush = ResBrush("AccentBrush", "#10B981");
        var surface = new Panel { Children = { clipBorder, frameOverlay } };

        var btn = new Button
        {
            Classes = { "gameCoverCardBtn" },
            Width = 156,
            Height = forVirtualizedGrid ? 260 : double.NaN,
            Margin = forVirtualizedGrid ? new Thickness(0) : new Thickness(0, 0, 14, 16),
            Content = surface
        };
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

    private void SyncArtDetailPreviewHeight()
    {
        if (ArtDetailMetaCard is null || ArtDetailPreviewHost is null) return;
        double h = Math.Round(ArtDetailMetaCard.Bounds.Height);
        if (h < 180) return;
        double btnH = (ArtDetailEditBtn?.Bounds.Height > 0 ? ArtDetailEditBtn.Bounds.Height : 32.0) + 10.0;
        double imgH = Math.Max(180, Math.Round(h - btnH));
        if (Math.Abs(ArtDetailPreviewHost.Height - imgH) > 0.5)
        {
            ArtDetailPreviewHost.Height = imgH;
            ArtDetailPreviewHost.Width = Math.Round(imgH * (3.0 / 5.0));
        }
    }

    private void OnArtDetailMetaCardSizeChanged(object? sender, SizeChangedEventArgs e)
        => SyncArtDetailPreviewHeight();

    private void PopulateArtDetail(PiccoWallpaperEntry wp)
    {
        string displayName = Path.GetFileNameWithoutExtension(wp.Filename);
        if (TopbarArtTitleText is not null) TopbarArtTitleText.Text = displayName;
        ArtDetailNameBox.Text = displayName;

        _wallpaperPngs.TryGetValue(wp.Filename, out byte[]? png);
        Bitmap? av = PngBytesToBitmap(png);
        if (av is not null)
        {
            ArtDetailPreviewImage.Source = av;
            ArtDetailPreviewImage.IsVisible = true;
            ArtDetailPreviewFallback.IsVisible = false;
        }
        else
        {
            ArtDetailPreviewImage.IsVisible = false;
            ArtDetailPreviewFallback.IsVisible = true;
        }

        DeviceSyncItem? sync = IsDeviceConnected ? FindSyncItem(SyncItemKind.Wallpaper, wp.Filename) : null;
        bool isMenu = sync?.IsActiveSleep ?? false;
        bool isBook = sync?.IsActiveReaderSleep ?? false;
        bool isPowerOff = sync?.IsActivePowerOff ?? false;
        bool hasMaster = _library.HasArtSidecar(_libraryRoot, "sleep", wp.Filename);

        ArtKvSizeText.Text = FmtBytes(wp.SizeBytes);
        ArtKvMasterText.Text = hasMaster ? "Preserved ✓" : "Decoded .opg";

        var activeRoles = new List<string>();
        if (isMenu && isBook) activeRoles.Add("Menu + Book Sleep");
        else
        {
            if (isMenu) activeRoles.Add("Menu Sleep");
            if (isBook) activeRoles.Add("Book Sleep");
        }
        if (isPowerOff) activeRoles.Add("Power-Off");

        bool isOnDevice = IsDeviceConnected && sync is { Status: SyncItemStatus.OnBoth or SyncItemStatus.Modified };
        ArtKvSyncText.Text = !IsDeviceConnected
            ? "Connect Picco to check status"
            : activeRoles.Count > 0
                ? $"On your BOOX Picco · {string.Join(", ", activeRoles)}"
                : sync?.Status switch
                {
                    SyncItemStatus.OnBoth => "On your BOOX Picco",
                    SyncItemStatus.Modified => "Update ready for your BOOX Picco",
                    _ => "Not on your BOOX Picco"
                };

        if (ArtDetailSendDeviceBtn is not null)
            ArtDetailSendDeviceBtn.IsVisible = IsDeviceConnected && !isOnDevice;
        if (ArtDetailRemovePiccoBtn is not null)
            ArtDetailRemovePiccoBtn.IsVisible = isOnDevice;
        if (ArtDetailUpdateDeviceBtn is not null)
            ArtDetailUpdateDeviceBtn.IsVisible = IsDeviceConnected && sync?.Status == SyncItemStatus.Modified;

        SyncArtDetailPreviewHeight();
        Dispatcher.UIThread.Post(SyncArtDetailPreviewHeight, DispatcherPriority.Render);
    }

    private void OnArtDetailNameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnArtDetailRenameClicked(sender, new RoutedEventArgs());
        }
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

    // --- Fonts Rollout & Auto-Sync (Settings -> Fonts) ---
    private bool IsBundledFontEnabled(BundledFontInfo bf)
        => !_appSettings.DisabledBundledFonts.Any(id =>
            string.Equals(id, bf.Id, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(id, bf.Filename, StringComparison.OrdinalIgnoreCase));

    private int GetEnabledFontCount()
        => BundledFontsService.All.Count(IsBundledFontEnabled) + _customFonts.Count;

    private List<TransferOperation> ComputeAutoFontSyncOps()
    {
        var ops = new List<TransferOperation>();
        if (!_appSettings.AutoSyncFonts || !IsDeviceConnected || _devicePayload is null)
            return ops;

        var bundledByFile = BundledFontsService.All.ToDictionary(f => f.Filename, StringComparer.OrdinalIgnoreCase);
        var customFiles = new HashSet<string>(_customFonts.Select(f => f.Filename), StringComparer.OrdinalIgnoreCase);

        foreach (DeviceSyncItem item in _syncRoster)
        {
            if (item.Kind != SyncItemKind.Font) continue;
            bool isCustom = customFiles.Contains(item.Filename);
            bool isBundled = bundledByFile.TryGetValue(item.Filename, out BundledFontInfo? bf);
            if (!isCustom && !isBundled) continue; // Never auto-sync or auto-delete unknown device-only fonts

            bool enabled = isCustom || (bf is not null && IsBundledFontEnabled(bf));
            if (!enabled) continue;

            if (item.Status == SyncItemStatus.LibraryOnly)
                ops.Add(new TransferOperation(SyncItemKind.Font, item.Filename, TransferAction.Push, item.IsBundledFont));
            else if (item.Status == SyncItemStatus.Modified)
                ops.Add(new TransferOperation(SyncItemKind.Font, item.Filename, TransferAction.UpdateOnDevice, item.IsBundledFont));
        }

        return ops;
    }

    private void OnToggleAllBundledFontsClicked(object? sender, RoutedEventArgs e)
    {
        bool anyDisabled = BundledFontsService.All.Any(bf => !IsBundledFontEnabled(bf));
        if (anyDisabled)
        {
            _appSettings.DisabledBundledFonts.Clear();
        }
        else
        {
            _appSettings.DisabledBundledFonts = BundledFontsService.All.Select(bf => bf.Id).ToList();
        }
        try { PiccoAppSettings.Save(_appSettings); } catch { }
        RenderFonts();
        UpdateTransferBar();
    }

    private void RenderFonts()
    {
        if (LibraryFontsPanel is null || BundledFontsPanel is null || WinFontsWrapPanel is null) return;

        var devFontNames = new HashSet<string>(
            (_devicePayload?.DeviceFonts ?? Enumerable.Empty<PiccoFontEntry>()).Select(f => f.Filename),
            StringComparer.OrdinalIgnoreCase
        );

        var autoOps = ComputeAutoFontSyncOps();
        var pendingNames = new HashSet<string>(autoOps.Select(o => o.Filename), StringComparer.OrdinalIgnoreCase);
        int enabledCount = GetEnabledFontCount();

        if (SettingsFontsSyncBadge is not null)
        {
            if (!_appSettings.AutoSyncFonts)
                SettingsFontsSyncBadge.Text = "Auto-sync off";
            else if (IsDeviceConnected)
                SettingsFontsSyncBadge.Text = autoOps.Count == 0
                    ? $"Auto-sync on · {enabledCount}/{enabledCount} on Picco"
                    : $"Auto-sync on · {autoOps.Count} pending sync";
            else
                SettingsFontsSyncBadge.Text = $"Auto-sync on · {enabledCount} enabled";
        }

        if (ToggleAllBundledFontsBtn is not null)
        {
            bool anyDisabled = BundledFontsService.All.Any(bf => !IsBundledFontEnabled(bf));
            ToggleAllBundledFontsBtn.Content = anyDisabled ? "Enable All" : "Disable All";
        }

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
                bool willSync = _appSettings.AutoSyncFonts && (!IsDeviceConnected || pendingNames.Contains(f.Filename));
                string statusText = onPicco && !pendingNames.Contains(f.Filename)
                    ? "On Picco ✓"
                    : (willSync ? "Will Sync" : "Local Only");
                (string sBg, string sBorder, string sFg) = (onPicco && !pendingNames.Contains(f.Filename))
                    ? ("#0B291E", "#10B981", "#6EE7B7")
                    : (willSync ? ("#111D35", "#3B82F6", "#93C5FD") : ("#27272A", "#52525B", "#A1A1AA"));

                var statusBadge = new Border
                {
                    Background = Brush(sBg),
                    BorderBrush = Brush(sBorder),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(7, 2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = statusText, FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = Brush(sFg) }
                };

                var del = new Button { Classes = { "dangerPillBtn" }, Content = "Delete", MinHeight = 24, Padding = new Thickness(9, 2), FontSize = 11 };
                string delFn = f.Filename;
                del.Click += async (_, _) =>
                {
                    await Task.Run(() => _device.DeleteFont(_libraryRoot, delFn), _appCts.Token);
                    ShowToast($"Removed {delFn} from Library");
                    await RefreshLocalLibraryAsync();
                };

                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                actions.Children.Add(statusBadge);
                actions.Children.Add(del);

                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                var lbl = new TextBlock { Text = $"{f.Filename} ({FmtBytes(f.SizeBytes)})", FontSize = 12, Foreground = ResBrush("TextPrimaryBrush", "#E2E8F0"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetColumn(lbl, 0);
                Grid.SetColumn(actions, 1);
                row.Children.Add(lbl);
                row.Children.Add(actions);
                LibraryFontsPanel.Children.Add(new Border { Background = ResBrush("PanelInnerBrush", "#0F1118"), BorderBrush = ResBrush("PanelRowBorderBrush", "#1C202B"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6), Child = row });
            }
        }

        BundledFontsPanel.Children.Clear();
        foreach (BundledFontInfo bf in BundledFontsService.All)
        {
            bool enabled = IsBundledFontEnabled(bf);
            bool isOnPicco = IsDeviceConnected && devFontNames.Contains(bf.Filename);
            bool willSync = enabled && _appSettings.AutoSyncFonts && (!IsDeviceConnected || pendingNames.Contains(bf.Filename));

            var toggle = new CheckBox
            {
                IsChecked = enabled,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0)
            };
            BundledFontInfo capturedFont = bf;
            toggle.IsCheckedChanged += (_, _) =>
            {
                bool isOn = toggle.IsChecked ?? false;
                _appSettings.DisabledBundledFonts.RemoveAll(id =>
                    string.Equals(id, capturedFont.Id, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(id, capturedFont.Filename, StringComparison.OrdinalIgnoreCase));
                if (!isOn)
                    _appSettings.DisabledBundledFonts.Add(capturedFont.Id);
                try { PiccoAppSettings.Save(_appSettings); } catch { }
                RenderFonts();
                UpdateTransferBar();
            };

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
                    toggle,
                    new TextBlock { Text = bf.DisplayName, FontSize = 13, FontWeight = FontWeight.Bold, Foreground = enabled ? ResBrush("TextPrimaryBrush", "#FAFAFA") : ResBrush("TextMutedBrush", "#71717A"), VerticalAlignment = VerticalAlignment.Center },
                    categoryBadge
                }
            };

            string pillText = !enabled
                ? "Disabled"
                : (isOnPicco && !pendingNames.Contains(bf.Filename)
                    ? "On Picco ✓"
                    : (willSync ? "Will Sync" : "Enabled"));
            (string pBg, string pBorder, string pFg) = !enabled
                ? ("#27272A", "#52525B", "#A1A1AA")
                : (isOnPicco && !pendingNames.Contains(bf.Filename)
                    ? ("#0B291E", "#10B981", "#6EE7B7")
                    : ("#111D35", "#3B82F6", "#93C5FD"));

            var statusPill = new Border
            {
                Background = Brush(pBg),
                BorderBrush = Brush(pBorder),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 3),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = pillText, FontSize = 10.5, FontWeight = FontWeight.SemiBold, Foreground = Brush(pFg) }
            };

            var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            Grid.SetColumn(titleStack, 0);
            Grid.SetColumn(statusPill, 1);
            topRow.Children.Add(titleStack);
            topRow.Children.Add(statusPill);

            var specimen = new TextBlock
            {
                Text = "The quick brown fox jumps over the lazy dog — 0123456789",
                FontSize = 15,
                FontFamily = new FontFamily(BundledFontsService.GetAvaloniaFontUri(bf)),
                Foreground = enabled ? ResBrush("TextPrimaryBrush", "#FAFAFA") : ResBrush("TextMutedBrush", "#71717A"),
                Opacity = enabled ? 1.0 : 0.6,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(28, 3, 0, 2)
            };

            long sizeBytes = BundledFontsService.GetFontSizeBytes(bf);
            var metaLine = new TextBlock
            {
                Text = $"{bf.Description} · {bf.Filename} ({FmtBytes(sizeBytes)}) · {bf.License}",
                FontSize = 11,
                Foreground = ResBrush("TextMutedBrush", "#94A3B8"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(28, 0, 0, 0)
            };

            BundledFontsPanel.Children.Add(new Border
            {
                Background = ResBrush("PanelInnerBrush", "#121216"),
                BorderBrush = (isOnPicco && enabled) ? ResBrush("AccentBrush", "#71717A") : ResBrush("PanelRowBorderBrush", "#1C202B"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 9),
                Child = new StackPanel { Spacing = 2, Children = { topRow, specimen, metaLine } }
            });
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
                ShowToast($"Added {wfName} to Library — will auto-sync on next Device Sync");
                await RefreshLocalLibraryAsync();
            };
            WinFontsWrapPanel.Children.Add(btn);
        }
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
        ShowToast($"Added {Path.GetFileName(local)} to Library — will auto-sync on next Device Sync");
        await RefreshLocalLibraryAsync();
    }

    // --- Device Hub: Unified Lite View (Stats -> Books Row -> Images Row) ---

    private Control BuildDeviceSyncCard(DeviceSyncItem item, double cardWidth, double artHeight, bool isImageCard)
    {
        var artHost = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = artHeight,
            Background = ResBrush("PanelInnerBrush", "#0D1018"),
            ClipToBounds = true
        };

        Bitmap? av = PngBytesToBitmap(item.PreviewPng);
        if (av is not null)
        {
            var img = new Image { Source = av, Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
            artHost.Children.Add(img);
        }
        else if (isImageCard)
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
                    new TextBlock { Text = item.Filename, FontSize = 11, Foreground = ResBrush("TextMutedBrush", "#94A3B8"), TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap }
                }
            });
        }
        else
        {
            bool isEpub = item.Subtitle.StartsWith("EPUB", StringComparison.OrdinalIgnoreCase);
            bool isTxt = item.Subtitle.StartsWith("TXT", StringComparison.OrdinalIgnoreCase);
            Color accent = isEpub ? Color.Parse("#10B981") : isTxt ? Color.Parse("#F59E0B") : Color.Parse("#3B82F6");
            Color badgeFg = isEpub ? Color.Parse("#6EE7B7") : isTxt ? Color.Parse("#FCD34D") : Color.Parse("#93C5FD");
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
                Width = 46, Height = 46, CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(Color.FromArgb(40, accent.R, accent.G, accent.B)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(115, accent.R, accent.G, accent.B)),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new TextBlock
                {
                    Text = MakeMonogram(item.DisplayName), FontSize = 15, FontWeight = FontWeight.ExtraBold,
                    Foreground = new SolidColorBrush(badgeFg),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            };
            var placeholderStack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(12, 24, 12, 12),
                Spacing = 7,
                Children =
                {
                    monoBadge,
                    new Border
                    {
                        Width = 34, Height = 1,
                        Background = new SolidColorBrush(Color.FromArgb(95, accent.R, accent.G, accent.B)),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 1)
                    },
                    new TextBlock
                    {
                        Text = item.DisplayName,
                        FontSize = 13,
                        FontWeight = FontWeight.Bold,
                        Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA"),
                        TextAlignment = TextAlignment.Center,
                        TextWrapping = TextWrapping.Wrap,
                        MaxLines = 4,
                        LineHeight = 17,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                }
            };
            if (!string.IsNullOrWhiteSpace(item.Author) && !string.Equals(item.Author, "Unknown", StringComparison.OrdinalIgnoreCase))
            {
                placeholderStack.Children.Add(new TextBlock
                {
                    Text = item.Author,
                    FontSize = 11,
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

        // Clean covers for On Both; subtle badge only when Device Only or Modified
        if (item.Status == SyncItemStatus.DeviceOnly)
        {
            artHost.Children.Add(new Border
            {
                Background = Brush("#291F0B"),
                BorderBrush = Brush("#F59E0B"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(7, 7, 0, 0),
                Child = new TextBlock { Text = "Not in Library", FontSize = 9.5, FontWeight = FontWeight.Bold, Foreground = Brush("#FCD34D") }
            });
        }
        else if (item.Status == SyncItemStatus.Modified)
        {
            artHost.Children.Add(new Border
            {
                Background = Brush("#2B1810"),
                BorderBrush = Brush("#EA580C"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(7, 7, 0, 0),
                Child = new TextBlock { Text = "Update Ready", FontSize = 9.5, FontWeight = FontWeight.Bold, Foreground = Brush("#FDBA74") }
            });
        }

        if (item.IsActiveSleep || item.IsActiveReaderSleep || item.IsActivePowerOff)
        {
            bool both = item.IsActiveSleep && item.IsActiveReaderSleep;
            string badgeText = both
                ? "MENU + BOOK"
                : item.IsActiveSleep
                    ? "MENU SLEEP"
                    : item.IsActiveReaderSleep
                        ? "BOOK SLEEP"
                        : "POWER OFF";
            (string bBg, string bBorder, string bFg) = item.IsActiveSleep
                ? ("#0B291E", "#10B981", "#6EE7B7")
                : item.IsActiveReaderSleep
                    ? ("#111D35", "#3B82F6", "#93C5FD")
                    : ("#21192E", "#8B5CF6", "#C4B5FD");

            artHost.Children.Add(new Border
            {
                Background = Brush(bBg),
                BorderBrush = Brush(bBorder),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 2),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(7, 0, 0, 7),
                Child = new TextBlock { Text = badgeText, FontSize = 9, FontWeight = FontWeight.Bold, Foreground = Brush(bFg) }
            });
        }

        var coverBtn = new Button
        {
            Classes = { "gameCoverCardBtn" },
            Margin = new Thickness(0),
            CornerRadius = new CornerRadius(9, 9, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new Border
            {
                CornerRadius = new CornerRadius(9, 9, 0, 0),
                ClipToBounds = true,
                Child = artHost
            }
        };
        coverBtn.Click += (_, _) =>
        {
            if (!isImageCard)
            {
                PiccoBookEntry? libMatch = _books.FirstOrDefault(b => string.Equals(b.Filename, item.Filename, StringComparison.OrdinalIgnoreCase));
                if (libMatch is not null)
                    OpenBookDetail(libMatch);
            }
            else
            {
                PiccoWallpaperEntry? wpMatch = _wallpapers.FirstOrDefault(w => string.Equals(w.Filename, item.Filename, StringComparison.OrdinalIgnoreCase));
                if (wpMatch is not null)
                    OpenArtDetail(wpMatch);
            }
        };

        string sizeText = FmtBytes(item.DeviceSizeBytes > 0 ? item.DeviceSizeBytes : item.LibrarySizeBytes);
        string subLine = !isImageCard && item.ProgressPercent > 0
            ? $"{sizeText} · {item.ProgressPercent:0.#}%"
            : sizeText;

        Button MakeRemoveBtn(double? width = null, string label = "Remove from Picco")
        {
            var b = new Button
            {
                Classes = { width.HasValue ? "dangerPillBtn" : "secondaryPillBtn" },
                Content = label,
                MinHeight = 25,
                Height = 25,
                MinWidth = 0,
                Padding = new Thickness(7, 1),
                FontSize = 10.5
            };
            if (width.HasValue) b.Width = width.Value;
            else b.HorizontalAlignment = HorizontalAlignment.Stretch;
            ToolTip.SetTip(b, "Remove from Picco (reading progress is backed up)");
            string fn = item.Filename;
            SyncItemKind kind = item.Kind;
            b.Click += async (_, _) => await RunSingleTransferAsync(new TransferOperation(kind, fn, TransferAction.RemoveFromDevice));
            return b;
        }

        Control actionRow;
        if (item.Status == SyncItemStatus.DeviceOnly && !isImageCard)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,5,28") };
            var pullBtn = new Button
            {
                Classes = { "primaryPillBtn" },
                Content = "Save to Library",
                MinHeight = 25,
                Height = 25,
                MinWidth = 0,
                Padding = new Thickness(7, 1),
                FontSize = 10.5,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            string fn = item.Filename;
            pullBtn.Click += async (_, _) => await RunSingleTransferAsync(new TransferOperation(SyncItemKind.Book, fn, TransferAction.Pull));
            var remBtn = MakeRemoveBtn(width: 28, label: "✕");
            Grid.SetColumn(pullBtn, 0);
            Grid.SetColumn(remBtn, 2);
            g.Children.Add(pullBtn);
            g.Children.Add(remBtn);
            actionRow = g;
        }
        else
        {
            actionRow = MakeRemoveBtn();
        }

        var footer = new StackPanel
        {
            Margin = new Thickness(8, 7, 8, 8),
            Spacing = 5,
            Children =
            {
                new StackPanel
                {
                    Spacing = 1,
                    Children =
                    {
                        new TextBlock { Text = item.DisplayName, FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA"), TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = subLine, FontSize = 10.5, Foreground = ResBrush("TextMutedBrush", "#A1A1AA"), TextTrimming = TextTrimming.CharacterEllipsis }
                    }
                },
                actionRow
            }
        };

        var clipBorder = new Border
        {
            Background = ResBrush("BgCardBrush", "#18181B"),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Child = new StackPanel { Children = { coverBtn, footer } }
        };
        var frameOverlay = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = (item.IsActiveSleep || item.IsActiveReaderSleep) ? Brush("#10B981") : ResBrush("BorderBrushToken", "#2A2F3E"),
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(10),
            IsHitTestVisible = false
        };
        return new Panel
        {
            Width = cardWidth,
            Margin = new Thickness(0, 0, 14, 16),
            Children = { clipBorder, frameOverlay }
        };
    }

    private Control BuildDeviceBookCard(DeviceSyncItem item) => BuildDeviceSyncCard(item, cardWidth: 170, artHeight: 255, isImageCard: false);
    private Control BuildDeviceImageCard(DeviceSyncItem item) => BuildDeviceSyncCard(item, cardWidth: 156, artHeight: 260, isImageCard: true);

    private void UpdateTransferBar()
    {
        if (TransferBarBorder is null) return;
        bool connected = IsDeviceConnected;
        TransferBarBorder.IsVisible = connected;
        if (!connected) return;

        if (_deviceTotalBytes > 0)
        {
            long used = Math.Max(0, _deviceTotalBytes - _deviceFreeBytes);
            double pct = Math.Clamp((used / (double)_deviceTotalBytes) * 100.0, 0, 100);
            if (DevStorageProgressBar is not null) DevStorageProgressBar.Value = pct;
            DevStorageBarText.Text = $"{FmtBytes(_deviceFreeBytes)} free of {FmtBytes(_deviceTotalBytes)}";
        }
        else
        {
            DevStorageBarText.Text = "Storage: —";
            if (DevStorageProgressBar is not null) DevStorageProgressBar.Value = 0;
        }

        bool enabled = !_isTransferring;
        int queuedCount = GetQueuedNewBooksToSend().Count;
        int updateCount = GetModifiedBooksToUpdate().Count;
        int pendingImageCount = GetPendingImagesToSync().Count;
        int pendingFontCount = ComputeAutoFontSyncOps().Count;
        bool hasPendingSettings = _deviceSettingsCache.Pending is not null;
        int totalBadgeOps = queuedCount + updateCount + (hasPendingSettings ? 1 : 0);

        var extraParts = new List<string>();
        if (pendingImageCount > 0) extraParts.Add($"{pendingImageCount} image{(pendingImageCount == 1 ? "" : "s")}");
        if (pendingFontCount > 0) extraParts.Add($"{pendingFontCount} font{(pendingFontCount == 1 ? "" : "s")}");
        if (hasPendingSettings) extraParts.Add("queued settings");
        string mediaSuffix = extraParts.Count > 0 ? $" (+ {string.Join(", ", extraParts)})" : "";

        string tip = (queuedCount, updateCount) switch
        {
            ( > 0, > 0) => $"Sync {queuedCount} queued book{(queuedCount == 1 ? "" : "s")} and update {updateCount} book{(updateCount == 1 ? "" : "s")} on your BOOX Picco{mediaSuffix}.",
            ( > 0, 0) => $"Sync {queuedCount} queued book{(queuedCount == 1 ? "" : "s")}{mediaSuffix} to your BOOX Picco.",
            (0, > 0) => $"Update {updateCount} book{(updateCount == 1 ? "" : "s")} on your BOOX Picco{mediaSuffix}.",
            _ => extraParts.Count > 0
                ? $"Sync {string.Join(", ", extraParts)} to your BOOX Picco, or choose books to remove."
                : "Everything is up to date — open to remove books from your BOOX Picco."
        };

        ApplyTransferBtn.IsEnabled = enabled;
        ApplyTransferBtn.Content = totalBadgeOps > 0 ? $"Sync Device ({totalBadgeOps})" : "Sync Device";
        ToolTip.SetTip(ApplyTransferBtn, tip);
        if (TopbarSyncDeviceBtn is not null)
        {
            TopbarSyncDeviceBtn.IsEnabled = enabled;
            TopbarSyncDeviceBtn.Content = totalBadgeOps > 0 ? $"Sync Device ({totalBadgeOps})" : "Sync Device";
            ToolTip.SetTip(TopbarSyncDeviceBtn, tip);
        }
        if (ColSyncNowBtn is not null)
            ColSyncNowBtn.IsEnabled = connected && enabled;
    }

    private List<DeviceSyncItem> GetQueuedNewBooksToSend()
    {
        var queuedStems = new HashSet<string>(_catalog.TransferQueueStems, StringComparer.OrdinalIgnoreCase);
        return _syncRoster
            .Where(i => i.Kind == SyncItemKind.Book &&
                        queuedStems.Contains(PocketLibraryService.SafeStem(i.Filename)) &&
                        i.Status == SyncItemStatus.LibraryOnly)
            .ToList();
    }

    private List<DeviceSyncItem> GetModifiedBooksToUpdate()
    {
        return _syncRoster
            .Where(i => i.Kind == SyncItemKind.Book && i.Status == SyncItemStatus.Modified)
            .ToList();
    }

    private List<DeviceSyncItem> GetPendingImagesToSync()
    {
        return _syncRoster
            .Where(i => i.Kind == SyncItemKind.Wallpaper && i.Status is SyncItemStatus.LibraryOnly or SyncItemStatus.Modified)
            .ToList();
    }

    private void UpdateSyncRemoveDropdownUi()
    {
        SyncRemoveListContainer.IsVisible = _syncRemoveDropdownOpen;
        int selectedCount = _syncRemoveChecks.Count(x => x.Box.IsChecked == true);
        SyncRemoveDropdownLabel.Text = selectedCount > 0 ? $"Remove books ({selectedCount} selected)" : "Remove books";
        SyncRemoveChevron.Data = Geometry.Parse(_syncRemoveDropdownOpen ? "M6 9L12 15L18 9" : "M9 6L15 12L9 18");
    }

    private void OnToggleSyncRemoveDropdownClicked(object? sender, RoutedEventArgs e)
    {
        _syncRemoveDropdownOpen = !_syncRemoveDropdownOpen;
        UpdateSyncRemoveDropdownUi();
    }

    private async void OnSyncDeviceClicked(object? sender, RoutedEventArgs e)
    {
        if (!EnsureConnected() || _isTransferring) return;

        var queuedNew = GetQueuedNewBooksToSend();
        var modifiedUpdates = GetModifiedBooksToUpdate();
        var existingDeviceBooks = _syncRoster
            .Where(i => i.Kind == SyncItemKind.Book && i.Status != SyncItemStatus.LibraryOnly)
            .OrderByDescending(i => i.ProgressPercent)
            .ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (existingDeviceBooks.Count == 0)
        {
            await ExecuteSelectiveSyncAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            return;
        }

        SyncModalSummaryPanel.Children.Clear();

        var pendingImages = GetPendingImagesToSync();
        var pendingFontOps = ComputeAutoFontSyncOps();

        Grid MakeSummaryBullet(string text, string? tooltip = null)
        {
            var titleTb = new TextBlock
            {
                Text = text,
                FontSize = 12,
                Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                [Grid.ColumnProperty] = 1
            };
            ToolTip.SetTip(titleTb, tooltip ?? text);

            return new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                Margin = new Thickness(4, 0, 0, 0),
                Children =
                {
                    new TextBlock
                    {
                        Text = "•",
                        FontSize = 12,
                        Foreground = ResBrush("TextMutedBrush", "#A1A1AA"),
                        Margin = new Thickness(0, 0, 7, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    titleTb
                }
            };
        }

        void AddSummaryGroup(string heading, List<DeviceSyncItem> items)
        {
            var group = new StackPanel { Spacing = 4 };
            group.Children.Add(new TextBlock
            {
                Text = heading,
                FontSize = 12.5,
                FontWeight = FontWeight.Bold,
                Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA")
            });
            foreach (DeviceSyncItem book in items)
                group.Children.Add(MakeSummaryBullet(book.DisplayName));
            SyncModalSummaryPanel.Children.Add(group);
        }

        bool hasPendingSettings = _deviceSettingsCache.Pending is not null;
        var extraBullets = new List<string>();
        if (pendingImages.Count > 0 || pendingFontOps.Count > 0)
        {
            string? mediaBullet = (pendingImages.Count, pendingFontOps.Count) switch
            {
                ( > 0, > 0) => $"{pendingImages.Count} image{(pendingImages.Count == 1 ? "" : "s")} & {pendingFontOps.Count} font{(pendingFontOps.Count == 1 ? "" : "s")}",
                ( > 0, 0) => $"{pendingImages.Count} image{(pendingImages.Count == 1 ? "" : "s")}",
                (0, > 0) => $"{pendingFontOps.Count} font{(pendingFontOps.Count == 1 ? "" : "s")}",
                _ => null
            };
            if (mediaBullet is not null) extraBullets.Add(mediaBullet);
        }
        if (hasPendingSettings)
            extraBullets.Add("Reader & device settings");

        if (queuedNew.Count > 0)
            AddSummaryGroup($"Sending {queuedNew.Count} book{(queuedNew.Count == 1 ? "" : "s")}", queuedNew);
        if (modifiedUpdates.Count > 0)
            AddSummaryGroup($"Updating {modifiedUpdates.Count} book{(modifiedUpdates.Count == 1 ? "" : "s")}", modifiedUpdates);
        if (extraBullets.Count > 0)
        {
            if (queuedNew.Count == 0 && modifiedUpdates.Count == 0)
            {
                var mediaGroup = new StackPanel { Spacing = 4 };
                mediaGroup.Children.Add(new TextBlock
                {
                    Text = "Syncing",
                    FontSize = 12.5,
                    FontWeight = FontWeight.Bold,
                    Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA")
                });
                foreach (string b in extraBullets)
                    mediaGroup.Children.Add(MakeSummaryBullet(b));
                SyncModalSummaryPanel.Children.Add(mediaGroup);
            }
            else
            {
                foreach (string b in extraBullets)
                    SyncModalSummaryPanel.Children.Add(MakeSummaryBullet(b));
            }
        }
        else if (queuedNew.Count == 0 && modifiedUpdates.Count == 0)
        {
            SyncModalSummaryPanel.Children.Add(new TextBlock
            {
                Text = "Everything is up to date",
                FontSize = 12.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA")
            });
        }

        _syncRemoveChecks.Clear();
        SyncExistingBooksListPanel.Children.Clear();
        foreach (DeviceSyncItem book in existingDeviceBooks)
        {
            bool is100 = book.ProgressPercent >= 99.95;
            bool isPendingRem = _library.IsBookPendingRemoval(_catalog, book.Filename);
            bool isDevOnly = book.Status == SyncItemStatus.DeviceOnly;

            var cb = new CheckBox
            {
                IsChecked = is100 || isPendingRem,
                VerticalAlignment = VerticalAlignment.Center
            };
            cb.IsCheckedChanged += (_, _) => UpdateSyncRemoveDropdownUi();
            _syncRemoveChecks.Add((book.Filename, cb, isDevOnly));

            string badgeText = is100
                ? "100% · Finished"
                : isPendingRem
                    ? $"{book.ProgressPercent:0.#}% · Marked to remove"
                    : $"{book.ProgressPercent:0.#}%";
            string subNote = isDevOnly ? $"{badgeText} · will copy to Library first" : badgeText;

            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                Children =
                {
                    cb,
                    new TextBlock
                    {
                        Text = book.DisplayName,
                        FontSize = 12,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA"),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(4, 0, 10, 0),
                        [Grid.ColumnProperty] = 1
                    },
                    new TextBlock
                    {
                        Text = subNote,
                        FontSize = 11,
                        FontWeight = is100 ? FontWeight.Bold : FontWeight.Normal,
                        Foreground = is100 ? Brush("#6EE7B7") : ResBrush("TextMutedBrush", "#A1A1AA"),
                        VerticalAlignment = VerticalAlignment.Center,
                        [Grid.ColumnProperty] = 2
                    }
                }
            };
            SyncExistingBooksListPanel.Children.Add(row);
        }

        _syncRemoveDropdownOpen = false;
        UpdateSyncRemoveDropdownUi();
        SyncConfirmOverlay.IsVisible = true;
    }

    private void OnCloseSyncModalClicked(object? sender, RoutedEventArgs e) => SyncConfirmOverlay.IsVisible = false;
    private void OnCloseSyncModalBackdrop(object? sender, PointerPressedEventArgs e) => SyncConfirmOverlay.IsVisible = false;

    private async void OnConfirmSelectiveSyncClicked(object? sender, RoutedEventArgs e)
    {
        SyncConfirmOverlay.IsVisible = false;
        var toRemove = _syncRemoveChecks
            .Where(x => x.Box.IsChecked == true)
            .Select(x => x.Filename)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        await ExecuteSelectiveSyncAsync(toRemove);
    }

    private async Task ExecuteSelectiveSyncAsync(HashSet<string> removeFilenames)
    {
        if (!EnsureConnected() || _isTransferring) return;

        var ops = new List<TransferOperation>();

        // 1. Checked Picco books to remove (copy device-only books to Library first so nothing is lost)
        foreach (string fn in removeFilenames)
        {
            DeviceSyncItem? item = FindSyncItem(SyncItemKind.Book, fn);
            if (item?.Status == SyncItemStatus.DeviceOnly)
                ops.Add(new TransferOperation(SyncItemKind.Book, fn, TransferAction.Pull));
            ops.Add(new TransferOperation(SyncItemKind.Book, fn, TransferAction.RemoveFromDevice));
        }

        // 2a. Push queued new books from Transfer Queue
        var queuedNew = GetQueuedNewBooksToSend();
        var pushedStems = new List<string>();
        foreach (DeviceSyncItem book in queuedNew)
        {
            if (removeFilenames.Contains(book.Filename)) continue;
            ops.Add(new TransferOperation(SyncItemKind.Book, book.Filename, TransferAction.Push));
            pushedStems.Add(PocketLibraryService.SafeStem(book.Filename));
        }

        // 2b. Automatically update modified books already on the Picco (unless checked for removal)
        var queuedStems = new HashSet<string>(_catalog.TransferQueueStems, StringComparer.OrdinalIgnoreCase);
        foreach (DeviceSyncItem book in GetModifiedBooksToUpdate())
        {
            if (removeFilenames.Contains(book.Filename)) continue;
            ops.Add(new TransferOperation(SyncItemKind.Book, book.Filename, TransferAction.UpdateOnDevice));
            string stem = PocketLibraryService.SafeStem(book.Filename);
            if (queuedStems.Contains(stem))
                pushedStems.Add(stem);
        }

        // 3. Sync Library Images -> Device
        foreach (DeviceSyncItem item in _syncRoster.Where(i => i.Kind == SyncItemKind.Wallpaper))
        {
            if (item.Status == SyncItemStatus.LibraryOnly)
                ops.Add(new TransferOperation(SyncItemKind.Wallpaper, item.Filename, TransferAction.Push));
            else if (item.Status == SyncItemStatus.Modified)
                ops.Add(new TransferOperation(SyncItemKind.Wallpaper, item.Filename, TransferAction.UpdateOnDevice));
        }

        // 4. Auto-sync enabled Settings fonts
        ops.AddRange(ComputeAutoFontSyncOps());

        // 5. Apply any queued offline device & reader settings (#6)
        bool appliedPendingSettings = false;
        if (_deviceSettingsCache.Pending is PiccoSettingsBundle pendingSettings)
        {
            try
            {
                await Task.Run(() => _device.SaveSettings(_activeRoot!, pendingSettings), _appCts.Token);
                _deviceSettingsCache = _library.ClearPendingDeviceSettings(_libraryRoot, pendingSettings);
                appliedPendingSettings = true;
            }
            catch (Exception ex)
            {
                ShowToast($"Could not apply queued settings: {ex.Message}");
            }
        }

        if (ops.Count == 0)
        {
            // Still run hygiene cleanup on stale recents if any exist
            DeviceHygieneResult hygiene = await Task.Run(() => _device.CleanDeviceHygiene(_activeRoot!, invalidateLibraryIndex: false), _appCts.Token);
            if (hygiene.PrunedRecentCount > 0 || hygiene.UpdatedRecentTitles > 0)
            {
                try { File.Delete(Path.Combine(_activeRoot!, ".onyx", "library.idx")); } catch { }
            }
            if (appliedPendingSettings || hygiene.PrunedRecentCount > 0 || hygiene.UpdatedRecentTitles > 0)
            {
                var msgs = new List<string>();
                if (appliedPendingSettings) msgs.Add("applied queued settings");
                if (hygiene.PrunedRecentCount > 0) msgs.Add($"cleaned {hygiene.PrunedRecentCount} stale recent");
                if (hygiene.UpdatedRecentTitles > 0) msgs.Add($"refreshed {hygiene.UpdatedRecentTitles} title{(hygiene.UpdatedRecentTitles == 1 ? "" : "s")}");
                ShowToast($"Device synced ✓ ({string.Join(", ", msgs)})");
                await RefreshDeviceOnlyAsync();
            }
            else
            {
                ShowToast("Everything is up to date — no books queued or modified.");
            }
            return;
        }

        await RunTransfersAsync(ops, clearQueueOnFinish: true);
        if (pushedStems.Count > 0)
        {
            _library.ClearQueuedStems(_libraryRoot, _catalog, pushedStems);
            RenderAllInMemoryViews();
        }
        else if (appliedPendingSettings)
        {
            RenderDeviceSettings();
            UpdateTransferBar();
        }
    }

    // --- Device Home: Reading Stats Row + Reading Shelves (In Progress / Haven't Touched / Finished) ---
    private Control BuildDeviceHomeCoverCard(PiccoBookEntry book, bool showProgressOverlay)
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

        byte[]? covPng = null;
        if (_bookCoverPngs.TryGetValue(book.Filename, out byte[]? lp)) covPng = lp;
        else if (_devicePayload is not null && _devicePayload.BookCoverPngs.TryGetValue(book.Filename, out byte[]? dp)) covPng = dp;

        Bitmap? avCov = PngBytesToBitmap(covPng);
        if (avCov is not null)
        {
            var img = new Image { Source = avCov, Stretch = Stretch.UniformToFill };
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
            artHost.Children.Add(new Border
            {
                Background = grad,
                Padding = new Thickness(8),
                Child = new Border
                {
                    BorderBrush = new SolidColorBrush(Color.FromArgb(55, accent.R, accent.G, accent.B)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Child = new StackPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(12),
                        Spacing = 8,
                        Children =
                        {
                            monoBadge,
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
                    }
                }
            });
        }

        if (showProgressOverlay)
        {
            double pct = Math.Clamp(book.ProgressPercent, 0, 100);
            artHost.Children.Add(new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Background = Brush("#CC0B0D12"),
                Padding = new Thickness(8, 6),
                Child = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    Children =
                    {
                        new ProgressBar
                        {
                            Minimum = 0,
                            Maximum = 100,
                            Value = pct,
                            Height = 5,
                            MinWidth = 0,
                            HorizontalAlignment = HorizontalAlignment.Stretch,
                            VerticalAlignment = VerticalAlignment.Center,
                            Margin = new Thickness(0, 0, 8, 0),
                            Background = ResBrush("ProgressTrackBrush", "#33FFFFFF"),
                            Foreground = ResBrush("AccentBrush", "#10B981")
                        },
                        new TextBlock
                        {
                            Text = $"{pct:0.#}%",
                            FontSize = 10,
                            FontWeight = FontWeight.Bold,
                            Foreground = Brush("#FAFAFA"),
                            VerticalAlignment = VerticalAlignment.Center,
                            [Grid.ColumnProperty] = 1
                        }
                    }
                }
            });
        }

        var clipBorder = new Border
        {
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Child = artHost
        };
        var frameOverlay = new Border
        {
            Classes = { "gameCoverSurface" },
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(10),
            IsHitTestVisible = false
        };
        var btn = new Button
        {
            Classes = { "gameCoverCardBtn" },
            Width = 170,
            Margin = new Thickness(0, 0, 14, 16),
            Content = new Panel { Children = { clipBorder, frameOverlay } }
        };
        btn.Click += (_, _) =>
        {
            PiccoBookEntry? libMatch = _books.FirstOrDefault(b => string.Equals(b.Filename, book.Filename, StringComparison.OrdinalIgnoreCase));
            if (libMatch is not null)
                OpenBookDetail(libMatch);
        };
        return btn;
    }

    private void RenderDeviceHome()
    {
        if (DevHomeDisconnectedCard is null || StatsKpiGrid is null || DevHomeShelvesPanel is null)
            return;

        bool connected = IsDeviceConnected && _devicePayload is not null;
        DevHomeDisconnectedCard.IsVisible = !connected;
        StatsKpiGrid.IsVisible = connected;
        DevHomeShelvesPanel.IsVisible = connected;
        DevHomeShelvesPanel.Children.Clear();

        if (!connected) return;

        PiccoReadingStats st = _devicePayload!.Stats;
        StatsKpiGrid.Children.Clear();

        void AddKpi(int col, string val, string lbl)
        {
            var b = new Border
            {
                Background = ResBrush("BgCardBrush", "#18181B"),
                BorderBrush = ResBrush("BorderBrushToken", "#2A2F3E"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 12),
                Child = new StackPanel
                {
                    Spacing = 3,
                    Children =
                    {
                        new TextBlock { Text = val, FontSize = 20, FontWeight = FontWeight.ExtraBold, Foreground = ResBrush("TextPrimaryBrush", "#F8FAFC"), TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = lbl, FontSize = 11, Foreground = ResBrush("TextMutedBrush", "#94A3B8"), TextTrimming = TextTrimming.CharacterEllipsis }
                    }
                }
            };
            Grid.SetColumn(b, col);
            StatsKpiGrid.Children.Add(b);
        }

        AddKpi(0, $"{st.TodayActiveSeconds / 60} min", $"Active Today ({st.TodayDate})");
        AddKpi(2, st.TotalPageTurns.ToString(), "Total Page Turns");
        AddKpi(4, $"{st.WeekActiveSeconds / 60} min", $"This Week · {st.StreakDays}d Streak");

        // 4th KPI: Clickable Books Finished card
        var finSurface = new Panel
        {
            Children =
            {
                new Border
                {
                    Background = ResBrush("BgCardBrush", "#18181B"),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(14, 12),
                    Child = new StackPanel
                    {
                        Spacing = 3,
                        Children =
                        {
                            new TextBlock { Text = _finishedBooks.Count.ToString(), FontSize = 20, FontWeight = FontWeight.ExtraBold, Foreground = ResBrush("TextPrimaryBrush", "#F8FAFC"), TextTrimming = TextTrimming.CharacterEllipsis },
                            new TextBlock { Text = "Books Finished · View →", FontSize = 11, Foreground = ResBrush("AccentBrush", "#A1A1AA"), TextTrimming = TextTrimming.CharacterEllipsis }
                        }
                    }
                },
                new Border
                {
                    Classes = { "gameCoverSurface" },
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    IsHitTestVisible = false
                }
            }
        };
        var finBtn = new Button
        {
            Classes = { "gameCoverCardBtn" },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Content = finSurface
        };
        finBtn.Click += OnOpenFinishedBooksModalClicked;
        Grid.SetColumn(finBtn, 6);
        StatsKpiGrid.Children.Add(finBtn);

        string q = (DevSearchBox?.Text ?? "").Trim();

        // 1. Books (horizontally scrollable lite row)
        var devBookItems = _syncRoster
            .Where(i => i.Kind == SyncItemKind.Book && i.Status != SyncItemStatus.LibraryOnly)
            .Where(i => string.IsNullOrEmpty(q) ||
                        i.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        i.Author.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        i.Filename.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(i => i.ProgressPercent)
            .ThenBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (devBookItems.Count > 0)
        {
            AddBookShelfRow(
                DevHomeShelvesPanel,
                "Books",
                null,
                null,
                devBookItems.Select(BuildDeviceBookCard)
            );
        }
        else
        {
            DevHomeShelvesPanel.Children.Add(new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "Books", FontSize = 15, FontWeight = FontWeight.Bold, Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA") },
                    new Border
                    {
                        Background = ResBrush("BgCardBrush", "#18181B"),
                        BorderBrush = ResBrush("BorderBrushToken", "#2A2F3E"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(10),
                        Padding = new Thickness(18, 14),
                        Child = new TextBlock
                        {
                            Text = string.IsNullOrEmpty(q) ? "No books on your Picco yet." : "No device books match your search.",
                            FontSize = 12,
                            Foreground = ResBrush("TextMutedBrush", "#A1A1AA")
                        }
                    }
                }
            });
        }

        // 2. Images (horizontally scrollable lite row)
        var devImageItems = _syncRoster
            .Where(i => i.Kind == SyncItemKind.Wallpaper && i.Status != SyncItemStatus.LibraryOnly)
            .Where(i => string.IsNullOrEmpty(q) ||
                        i.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        i.Filename.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (devImageItems.Count > 0)
        {
            AddBookShelfRow(
                DevHomeShelvesPanel,
                "Images",
                null,
                null,
                devImageItems.Select(BuildDeviceImageCard)
            );
        }
        else
        {
            DevHomeShelvesPanel.Children.Add(new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "Images", FontSize = 15, FontWeight = FontWeight.Bold, Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA") },
                    new Border
                    {
                        Background = ResBrush("BgCardBrush", "#18181B"),
                        BorderBrush = ResBrush("BorderBrushToken", "#2A2F3E"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(10),
                        Padding = new Thickness(18, 14),
                        Child = new TextBlock
                        {
                            Text = string.IsNullOrEmpty(q) ? "No images on your Picco yet." : "No device images match your search.",
                            FontSize = 12,
                            Foreground = ResBrush("TextMutedBrush", "#A1A1AA")
                        }
                    }
                }
            });
        }
    }

    // --- Books Finished Workspace (Latest Order, opened from Device KPI card) ---

    private void OnOpenFinishedBooksModalClicked(object? sender, RoutedEventArgs e)
    {
        SwitchView("finished");
    }

    private void RenderFinishedBooksView()
    {
        FinishedBooksListPanel.Children.Clear();

        if (TopbarFinishedCountText is not null)
        {
            TopbarFinishedCountText.Text = _finishedBooks.Count == 0
                ? ""
                : _finishedBooks.Count == 1 ? "1 book" : $"{_finishedBooks.Count} books";
        }

        if (_finishedBooks.Count == 0)
        {
            if (FinishedBooksEmptyHost is not null)
            {
                FinishedBooksEmptyHost.Content = new Border
                {
                    Width = 360,
                    Background = ResBrush("BgCardBrush", "#18181B"),
                    BorderBrush = ResBrush("BorderBrushToken", "#2A2F3E"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(24, 22),
                    Child = new TextBlock
                    {
                        Text = "No finished books yet.",
                        FontSize = 14,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = ResBrush("TextMutedBrush", "#A1A1AA"),
                        TextAlignment = TextAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center
                    }
                };
                FinishedBooksEmptyHost.IsVisible = true;
            }
            return;
        }

        if (FinishedBooksEmptyHost is not null)
        {
            FinishedBooksEmptyHost.IsVisible = false;
            FinishedBooksEmptyHost.Content = null;
        }

        foreach (FinishedBookRecord rec in _finishedBooks.OrderByDescending(r => r.FinishedUtc))
        {
            string dateStr = rec.FinishedUtc.ToLocalTime().ToString("MMM d, yyyy");
            string meta = rec.PageTurnsTotal > 0
                ? $"{rec.Author} · {dateStr} · {rec.PeakProgressPercent:0.#}% · {rec.PageTurnsTotal} turns"
                : $"{rec.Author} · {dateStr} · {rec.PeakProgressPercent:0.#}%";

            var badge = new Border
            {
                Width = 32,
                Height = 32,
                CornerRadius = new CornerRadius(16),
                Background = Brush("#0B291E"),
                BorderBrush = Brush("#10B981"),
                BorderThickness = new Thickness(1.2),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 14, 0),
                Child = new TextBlock
                {
                    Text = "✓",
                    FontSize = 14,
                    FontWeight = FontWeight.Bold,
                    Foreground = Brush("#6EE7B7"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };

            var info = new StackPanel
            {
                Spacing = 3,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = rec.Title, FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = ResBrush("TextPrimaryBrush", "#FAFAFA"), TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = meta, FontSize = 11.5, Foreground = ResBrush("TextMutedBrush", "#A1A1AA"), TextTrimming = TextTrimming.CharacterEllipsis }
                }
            };

            var delBtn = new Button
            {
                Classes = { "chromeBtn" },
                Content = "✕",
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 0, 0)
            };
            ToolTip.SetTip(delBtn, "Remove from finished list");
            string delKey = rec.Key;
            delBtn.Click += (_, _) =>
            {
                _finishedBooks = _library.RemoveFinishedBook(_libraryRoot, delKey);
                RenderFinishedBooksView();
                RenderDeviceHome();
            };

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            Grid.SetColumn(badge, 0);
            Grid.SetColumn(info, 1);
            Grid.SetColumn(delBtn, 2);
            row.Children.Add(badge);
            row.Children.Add(info);
            row.Children.Add(delBtn);

            FinishedBooksListPanel.Children.Add(new Border
            {
                Background = ResBrush("BgCardBrush", "#18181B"),
                BorderBrush = ResBrush("BorderBrushToken", "#2A2F3E"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 12),
                Child = row
            });
        }
    }

    private void PopulateReaderFontCombo(string currentFontPath)
    {
        if (SetReaderFontCombo is null) return;
        SetReaderFontCombo.Items.Clear();
        SetReaderFontCombo.Items.Add(new ComboBoxItem { Content = "(Built-in Default)", Tag = "" });

        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int selectedIdx = 0;
        bool matched = string.IsNullOrWhiteSpace(currentFontPath);

        void AddFont(string label, string filename)
        {
            if (string.IsNullOrWhiteSpace(filename) || !seenFiles.Add(filename)) return;
            string devPath = $"/fonts/{filename}";
            SetReaderFontCombo.Items.Add(new ComboBoxItem { Content = label, Tag = devPath });
            if (!matched && string.Equals(currentFontPath, devPath, StringComparison.OrdinalIgnoreCase))
            {
                selectedIdx = SetReaderFontCombo.Items.Count - 1;
                matched = true;
            }
        }

        foreach (BundledFontInfo bf in BundledFontsService.All)
            if (IsBundledFontEnabled(bf)) AddFont($"{bf.DisplayName} (Bundled)", bf.Filename);
        foreach (PiccoFontEntry cf in _customFonts)
            AddFont($"{Path.GetFileNameWithoutExtension(cf.Filename)} (Library)", cf.Filename);
        if (_devicePayload is not null)
            foreach (PiccoFontEntry df in _devicePayload.DeviceFonts)
                AddFont($"{Path.GetFileNameWithoutExtension(df.Filename)} (Picco)", df.Filename);

        if (!matched && !string.IsNullOrWhiteSpace(currentFontPath))
        {
            SetReaderFontCombo.Items.Add(new ComboBoxItem { Content = currentFontPath, Tag = currentFontPath });
            selectedIdx = SetReaderFontCombo.Items.Count - 1;
        }

        SetReaderFontCombo.SelectedIndex = selectedIdx;
    }

    private void RenderVaultSummary()
    {
        if (VaultSummaryText is null) return;
        var summary = _library.GetReadingVaultSummary(_libraryRoot);
        if (!summary.HasSummary && summary.BookProgressCount == 0)
        {
            VaultSummaryText.Text = IsDeviceConnected
                ? "No backup yet — click Backup Now to save your streak and progress."
                : "No backup yet — connect your Picco to back up streaks and progress.";
        }
        else
        {
            string whenStr = summary.LastBackupUtc is DateTime dt
                ? dt.ToLocalTime().ToString("MMM d, h:mm tt")
                : "backed up";
            VaultSummaryText.Text = $"Last backup: {whenStr} · {summary.StreakDays}d streak · {summary.TotalPageTurns} turns · {summary.BookProgressCount} book{(summary.BookProgressCount == 1 ? "" : "s")}";
        }
        if (VaultBackupNowBtn is not null) VaultBackupNowBtn.IsEnabled = IsDeviceConnected;
        if (VaultRestoreBtn is not null) VaultRestoreBtn.IsEnabled = IsDeviceConnected && (summary.HasSummary || summary.BookProgressCount > 0);
    }

    private async void OnBackupVaultNowClicked(object? sender, RoutedEventArgs e)
    {
        if (!EnsureConnected()) return;
        await Task.Run(() =>
        {
            _library.SyncAllReadingProgressFromDevice(_activeRoot!, _libraryRoot, _device);
            _library.BackupReadingVaultFromDevice(_activeRoot!, _libraryRoot, _device);
        }, _appCts.Token);
        RenderVaultSummary();
        ShowToast("Backed up reading streak & progress to Vault ✓");
    }

    private async void OnRestoreVaultClicked(object? sender, RoutedEventArgs e)
    {
        if (!EnsureConnected()) return;
        var res = await Task.Run(() => _library.RestoreReadingVaultToDevice(_libraryRoot, _activeRoot!, _device), _appCts.Token);
        ShowToast($"Restored Vault ✓ ({res.RestoredBooks} book{(res.RestoredBooks == 1 ? "" : "s")}, {res.RestoredDailyFiles} week{(res.RestoredDailyFiles == 1 ? "" : "s")})");
        await RefreshDeviceOnlyAsync();
    }

    private void RenderDeviceSettings()
    {
        PiccoSettingsBundle b = _deviceSettingsCache.Pending
            ?? (IsDeviceConnected && _devicePayload is not null ? _devicePayload.Settings : _deviceSettingsCache.LastKnown)
            ?? new PiccoSettingsBundle();

        var combinedWps = new List<PiccoWallpaperEntry>();
        var seenWp = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_devicePayload is not null)
            foreach (var w in _devicePayload.Wallpapers)
                if (seenWp.Add(w.Filename)) combinedWps.Add(w);
        foreach (var w in _wallpapers)
            if (seenWp.Add(w.Filename)) combinedWps.Add(w);

        _suppressReaderStudioEvents = true;
        try
        {
            PopulateReaderFontCombo(b.CustomFontPath);
            SetFontSizeSlider.Value = Math.Clamp(b.FontSize, 12, 32);
            SetEmboldenSlider.Value = Math.Clamp(b.EmboldenLevel, 0, 5);
            SetLineHeightSlider.Value = Math.Clamp(b.LineHeight, 0, 5);
            SetParaSpacingSlider.Value = Math.Clamp(b.ParagraphSpacing, 0, 5);
            SetMarginSlider.Value = Math.Clamp(b.ScreenMargin, 0, 5);
            SetFontSizeValText.Text = ((int)Math.Round(SetFontSizeSlider.Value)).ToString();
            SetEmboldenValText.Text = ((int)Math.Round(SetEmboldenSlider.Value)).ToString();
            SetLineHeightValText.Text = ((int)Math.Round(SetLineHeightSlider.Value)).ToString();
            SetParaSpacingValText.Text = ((int)Math.Round(SetParaSpacingSlider.Value)).ToString();
            SetMarginValText.Text = ((int)Math.Round(SetMarginSlider.Value)).ToString();

            SetIndentCheck.IsChecked = b.IndentEnabled;
            SetHyphenCheck.IsChecked = b.HyphenationEnabled;
            SetTouchTurnCheck.IsChecked = b.TouchPageTurn;
            SetNightModeCheck.IsChecked = b.NightMode;
            SetReaderStatusBarCheck.IsChecked = b.EnableReaderStatusBar;
            SetAntiAliasCheck.IsChecked = b.TextAntiAliasing;
        }
        finally
        {
            _suppressReaderStudioEvents = false;
        }

        string saveLabel = IsDeviceConnected ? "Save Settings to Picco" : "Queue Settings for Next Sync";
        if (SaveDeviceSettingsBtn is not null)
        {
            SaveDeviceSettingsBtn.IsEnabled = true;
            SaveDeviceSettingsBtn.Content = saveLabel;
        }
        if (SaveDeviceSettingsTocBtn is not null)
        {
            SaveDeviceSettingsTocBtn.IsEnabled = true;
            SaveDeviceSettingsTocBtn.Content = saveLabel;
        }
        if (PendingSettingsBadge is not null)
            PendingSettingsBadge.IsVisible = _deviceSettingsCache.Pending is not null;

        RenderVaultSummary();
        RenderReaderStudioPreview();
    }

    private PiccoSettingsBundle BuildSettingsBundleFromUi()
    {
        PiccoSettingsBundle seed = _deviceSettingsCache.Pending
            ?? (IsDeviceConnected && _devicePayload is not null ? _devicePayload.Settings : _deviceSettingsCache.LastKnown)
            ?? new PiccoSettingsBundle();

        return new PiccoSettingsBundle
        {
            SleepScreenCoverMode = seed.SleepScreenCoverMode,
            SleepWallpaperPath = seed.SleepWallpaperPath,
            ReaderSleepWallpaperPath = seed.ReaderSleepWallpaperPath,
            PowerOffWallpaperPath = seed.PowerOffWallpaperPath,
            RefreshFrequency = seed.RefreshFrequency,
            SleepTimeout = seed.SleepTimeout,
            StatusBarTitle = seed.StatusBarTitle,
            HideBatteryPercentage = seed.HideBatteryPercentage,
            StatusBarBattery = seed.StatusBarBattery,
            StatusBarBookProgressPercentage = seed.StatusBarBookProgressPercentage,
            StatusBarChapterPageCount = seed.StatusBarChapterPageCount,
            StatusBarProgressBar = seed.StatusBarProgressBar,
            FontSize = (int)Math.Round(SetFontSizeSlider.Value),
            EmboldenLevel = (int)Math.Round(SetEmboldenSlider.Value),
            LineHeight = (int)Math.Round(SetLineHeightSlider.Value),
            ParagraphSpacing = (int)Math.Round(SetParaSpacingSlider.Value),
            ParagraphAlignment = seed.ParagraphAlignment,
            ScreenMargin = (int)Math.Round(SetMarginSlider.Value),
            IndentEnabled = SetIndentCheck.IsChecked ?? true,
            HyphenationEnabled = SetHyphenCheck.IsChecked ?? true,
            TouchPageTurn = SetTouchTurnCheck.IsChecked ?? true,
            NightMode = SetNightModeCheck.IsChecked ?? false,
            EnableReaderStatusBar = SetReaderStatusBarCheck.IsChecked ?? true,
            TextAntiAliasing = SetAntiAliasCheck.IsChecked ?? false,
            CustomFontPath = SetReaderFontCombo is not null ? ComboTag(SetReaderFontCombo, "") : seed.CustomFontPath
        };
    }

    private void OnReaderPresetClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string preset }) return;
        _suppressReaderStudioEvents = true;
        try
        {
            switch (preset)
            {
                case "daylight":
                    SetFontSizeSlider.Value = 19;
                    SetEmboldenSlider.Value = 2;
                    SetLineHeightSlider.Value = 2;
                    SetParaSpacingSlider.Value = 2;
                    SetMarginSlider.Value = 2;
                    SetIndentCheck.IsChecked = true;
                    SetNightModeCheck.IsChecked = false;
                    SetReaderStatusBarCheck.IsChecked = true;
                    SetAntiAliasCheck.IsChecked = false;
                    break;
                case "bedtime":
                    SetFontSizeSlider.Value = 21;
                    SetEmboldenSlider.Value = 1;
                    SetLineHeightSlider.Value = 3;
                    SetParaSpacingSlider.Value = 2;
                    SetMarginSlider.Value = 3;
                    SetIndentCheck.IsChecked = true;
                    SetNightModeCheck.IsChecked = true;
                    SetReaderStatusBarCheck.IsChecked = true;
                    break;
                case "compact":
                    SetFontSizeSlider.Value = 16;
                    SetEmboldenSlider.Value = 2;
                    SetLineHeightSlider.Value = 1;
                    SetParaSpacingSlider.Value = 1;
                    SetMarginSlider.Value = 1;
                    SetIndentCheck.IsChecked = true;
                    SetNightModeCheck.IsChecked = false;
                    SetReaderStatusBarCheck.IsChecked = true;
                    break;
                case "relaxed":
                    SetFontSizeSlider.Value = 24;
                    SetEmboldenSlider.Value = 2;
                    SetLineHeightSlider.Value = 4;
                    SetParaSpacingSlider.Value = 3;
                    SetMarginSlider.Value = 3;
                    SetIndentCheck.IsChecked = false;
                    SetNightModeCheck.IsChecked = false;
                    SetReaderStatusBarCheck.IsChecked = true;
                    break;
                case "focus":
                    SetFontSizeSlider.Value = 20;
                    SetEmboldenSlider.Value = 2;
                    SetLineHeightSlider.Value = 3;
                    SetParaSpacingSlider.Value = 2;
                    SetMarginSlider.Value = 3;
                    SetIndentCheck.IsChecked = true;
                    SetNightModeCheck.IsChecked = false;
                    SetReaderStatusBarCheck.IsChecked = false;
                    break;
            }
            SetFontSizeValText.Text = ((int)Math.Round(SetFontSizeSlider.Value)).ToString();
            SetEmboldenValText.Text = ((int)Math.Round(SetEmboldenSlider.Value)).ToString();
            SetLineHeightValText.Text = ((int)Math.Round(SetLineHeightSlider.Value)).ToString();
            SetParaSpacingValText.Text = ((int)Math.Round(SetParaSpacingSlider.Value)).ToString();
            SetMarginValText.Text = ((int)Math.Round(SetMarginSlider.Value)).ToString();
        }
        finally
        {
            _suppressReaderStudioEvents = false;
        }
        RenderReaderStudioPreview();
    }

    private void OnReaderStudioSliderChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (SetFontSizeValText is null || SetEmboldenValText is null || SetLineHeightValText is null || SetParaSpacingValText is null || SetMarginValText is null)
            return;
        SetFontSizeValText.Text = ((int)Math.Round(SetFontSizeSlider.Value)).ToString();
        SetEmboldenValText.Text = ((int)Math.Round(SetEmboldenSlider.Value)).ToString();
        SetLineHeightValText.Text = ((int)Math.Round(SetLineHeightSlider.Value)).ToString();
        SetParaSpacingValText.Text = ((int)Math.Round(SetParaSpacingSlider.Value)).ToString();
        SetMarginValText.Text = ((int)Math.Round(SetMarginSlider.Value)).ToString();
        if (!_suppressReaderStudioEvents)
            RenderReaderStudioPreview();
    }

    private void OnReaderStudioControlChanged(object? sender, RoutedEventArgs e)
    {
        if (!_suppressReaderStudioEvents)
            RenderReaderStudioPreview();
    }

    private SKTypeface ResolvePreviewTypeface(string customFontPath)
    {
        string key = customFontPath ?? "";
        if (_readerPreviewTypefaces.TryGetValue(key, out SKTypeface? cached))
            return cached;

        SKTypeface? tf = null;
        if (!string.IsNullOrWhiteSpace(key))
        {
            string leaf = Path.GetFileName(key.Replace('/', Path.DirectorySeparatorChar));
            string libFont = Path.Combine(_libraryRoot, "fonts", leaf);
            if (File.Exists(libFont))
                tf = SKTypeface.FromFile(libFont);

            if (tf is null)
            {
                var bundled = BundledFontsService.All.FirstOrDefault(f => string.Equals(f.Filename, leaf, StringComparison.OrdinalIgnoreCase));
                if (bundled is not null)
                {
                    try
                    {
                        byte[] data = BundledFontsService.LoadFontBytes(bundled);
                        tf = SKTypeface.FromData(SKData.CreateCopy(data));
                    }
                    catch { }
                }
            }

            if (tf is null && !string.IsNullOrWhiteSpace(_activeRoot))
            {
                string devFont = Path.Combine(_activeRoot, "fonts", leaf);
                if (File.Exists(devFont))
                    tf = SKTypeface.FromFile(devFont);
            }
        }

        tf ??= SKTypeface.FromFamilyName("Georgia") ?? SKTypeface.Default;
        _readerPreviewTypefaces[key] = tf;
        return tf;
    }

    private void RenderReaderStudioPreview()
    {
        if (ReaderPreviewImage is null || SetFontSizeSlider is null) return;
        PiccoSettingsBundle b = BuildSettingsBundleFromUi();

        const int W = 480;
        const int H = 800;
        using var bmp = new SKBitmap(W, H, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bmp);

        SKColor bg = b.NightMode ? new SKColor(0x14, 0x15, 0x17) : new SKColor(0xF4, 0xF3, 0xEE);
        SKColor fg = b.NightMode ? new SKColor(0xEA, 0xEA, 0xEA) : new SKColor(0x1A, 0x1A, 0x1A);
        SKColor muted = b.NightMode ? new SKColor(0x9E, 0xA0, 0xA6) : new SKColor(0x5B, 0x5E, 0x64);
        canvas.Clear(bg);

        float marginX = 18f + (Math.Clamp(b.ScreenMargin, 0, 5) * 9.5f);
        float marginTop = 26f + (Math.Clamp(b.ScreenMargin, 0, 5) * 6f);
        float statusReserve = b.EnableReaderStatusBar ? 58f : 24f;
        float contentW = W - (marginX * 2f);
        float maxY = H - statusReserve;

        float fontSize = Math.Clamp(b.FontSize, 12, 32) * 1.18f;
        float lineMult = 1.15f + (Math.Clamp(b.LineHeight, 0, 5) * 0.145f);
        float lineStep = fontSize * lineMult;
        float paraGap = 4f + (Math.Clamp(b.ParagraphSpacing, 0, 5) * 5.0f);
        float indent = b.IndentEnabled ? fontSize * 1.8f : 0f;

        SKTypeface tf = ResolvePreviewTypeface(b.CustomFontPath);
        using var textPaint = new SKPaint
        {
            Typeface = tf,
            TextSize = fontSize,
            Color = fg,
            IsAntialias = b.TextAntiAliasing || true,
            FakeBoldText = b.EmboldenLevel >= 3
        };
        if (b.EmboldenLevel >= 2)
        {
            textPaint.Style = SKPaintStyle.StrokeAndFill;
            textPaint.StrokeWidth = (b.EmboldenLevel - 1) * 0.28f;
        }

        string[] paragraphs =
        {
            "There are at least two kinds of games. One could be called finite, the other infinite. A finite game is played for the purpose of winning, an infinite game for the purpose of continuing the play.",
            "If the rules of a finite game are fixed in advance, no one can play who does not agree to them. In infinite play, the rules change precisely so that play does not end.",
            "On a crisp pocket screen, comfortable margins, steady line height, and a typeface you love let every sentence breathe without tiring your eyes."
        };

        float y = marginTop + fontSize;
        foreach (string para in paragraphs)
        {
            string[] words = para.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            float lineX = indent;
            var lineSb = new System.Text.StringBuilder();

            for (int wi = 0; wi < words.Length; wi++)
            {
                string candidate = lineSb.Length == 0 ? words[wi] : $"{lineSb} {words[wi]}";
                float maxLineW = contentW - lineX;
                if (textPaint.MeasureText(candidate) > maxLineW && lineSb.Length > 0)
                {
                    if (y > maxY) break;
                    canvas.DrawText(lineSb.ToString(), marginX + lineX, y, textPaint);
                    y += lineStep;
                    lineSb.Clear();
                    lineSb.Append(words[wi]);
                    lineX = 0f;
                }
                else
                {
                    lineSb.Clear();
                    lineSb.Append(candidate);
                }
            }

            if (lineSb.Length > 0 && y <= maxY)
            {
                canvas.DrawText(lineSb.ToString(), marginX + lineX, y, textPaint);
                y += lineStep;
            }
            y += paraGap;
            if (y > maxY) break;
        }

        if (b.EnableReaderStatusBar)
        {
            float barY = H - 30f;
            using var linePaint = new SKPaint { Color = muted.WithAlpha(85), StrokeWidth = 2f, IsAntialias = true };
            using var fillLinePaint = new SKPaint { Color = fg, StrokeWidth = 2.5f, IsAntialias = true };
            canvas.DrawLine(marginX, H - 52f, W - marginX, H - 52f, linePaint);
            canvas.DrawLine(marginX, H - 52f, marginX + (contentW * 0.24f), H - 52f, fillLinePaint);

            using var barTextPaint = new SKPaint
            {
                Typeface = SKTypeface.Default,
                TextSize = 16f,
                Color = muted,
                IsAntialias = true
            };
            if (b.StatusBarTitle != 0)
                canvas.DrawText("Finite and Infinite Games", marginX, barY, barTextPaint);

            string rightText = b.HideBatteryPercentage != 0 ? "9.1%" : "9.1%  84%";
            float rw = barTextPaint.MeasureText(rightText);
            canvas.DrawText(rightText, W - marginX - rw - 32f, barY, barTextPaint);

            using var battStroke = new SKPaint { Color = muted, Style = SKPaintStyle.Stroke, StrokeWidth = 1.6f, IsAntialias = true };
            using var battFill = new SKPaint { Color = muted, Style = SKPaintStyle.Fill, IsAntialias = true };
            float bx = W - marginX - 24f;
            canvas.DrawRect(bx, barY - 12f, 20f, 12f, battStroke);
            canvas.DrawRect(bx + 20f, barY - 8.5f, 2.5f, 5f, battFill);
            canvas.DrawRect(bx + 2.5f, barY - 9.5f, 13f, 7f, battFill);
        }

        using SKImage img = SKImage.FromBitmap(bmp);
        using SKData encoded = img.Encode(SKEncodedImageFormat.Png, 100);
        ReaderPreviewImage.Source = PngBytesToBitmap(encoded.ToArray());
    }

    private async void OnSaveSettingsClicked(object? sender, RoutedEventArgs e)
    {
        PiccoSettingsBundle b = BuildSettingsBundleFromUi();
        if (IsDeviceConnected && !string.IsNullOrWhiteSpace(_activeRoot))
        {
            await Task.Run(() => _device.SaveSettings(_activeRoot, b), _appCts.Token);
            _deviceSettingsCache = _library.ClearPendingDeviceSettings(_libraryRoot, b);
            ShowToast("Saved device & reader settings to Picco");
            await RefreshDeviceOnlyAsync();
        }
        else
        {
            _deviceSettingsCache = _library.QueuePendingDeviceSettings(_libraryRoot, b);
            RenderDeviceSettings();
            ShowToast("Settings queued — will apply automatically on next Sync");
        }
    }
}
