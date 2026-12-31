using KittyDy0Launcher.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using CmlLib.Core.Auth;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace KittyDy0Launcher;

/// <summary>ViewModel của cửa sổ chính: instance, chạy game, Java, nhật ký và cài đặt chung.</summary>
public partial class MainViewModel : ObservableObject
{
    private readonly AppConfig _config;
    private readonly VersionCatalog _catalog = new();
    private readonly GameRunner _runner;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _logTimer;
    private readonly DispatcherTimer _modSearchDebounceTimer;
    private readonly HashSet<Instance> _dirty = new();
    private readonly StringBuilder _logSb = new();
    private readonly object _logLock = new();
    private bool _logDirty;
    private bool _loading = true;
    private CancellationTokenSource? _cts;
    private readonly HashSet<Process> _games = new();
    private readonly MicrosoftAuth? _ms;
    private readonly ElyByAuth _ely = new();
    private readonly PortalNewsService _newsService = new();
    private readonly SunriseService _sunriseService = new();
    private readonly HorizonRustService _horizonRustService = new();
    private int _sunriseBuildLoadStamp;
    private string _msAccountUuid = "";
    private int _playerHeadRequestId;
    private static readonly HttpClient PlayerHeadHttp = new() { Timeout = TimeSpan.FromSeconds(12) };

    /// <summary>true = game vừa chạy, false = game đã thoát.</summary>
    public event Action<bool>? GameStateChanged;

    public ObservableCollection<Instance> Instances { get; } = new();
    public ObservableCollection<string> Versions { get; } = new();
    public ObservableCollection<PortalNewsItem> PortalEvents { get; } = new();
    public ObservableCollection<PortalNewsItem> PortalUpdates { get; } = new();
    public ObservableCollection<SunriseBuildOption> SunriseBuilds { get; } = new();
    public ObservableCollection<SunriseBuildOption> FilteredSunriseBuilds { get; } = new();

    public string[] SunriseChannelLabels { get; } = { "Tất cả", "Stable", "Nightly", "Dev" };

    [ObservableProperty] private bool isSunriseLauncherInstalled;
    partial void OnIsSunriseLauncherInstalledChanged(bool value) =>
        InstallSunriseBuildCommand.NotifyCanExecuteChanged();

    [ObservableProperty] private string sunriseStatus = "Sunrise sẽ được tải ở dạng portable vào thư mục KittyDy0, không cần cài đặt riêng.";

    public string[] RustGraphicsModeLabels { get; } =
        { "Tự động", "Vulkan", "Alternative", "Minecraft thường" };

    [ObservableProperty] private string rustGraphicsModeLabel = "Tự động";
    [ObservableProperty] private string rustAlternativeArgs = "";
    [ObservableProperty] private string rustAlternativeEnv = "";
    [ObservableProperty] private string selectedSunriseChannel = "Tất cả";
    [ObservableProperty] private SunriseBuildOption? selectedSunriseBuild;

    [ObservableProperty] private bool isNewsLoading;
    [ObservableProperty] private bool hasPortalEvents;
    [ObservableProperty] private bool hasPortalUpdates;
    [ObservableProperty] private bool noPortalEvents;
    [ObservableProperty] private bool noPortalUpdates;
    [ObservableProperty] private string newsStatus = "Đang tải sự kiện và cập nhật...";

    public string[] InstanceJavaLabels => Instance.JavaSourceLabels;
    public string[] GlobalJavaLabels { get; } = Instance.JavaSourceLabels.Skip(1).ToArray();
    public string[] JavaMajors { get; } = { "8", "17", "21", "25" };

    [ObservableProperty] private string playerName = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlayerHead))]
    private ImageSource? playerHeadImage;

    public bool HasPlayerHead => PlayerHeadImage != null;

    public string HomePlayerName => CurrentAuth switch
    {
        AuthMode.Microsoft => MsAccountName,
        AuthMode.ElyBy => ElyAccountName,
        _ => ""
    };

    public bool HasHomePlayerName => !string.IsNullOrWhiteSpace(HomePlayerName);

    // ----- Tích hợp Windows -----
    [ObservableProperty] private bool mrpackAssociated;

    partial void OnMrpackAssociatedChanged(bool value)
    {
        if (_loading) return;
        _config.AssociateMrpack = value;
        _config.Save();
        var ok = value ? FileAssociation.Register(force: true) : FileAssociation.Unregister();
        StatusText = !ok
            ? "Không ghi được đăng ký file .mrpack vào Windows."
            : value
                ? "Đã đăng ký: bấm đúp file .mrpack sẽ mở KittyDy0 Launcher."
                : "Đã gỡ đăng ký file .mrpack khỏi launcher.";
    }

    // ----- Giao diện -----
    [ObservableProperty] private bool liquidGlassOn = true;
    [ObservableProperty] private bool reduceMotion;

    partial void OnLiquidGlassOnChanged(bool value)
    {
        if (_loading) return;
        _config.LiquidGlass = value;
        _config.Save();
        ThemeManager.Apply(value, ReduceMotion, Refraction);
    }

    [ObservableProperty] private bool refraction = true;
    [ObservableProperty] private bool desktopTransparent;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBackgroundImage))]
    [NotifyPropertyChangedFor(nameof(ShowDefaultArt))]
    private ImageSource? backgroundImage;

    public bool HasBackgroundImage => BackgroundImage != null;
    public bool ShowDefaultArt => BackgroundImage == null;

    /// <summary>Khúc xạ tính bằng CPU nên máy nào cũng dùng được; giữ thuộc tính này để khóa công tắc nếu cần.</summary>
    public bool RefractionAvailable => true;

    partial void OnDesktopTransparentChanged(bool value)
    {
        if (_loading) return;
        _config.DesktopTransparent = value;
        _config.Save();
    }

    partial void OnRefractionChanged(bool value)
    {
        if (_loading) return;
        _config.Refraction = value;
        _config.Save();
        ThemeManager.Apply(LiquidGlassOn, ReduceMotion, value);
    }

    private static ImageSource? LoadImage(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;   // không giữ khóa file
            bi.DecodePixelWidth = 1400;                  // giải mã nhỏ lại cho nhẹ bộ nhớ
            bi.UriSource = new Uri(path);
            bi.EndInit();
            bi.Freeze();
            return bi;
        }
        catch { return null; }
    }

    private static ImageSource? LoadDefaultBackground()
    {
        try
        {
            var image = new BitmapImage(new Uri("pack://application:,,,/Assets/default-background.jpg"));
            image.Freeze();
            return image;
        }
        catch { return null; }
    }

    [RelayCommand]
    private void ChooseBackground()
    {
        var dlg = new OpenFileDialog { Title = "Chọn ảnh nền", Filter = "Ảnh (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp" };
        if (dlg.ShowDialog() != true) return;
        var img = LoadImage(dlg.FileName);
        if (img == null) { StatusText = "Không đọc được ảnh này."; return; }
        _config.BackgroundImage = dlg.FileName;
        _config.Save();
        BackgroundImage = img;
        StatusText = "Đã đặt ảnh nền (hiện ở chế độ Liquid Glass).";
    }

    [RelayCommand]
    private void ClearBackground()
    {
        _config.BackgroundImage = "";
        _config.Save();
        BackgroundImage = LoadDefaultBackground();
        StatusText = "Đã dùng ảnh nền mặc định.";
    }

    partial void OnReduceMotionChanged(bool value)
    {
        if (_loading) return;
        _config.ReduceMotion = value;
        _config.Save();
        ThemeManager.Apply(LiquidGlassOn, value, Refraction);
    }

    // ----- Cá nhân hóa -----
    public string[] MenuDockLabels { get; } = { "Trên", "Dưới", "Trái", "Phải" }; // cùng thứ tự với NavDock

    [ObservableProperty] private string menuDockLabel = "Trên";
    [ObservableProperty] private string accentHex = "#FFB703";
    [ObservableProperty] private string baseHex = "#12090D";
    [ObservableProperty] private string textHex = "#F6E9EA";
    [ObservableProperty] private Brush accentSwatch = Brushes.Transparent;
    [ObservableProperty] private Brush baseSwatch = Brushes.Transparent;
    [ObservableProperty] private Brush textSwatch = Brushes.Transparent;
    [ObservableProperty] private double glassBrightness = 0.6;
    [ObservableProperty] private double cardOpacity = 1.0;
    [ObservableProperty] private double menuOpacity = 1.0;
    [ObservableProperty] private double refractionStrength = 1.0;
    [ObservableProperty] private double backgroundDim = 0.4;
    [ObservableProperty] private bool fancyEffects;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasContrastWarning))]
    private string contrastWarning = "";

    public bool HasContrastWarning => ContrastWarning.Length > 0;

    private bool _applyingPrefs;
    private DispatcherTimer? _cfgSaveTimer;

    partial void OnMenuDockLabelChanged(string value) => PrefsChanged();
    partial void OnGlassBrightnessChanged(double value) => PrefsChanged();
    partial void OnCardOpacityChanged(double value) => PrefsChanged();
    partial void OnMenuOpacityChanged(double value) => PrefsChanged();
    partial void OnRefractionStrengthChanged(double value) => PrefsChanged();
    partial void OnBackgroundDimChanged(double value) => PrefsChanged();
    partial void OnFancyEffectsChanged(bool value) => PrefsChanged();

    partial void OnAccentHexChanged(string value) => HexChanged(value, c => _config.AccentColor = c, b => AccentSwatch = b);
    partial void OnBaseHexChanged(string value) => HexChanged(value, c => _config.BaseColor = c, b => BaseSwatch = b);
    partial void OnTextHexChanged(string value) => HexChanged(value, c => _config.TextColor = c, b => TextSwatch = b);

    /// <summary>Mã HEX hợp lệ thì cập nhật ô màu mẫu và áp dụng ngay; đang gõ dở (chưa hợp lệ) thì giữ màu cũ.</summary>
    private void HexChanged(string text, Action<string> store, Action<Brush> swatch)
    {
        if (!ThemePersonalizer.TryParseHex(text, out var c)) return;
        var brush = new SolidColorBrush(c);
        brush.Freeze();
        swatch(brush);
        if (_loading) return;
        store(ThemePersonalizer.ToHex(c));
        PrefsChanged();
    }

    private UiPrefs BuildPrefs() => new()
    {
        AccentColor = _config.AccentColor,
        BaseColor = _config.BaseColor,
        TextColor = _config.TextColor,
        GlassBrightness = GlassBrightness,
        CardOpacity = CardOpacity,
        MenuOpacity = MenuOpacity,
        RefractionStrength = RefractionStrength,
        BackgroundDim = BackgroundDim,
        MenuDock = (NavDock)Math.Max(0, Array.IndexOf(MenuDockLabels, MenuDockLabel)),
        FancyEffects = FancyEffects
    };

    /// <summary>Áp dụng ngay thiết lập cá nhân hóa và lưu vào cấu hình (gom lại để không ghi file mỗi lần kéo thanh trượt).</summary>
    private void PrefsChanged()
    {
        if (_loading || _applyingPrefs) return;
        try
        {
            var p = BuildPrefs();
            ThemeManager.SetPrefs(p);

            _config.GlassBrightness = p.GlassBrightness;
            _config.CardOpacity = p.CardOpacity;
            _config.MenuOpacity = p.MenuOpacity;
            _config.RefractionStrength = p.RefractionStrength;
            _config.BackgroundDim = p.BackgroundDim;
            _config.MenuDock = p.MenuDock;
            _config.FancyEffects = p.FancyEffects;
            QueueConfigSave();
            UpdateContrast(p);
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "PrefsChanged");
        }
    }

    private void QueueConfigSave()
    {
        _cfgSaveTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _cfgSaveTimer.Tick -= OnCfgSaveTick;
        _cfgSaveTimer.Tick += OnCfgSaveTick;
        _cfgSaveTimer.Stop();
        _cfgSaveTimer.Start();
    }

    private void OnCfgSaveTick(object? sender, EventArgs e)
    {
        _cfgSaveTimer?.Stop();
        _config.Save();
    }

    /// <summary>Cảnh báo nếu chữ khó đọc trên nền (dưới 4.5:1) hoặc màu nhấn quá tối cho chữ trên nút chính.</summary>
    private void UpdateContrast(UiPrefs p)
    {
        ThemePersonalizer.TryParseHex(p.TextColor, out var text);
        ThemePersonalizer.TryParseHex(p.BaseColor, out var back);
        ThemePersonalizer.TryParseHex(p.AccentColor, out var accent);

        var parts = new List<string>();
        var r = ThemePersonalizer.Contrast(text, back);
        if (r < 4.5) parts.Add($"Chữ khó đọc trên nền (tương phản {r:0.0}:1, nên từ 4.5:1).");
        var ra = ThemePersonalizer.Contrast(accent, System.Windows.Media.Color.FromRgb(0x1B, 0x0A, 0x0D));
        if (ra < 4.5) parts.Add($"Màu nhấn khá tối nên chữ trên nút chính khó đọc (tương phản {ra:0.0}:1).");
        ContrastWarning = string.Join(" ", parts);
    }

    private static readonly Dictionary<string, (string Accent, string Base, string Text)> ColorPresets = new()
    {
        ["Mặc định"] = ("#FFB703", "#12090D", "#F6E9EA"),
        ["Hồng"] = ("#FF5FA8", "#14080F", "#FFEAF3"),
        ["Xanh biển"] = ("#38BDF8", "#07111A", "#E6F4FF"),
        ["Xanh lá"] = ("#3DDC84", "#07140E", "#E8FFF2"),
        ["Tím"] = ("#A78BFA", "#0E0A18", "#F1ECFF"),
        ["Đỏ"] = ("#E63946", "#140808", "#FFECEC")
    };

    [RelayCommand]
    private void ApplyColorPreset(string? name)
    {
        if (name == null || !ColorPresets.TryGetValue(name, out var c)) return;
        _applyingPrefs = true;
        try { AccentHex = c.Accent; BaseHex = c.Base; TextHex = c.Text; }
        finally { _applyingPrefs = false; }
        PrefsChanged();
    }

    /// <summary>Đưa toàn bộ cá nhân hóa về mặc định (giao diện như bản gốc).</summary>
    [RelayCommand]
    private void ResetPersonalization()
    {
        var d = new UiPrefs();
        _applyingPrefs = true;
        try
        {
            AccentHex = d.AccentColor; BaseHex = d.BaseColor; TextHex = d.TextColor;
            GlassBrightness = d.GlassBrightness; CardOpacity = d.CardOpacity; MenuOpacity = d.MenuOpacity;
            RefractionStrength = d.RefractionStrength; BackgroundDim = d.BackgroundDim;
            MenuDockLabel = MenuDockLabels[(int)d.MenuDock];
            FancyEffects = d.FancyEffects;
        }
        finally { _applyingPrefs = false; }
        PrefsChanged();
        StatusText = "Đã đặt lại cá nhân hóa về mặc định.";
    }

    /// <summary>Mở thư mục con (mods, resourcepacks...) của instance đang chọn trong Explorer.</summary>
    [RelayCommand]
    private void OpenInstanceSubFolder(string? sub)
    {
        var inst = SelectedInstance;
        if (inst == null) { StatusText = "Chưa chọn instance."; return; }
        if (sub != null && (sub.Contains("..") || sub.Contains('/') || sub.Contains('\\'))) return;
        try
        {
            var dir = string.IsNullOrEmpty(sub) ? inst.GameDir : Path.Combine(inst.GameDir, sub);
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText = "Không mở được thư mục: " + ex.Message;
        }
    }

    // ----- Tài khoản -----
    public string[] AuthModeLabels { get; } = { "Offline", "Microsoft", "Ely.by" };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOfflineMode))]
    [NotifyPropertyChangedFor(nameof(IsOnlineMode))]
    [NotifyPropertyChangedFor(nameof(HomeAccountText))]
    [NotifyPropertyChangedFor(nameof(HomePlayerName))]
    [NotifyPropertyChangedFor(nameof(HasHomePlayerName))]
    private string authLabel = "Offline";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMicrosoftSignedIn))]
    [NotifyPropertyChangedFor(nameof(IsMicrosoftSignedOut))]
    [NotifyPropertyChangedFor(nameof(HomeAccountText))]
    [NotifyPropertyChangedFor(nameof(HomePlayerName))]
    [NotifyPropertyChangedFor(nameof(HasHomePlayerName))]
    private string msAccountName = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsElySignedIn))]
    [NotifyPropertyChangedFor(nameof(IsElySignedOut))]
    [NotifyPropertyChangedFor(nameof(HomeAccountText))]
    [NotifyPropertyChangedFor(nameof(HomePlayerName))]
    [NotifyPropertyChangedFor(nameof(HasHomePlayerName))]
    private string elyAccountName = "";

    [ObservableProperty] private string elyUser = "";
    [ObservableProperty] private string elyTotp = "";
    [ObservableProperty] private string authMessage = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PlayCommand))]
    [NotifyCanExecuteChangedFor(nameof(MicrosoftSignInCommand))]
    [NotifyCanExecuteChangedFor(nameof(MicrosoftSignOutCommand))]
    [NotifyCanExecuteChangedFor(nameof(ElyLoginCommand))]
    [NotifyCanExecuteChangedFor(nameof(ElyLogoutCommand))]
    private bool isAuthBusy;

    /// <summary>Mật khẩu Ely.by: chỉ đi qua bộ nhớ một lúc ngắn, không lưu, được xóa ngay khi đăng nhập.</summary>
    public string ElyPassword { get; set; } = "";

    public AuthMode CurrentAuth
    {
        get
        {
            var i = Array.IndexOf(AuthModeLabels, AuthLabel);
            return i < 0 ? AuthMode.Offline : (AuthMode)i;
        }
    }

    public bool IsOfflineMode => CurrentAuth == AuthMode.Offline;
    public bool IsOnlineMode => CurrentAuth != AuthMode.Offline;
    public bool IsMicrosoftSignedIn => MsAccountName.Length > 0;
    public bool IsMicrosoftSignedOut => MsAccountName.Length == 0;
    public bool IsElySignedIn => ElyAccountName.Length > 0;
    public bool IsElySignedOut => ElyAccountName.Length == 0;

    /// <summary>Dòng trạng thái tài khoản hiện ở Trang chủ khi dùng Microsoft hoặc Ely.by.</summary>
    public string HomeAccountText => CurrentAuth switch
    {
        AuthMode.Microsoft => IsMicrosoftSignedIn
            ? $"Đã đăng nhập Microsoft: {MsAccountName}"
            : "Chưa đăng nhập Microsoft. Vào tab Tài khoản để đăng nhập.",
        AuthMode.ElyBy => IsElySignedIn
            ? $"Đã đăng nhập Ely.by: {ElyAccountName}"
            : "Chưa đăng nhập Ely.by. Vào tab Tài khoản để đăng nhập.",
        _ => ""
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInstance))]
    [NotifyPropertyChangedFor(nameof(NoInstance))]
    [NotifyCanExecuteChangedFor(nameof(PlayCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallModCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallLoaderCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallSunriseBuildCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportModpackCommand))]
    private Instance? selectedInstance;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PlayCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallJavaCommand))]
    [NotifyCanExecuteChangedFor(nameof(ImportModpackCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallLoaderCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallModCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallSelectedModVersionCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallSunriseBuildCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportModpackCommand))]
    private bool isBusy;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PlayCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallJavaCommand))]
    [NotifyCanExecuteChangedFor(nameof(ImportModpackCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallLoaderCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallModCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallSelectedModVersionCommand))]
    [NotifyCanExecuteChangedFor(nameof(InstallSunriseBuildCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportModpackCommand))]
    private bool isGameRunning;

    [ObservableProperty] private double progress;
    [ObservableProperty] private string statusText = "Sẵn sàng";
    [ObservableProperty] private string logText = "";
    [ObservableProperty] private string versionInfo = "";

    // Bộ lọc loại phiên bản trong trình chỉnh instance
    [ObservableProperty] private bool showRelease = true;
    [ObservableProperty] private bool showSnapshot;
    [ObservableProperty] private bool showBeta;
    [ObservableProperty] private bool showAlpha;

    // Cài đặt chung
    [ObservableProperty] private string globalJavaLabel = Instance.JavaSourceLabels[(int)JavaSourceKind.Auto];
    [ObservableProperty] private int defaultRamGb = 4;
    [ObservableProperty] private bool hideOnPlay = true;
    [ObservableProperty] private string javaInstallMajor = "17";
    [ObservableProperty] private string managedJavaText = "";

    // ----- Mod loader (chọn và cài trong trình chỉnh sửa instance) -----
    private const string LatestLoaderLabel = "Mới nhất (khuyên dùng)";
    private bool _syncingLoader;
    private int _loaderListStamp;

    public string[] LoaderTypeLabels { get; } = { "Không (Minecraft thuần)", "Fabric", "Quilt", "Forge", "NeoForge" };
    public ObservableCollection<string> LoaderVersionList { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLoaderChosen))]
    [NotifyCanExecuteChangedFor(nameof(InstallLoaderCommand))]
    private string loaderTypeLabel = "Không (Minecraft thuần)";

    [ObservableProperty] private string? loaderVersionChoice;
    [ObservableProperty] private string loaderListStatus = "";

    public bool IsLoaderChosen => LoaderTypeLabel != LoaderTypeLabels[0];

    /// <summary>Loại loader đang chọn ở dạng khóa ("fabric", "quilt", "forge", "neoforge"); rỗng nếu chọn Không.</summary>
    private string CurrentLoaderType => IsLoaderChosen ? LoaderTypeLabel.ToLowerInvariant() : "";

    public bool HasInstance => SelectedInstance != null;
    public bool NoInstance => SelectedInstance == null;

    /// <summary>Phiên bản của instance đang chọn (bỏ qua giá trị rỗng khi danh sách đang được lọc lại).</summary>
    public string? EditVersion
    {
        get => SelectedInstance?.VersionId;
        set
        {
            if (SelectedInstance != null && !string.IsNullOrEmpty(value) && value != SelectedInstance.VersionId)
            {
                SelectedInstance.VersionId = value;
                if (SelectedInstance.HasLoader)
                {
                    // Loader cài cho bản Minecraft cũ, không dùng được với bản mới
                    AppendLog($"Đổi phiên bản Minecraft nên bỏ mod loader {SelectedInstance.LoaderLabel} của \"{SelectedInstance.Name}\".");
                    SelectedInstance.LoaderType = "";
                    SelectedInstance.LoaderVersion = "";
                    SelectedInstance.LaunchId = "";
                }
                OnPropertyChanged();
                _ = RefreshLoaderVersionsAsync();
            }
        }
    }

    public MainViewModel()
    {
        AppPaths.EnsureAll();
        _config = AppConfig.Load();
        _runner = new GameRunner(_catalog, AppendLog);

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _saveTimer.Tick += (_, _) => FlushSave();
        _logTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _modSearchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _modSearchDebounceTimer.Tick += (_, _) =>
        {
            _modSearchDebounceTimer.Stop();
            if (!_loading && !IsBusy) _ = SearchModsAsync();
        };
        _logTimer.Tick += (_, _) => FlushLog();
        _logTimer.Start();

        PlayerName = _config.PlayerName;
        MrpackAssociated = FileAssociation.IsRegistered();
        Refraction = _config.Refraction;
        DesktopTransparent = _config.DesktopTransparent;
        {
            var up = UiPrefs.From(_config);   // đã kẹp giá trị hợp lệ
            _config.AccentColor = up.AccentColor; _config.BaseColor = up.BaseColor; _config.TextColor = up.TextColor;
            AccentHex = up.AccentColor; BaseHex = up.BaseColor; TextHex = up.TextColor;
            GlassBrightness = up.GlassBrightness; CardOpacity = up.CardOpacity; MenuOpacity = up.MenuOpacity;
            RefractionStrength = up.RefractionStrength; BackgroundDim = up.BackgroundDim;
            MenuDockLabel = MenuDockLabels[(int)up.MenuDock];
            FancyEffects = up.FancyEffects;
            UpdateContrast(up);
        }
        // Khi có lỗi chưa xử lý lúc đang bật khúc xạ, App tắt hiệu ứng này; đồng bộ lại công tắc và cấu hình
        ThemeManager.RefractionForcedOff += () => Application.Current.Dispatcher.Invoke(() => { Refraction = false; });
        BackgroundImage = LoadImage(_config.BackgroundImage) ?? LoadDefaultBackground();
        LiquidGlassOn = _config.LiquidGlass;   // ThemeManager đã nạp skin từ App.OnStartup
        ReduceMotion = _config.ReduceMotion;
        AuthLabel = AuthModeLabels[(int)_config.AuthMode];
        MsAccountName = _config.MicrosoftName;
        ElyAccountName = _ely.Account?.Username ?? "";
        try { _ms = new MicrosoftAuth(); }
        catch (Exception ex) { AppendLog("Không khởi tạo được đăng nhập Microsoft: " + ex.Message); }
        GlobalJavaLabel = Instance.JavaSourceLabels[(int)_config.JavaSource];
        HasCurseForgeKey = !string.IsNullOrWhiteSpace(ApiKeys.Resolve(_config));
        // Nút CurseForge luôn hiển thị; trạng thái proxy chỉ quyết định khả năng tìm/tải.
        CurseForgeKeyStatus = HasCurseForgeKey
            ? "Đang dùng cấu hình CurseForge đã lưu trên máy này."
            : "Đang kiểm tra kết nối CurseForge qua máy chủ KittyDy0...";
        DefaultRamGb = Math.Max(2, _config.DefaultRamMb / 1024);
        HideOnPlay = _config.HideLauncherWhilePlaying;

        _config.RustGraphicsSettings ??= new RustGraphicsSettings();
        RustGraphicsModeLabel = RustGraphicsModeLabels[
            Math.Clamp((int)_config.RustGraphicsSettings.Mode, 0, RustGraphicsModeLabels.Length - 1)];
        RustAlternativeArgs = _config.RustGraphicsSettings.AlternativeArgs ?? "";
        RustAlternativeEnv = _config.RustGraphicsSettings.AlternativeEnv ?? "";

        var loadedInstances = InstanceStore.LoadAll();
        InstanceStore.MigrateLegacyFolders(loadedInstances, AppendLog, _config);
        foreach (var i in loadedInstances) AddInstance(i);
        if (Instances.Count == 0)
        {
            var first = new Instance { Name = "Mặc định", VersionId = "1.21.4", RamMb = _config.DefaultRamMb };
            InstanceStore.Save(first);
            AddInstance(first);
        }
        SelectedInstance = Instances.FirstOrDefault(i => i.Id == _config.LastInstanceId) ?? Instances[0];

        _loading = false;
        ApplyFilter();
        RefreshManagedJava();
        _ = RefreshCurseForgeProxyAsync();
        _ = LoadVersionsAsync();
        if (CurrentAuth == AuthMode.ElyBy && _ely.Account is { } savedEly)
            _ = LoadPlayerHeadAsync(savedEly.Uuid, savedEly.Username);
        else if (CurrentAuth == AuthMode.Microsoft)
        {
            if (IsMicrosoftSignedIn) PlayerHeadImage = CreateDefaultPlayerHead();
            _ = RestoreMicrosoftAsync();
        }
        _ = RefreshNewsAsync();
    }

    // ---------- Thay đổi cài đặt ----------

    partial void OnPlayerNameChanged(string value)
    {
        if (_loading) return;
        _config.PlayerName = value;
        _config.Save();
    }

    partial void OnAuthLabelChanged(string value)
    {
        if (_loading) return;
        _config.AuthMode = CurrentAuth;
        _config.Save();
        ClearPlayerHead();

        if (CurrentAuth == AuthMode.Microsoft)
            _ = RestoreMicrosoftAsync();
        else if (CurrentAuth == AuthMode.ElyBy && _ely.Account is { } account)
            _ = LoadPlayerHeadAsync(account.Uuid, account.Username);
        else
            ClearPlayerHead();
    }

    partial void OnSelectedInstanceChanged(Instance? value)
    {
        if (!_loading && value != null)
        {
            _config.LastInstanceId = value.Id;
            _config.Save();
        }
        ApplyFilter();
        SyncLoaderSelection(value);
        RefreshModCompat();
        OnPropertyChanged(nameof(ModTargetText));
    }

    partial void OnLoaderTypeLabelChanged(string value)
    {
        if (_syncingLoader) return;
        _ = RefreshLoaderVersionsAsync();
    }

    partial void OnGlobalJavaLabelChanged(string value)
    {
        if (_loading) return;
        var i = Array.IndexOf(Instance.JavaSourceLabels, value);
        if (i > 0)
        {
            _config.JavaSource = (JavaSourceKind)i;
            _config.Save();
        }
    }

    partial void OnDefaultRamGbChanged(int value)
    {
        if (_loading) return;
        _config.DefaultRamMb = value * 1024;
        _config.Save();
    }

    partial void OnRustGraphicsModeLabelChanged(string value) => SaveRustGraphicsSettings();
    partial void OnRustAlternativeArgsChanged(string value) => SaveRustGraphicsSettings();
    partial void OnRustAlternativeEnvChanged(string value) => SaveRustGraphicsSettings();

    private void SaveRustGraphicsSettings()
    {
        if (_loading) return;
        _config.RustGraphicsSettings ??= new RustGraphicsSettings();
        var mode = Array.IndexOf(RustGraphicsModeLabels, RustGraphicsModeLabel);
        if (mode >= 0) _config.RustGraphicsSettings.Mode = (GraphicsMode)mode;
        _config.RustGraphicsSettings.AlternativeArgs = RustAlternativeArgs ?? "";
        _config.RustGraphicsSettings.AlternativeEnv = RustAlternativeEnv ?? "";
        _config.Save();
    }

    partial void OnHideOnPlayChanged(bool value)
    {
        if (_loading) return;
        _config.HideLauncherWhilePlaying = value;
        _config.Save();
    }

    partial void OnShowReleaseChanged(bool value) => ApplyFilter();
    partial void OnShowSnapshotChanged(bool value) => ApplyFilter();
    partial void OnShowBetaChanged(bool value) => ApplyFilter();
    partial void OnShowAlphaChanged(bool value) => ApplyFilter();

    // ---------- Tin tức từ KittyDy0 Portal ----------

    [RelayCommand]
    private async Task RefreshNewsAsync()
    {
        if (IsNewsLoading) return;

        IsNewsLoading = true;
        NewsStatus = "Đang tải sự kiện và cập nhật từ kittydy0.online...";
        try
        {
            var feed = await _newsService.LoadAsync();
            PortalEvents.Clear();
            foreach (var item in feed.Events) PortalEvents.Add(item);
            PortalUpdates.Clear();
            foreach (var item in feed.Updates) PortalUpdates.Add(item);

            HasPortalEvents = PortalEvents.Count > 0;
            HasPortalUpdates = PortalUpdates.Count > 0;
            NoPortalEvents = !HasPortalEvents;
            NoPortalUpdates = !HasPortalUpdates;
            NewsStatus = string.IsNullOrWhiteSpace(feed.StatusMessage)
                ? $"Đã đồng bộ lúc {DateTime.Now:HH:mm:ss} · {PortalEvents.Count} sự kiện · {PortalUpdates.Count} cập nhật."
                : PortalEvents.Count + PortalUpdates.Count > 0
                    ? $"Đã tải một phần lúc {DateTime.Now:HH:mm:ss}. {feed.StatusMessage}"
                    : $"Không tải được tin tức KittyDy0. {feed.StatusMessage}";
        }
        catch (Exception ex)
        {
            AppendLog("Không tải được tin tức KittyDy0: " + ex.Message);
            NewsStatus = "Không kết nối được API KittyDy0. Kiểm tra mạng rồi bấm Làm mới.";
            HasPortalEvents = PortalEvents.Count > 0;
            HasPortalUpdates = PortalUpdates.Count > 0;
            NoPortalEvents = !HasPortalEvents;
            NoPortalUpdates = !HasPortalUpdates;
        }
        finally
        {
            IsNewsLoading = false;
        }
    }

    // ---------- Danh sách phiên bản ----------

    private async Task LoadVersionsAsync()
    {
        var src = await _catalog.LoadAsync();
        if (!IsBusy && !IsGameRunning)
        {
            StatusText = src switch
            {
                CatalogSource.Cache => "Không có mạng, dùng danh sách phiên bản đã lưu.",
                CatalogSource.BuiltIn => "Không tải được danh sách phiên bản, đang dùng danh sách tạm.",
                _ => "Sẵn sàng"
            };
        }
        foreach (var i in Instances)
            i.IsInstalled = i.IsSunrise ? File.Exists(i.SunriseLauncherPath) : VersionCatalog.IsInstalled(i.VersionId);
        ApplyFilter();
    }

    /// <summary>Lọc theo loại đã bật (mới nhất → cổ nhất), luôn giữ phiên bản của instance đang chọn trong danh sách.</summary>
    private void ApplyFilter()
    {
        var ids = _catalog.All.Where(v => v.Type switch
        {
            "release" => ShowRelease,
            "snapshot" => ShowSnapshot,
            "old_beta" => ShowBeta,
            "old_alpha" => ShowAlpha,
            _ => false
        }).Select(v => v.Id).ToList();

        var cur = SelectedInstance?.VersionId;
        if (!string.IsNullOrEmpty(cur) && !ids.Contains(cur)) ids.Insert(0, cur);

        Versions.Clear();
        foreach (var id in ids) Versions.Add(id);

        VersionInfo = $"{ids.Count} phiên bản";
        OnPropertyChanged(nameof(EditVersion));
    }

    // ---------- Instance ----------

    private void AddInstance(Instance inst)
    {
        if (inst.IsSunrise)
        {
            if (SunriseService.FindLauncher(inst.SunriseLauncherPath) is { } sunrisePath)
                inst.SunriseLauncherPath = sunrisePath;
            if (string.IsNullOrWhiteSpace(inst.SunriseProfileName))
                inst.SunriseProfileName = $"KittyDy0-{inst.Id}";
        }
        inst.IsInstalled = inst.IsSunrise ? File.Exists(inst.SunriseLauncherPath) : VersionCatalog.IsInstalled(inst.VersionId);
        inst.PropertyChanged += OnInstanceChanged;
        Instances.Add(inst);
    }

    private void OnInstanceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Instance.VersionId) or nameof(Instance.LoaderType) or nameof(Instance.LoaderVersion))
        {
            OnPropertyChanged(nameof(ModTargetText));
            RefreshModCompat();
        }

        if (_loading || sender is not Instance inst) return;

        switch (e.PropertyName)
        {
            case nameof(Instance.IsInstalled):
            case nameof(Instance.InstalledText):
            case nameof(Instance.JavaSourceLabel):
            case nameof(Instance.RamGb):
            case nameof(Instance.IsCustomJava):
            case nameof(Instance.HasLoader):
            case nameof(Instance.LoaderLabel):
            case nameof(Instance.LoaderBadge):
            case nameof(Instance.IsSunrise):
            case nameof(Instance.IsJava):
            case nameof(Instance.EngineBadge):
                return; // thuộc tính phụ, không cần lưu
            case nameof(Instance.Engine):
            case nameof(Instance.SunriseLauncherPath):
                inst.IsInstalled = inst.IsSunrise
                    ? File.Exists(inst.SunriseLauncherPath)
                    : VersionCatalog.IsInstalled(inst.VersionId);
                break;
            case nameof(Instance.VersionId):
                if (!inst.IsSunrise) inst.IsInstalled = VersionCatalog.IsInstalled(inst.VersionId);
                break;
        }

        _dirty.Add(inst);
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void FlushSave()
    {
        _saveTimer.Stop();
        foreach (var i in _dirty.ToList())
        {
            try { InstanceStore.Save(i); } catch { /* bỏ qua lỗi ghi */ }
        }
        _dirty.Clear();
    }

    [RelayCommand]
    private void NewInstance()
    {
        var latest = _catalog.All.FirstOrDefault(v => v.Type == "release")?.Id ?? "1.21.4";
        var inst = new Instance
        {
            Name = $"Instance {Instances.Count + 1}",
            VersionId = latest,
            RamMb = _config.DefaultRamMb
        };
        InstanceStore.Save(inst);
        AddInstance(inst);
        SelectedInstance = inst;
    }

    [RelayCommand]
    private async Task NewSunriseInstanceAsync()
    {
        if (IsBusy || IsGameRunning) return;

        var inst = new Instance
        {
            Name = $"Minecraft Rust {Instances.Count(x => x.IsSunrise) + 1}",
            Engine = "sunrise",
            VersionId = "26.3",
            RamMb = _config.DefaultRamMb,
            SunriseLauncherPath = SunriseService.FindLauncher() ?? "",
            RustDataIsolated = true
        };
        inst.SunriseProfileName = $"KittyDy0-{inst.Id}";
        InstanceStore.Save(inst);
        AddInstance(inst);
        SelectedInstance = inst;

        IsBusy = true;
        Progress = 0;
        _cts = new CancellationTokenSource();
        try
        {
            StatusText = "Đã tạo instance Rust. Đang cài Minecraft Java 26.3 vào thư mục riêng...";
            AppendLog($"[Rust] Instance mới dùng thư mục dữ liệu riêng: {inst.Dir}");
            await _runner.InstallVersionAsync(inst, "26.3", Report, _cts.Token);
            Progress = 100;
            StatusText = "Minecraft Java 26.3 đã cài trong instance Rust. Bấm Tải & chơi để chuẩn bị engine.";
        }
        catch (OperationCanceledException)
        {
            StatusText = "Đã hủy tải Minecraft 26.3. Instance vẫn còn; bấm Tải & chơi để thử cài lại.";
        }
        catch (Exception ex)
        {
            AppendLog("[Rust] Không cài được Minecraft 26.3 khi tạo instance: " + ex);
            StatusText = "Instance đã tạo nhưng chưa tải đủ Minecraft 26.3: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private async Task InstallSunriseLauncherAsync()
    {
        if (IsBusy || IsGameRunning) return;
        IsBusy = true;
        Progress = 0;
        _cts = new CancellationTokenSource();
        try
        {
            SunriseStatus = "Đang tải Sunrise portable vào thư mục KittyDy0...";
            var path = await _sunriseService.DownloadPortableLauncherAsync(AppendLog, _cts.Token);
            IsSunriseLauncherInstalled = true;
            if (SelectedInstance?.IsSunrise == true)
            {
                SelectedInstance.SunriseLauncherPath = path;
                FlushSave();
                await RefreshSunriseBuildsCoreAsync(SelectedInstance, _cts.Token);
            }
            StatusText = "Đã tải Sunrise portable. Không có bộ cài riêng trong Windows; đang mở để bạn đăng nhập Microsoft.";
            SunriseStatus = "Sunrise portable đã sẵn sàng trong thư mục KittyDy0. Đăng nhập Microsoft sở hữu Minecraft Java Edition để tải build.";
            _sunriseService.OpenOfficialLauncher(path);
            Progress = 100;
        }
        catch (OperationCanceledException)
        {
            StatusText = "Đã hủy tải Sunrise portable.";
        }
        catch (Exception ex)
        {
            AppendLog("Tải Sunrise portable thất bại: " + ex);
            StatusText = "Không tải được Sunrise portable: " + ex.Message;
            SunriseStatus = "Tải Sunrise portable thất bại. Xem tab Nhật ký.";
        }
        finally
        {
            IsBusy = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private void OpenSunriseLauncher()
    {
        var inst = SelectedInstance;
        var path = SunriseService.FindLauncher(inst?.SunriseLauncherPath);
        if (path == null)
        {
            IsSunriseLauncherInstalled = false;
            StatusText = "Chưa có Sunrise portable. Bấm Tải Sunrise vào KittyDy0 trước.";
            return;
        }

        if (inst?.IsSunrise == true)
        {
            inst.SunriseLauncherPath = path;
            inst.IsInstalled = true;
            _dirty.Add(inst);
            FlushSave();
        }

        try
        {
            _sunriseService.OpenOfficialLauncher(path);
            StatusText = "Đã mở Sunrise. Hãy đăng nhập Microsoft trong Sunrise; tài khoản phải sở hữu Minecraft Java Edition.";
        }
        catch (Exception ex)
        {
            StatusText = "Không mở được Sunrise Launcher: " + ex.Message;
        }
    }

    [RelayCommand]
    private async Task RefreshSunriseBuildsAsync()
    {
        await RefreshSunriseBuildsCoreAsync(SelectedInstance, CancellationToken.None);
    }

    private async Task RefreshSunriseBuildsCoreAsync(Instance? inst, CancellationToken ct)
    {
        if (inst?.IsSunrise != true) return;
        var stamp = ++_sunriseBuildLoadStamp;
        var path = SunriseService.FindLauncher(inst.SunriseLauncherPath);
        if (path == null)
        {
            IsSunriseLauncherInstalled = false;
            SunriseBuilds.Clear();
            FilteredSunriseBuilds.Clear();
            SelectedSunriseBuild = null;
            SunriseStatus = "Chưa có engine Sunrise portable. Bấm Tải Sunrise vào KittyDy0 một lần để tiếp tục.";
            return;
        }

        inst.SunriseLauncherPath = path;
        inst.IsInstalled = true;
        IsSunriseLauncherInstalled = true;
        SunriseStatus = "Đang lấy Stable / Nightly / Dev từ Sunrise...";
        try
        {
            var builds = await _sunriseService.GetBuildsAsync(path, ct);
            if (stamp != _sunriseBuildLoadStamp || !ReferenceEquals(SelectedInstance, inst)) return;

            SunriseBuilds.Clear();
            foreach (var item in builds) SunriseBuilds.Add(item);
            FilterSunriseBuilds();
            SunriseStatus = builds.Count == 0
                ? "Sunrise chưa phát hành build Windows nào có thể cài."
                : $"Đã lấy {builds.Count} build Windows từ sunrise-org/sunrise.";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (stamp != _sunriseBuildLoadStamp) return;
            AppendLog("Không tải được danh sách Sunrise: " + ex.Message);
            SunriseStatus = "Không lấy được danh sách build từ Sunrise. Kiểm tra mạng hoặc thử làm mới.";
        }
    }

    partial void OnSelectedSunriseChannelChanged(string value) => FilterSunriseBuilds();

    partial void OnSelectedSunriseBuildChanged(SunriseBuildOption? value)
    {
        // Chọn trong ComboBox chỉ là lựa chọn tạm. SunriseBuildTag chỉ đổi sau khi
        // người dùng bấm Cài, tránh đổi profile khi họ chỉ đang lọc kênh phát hành.
        InstallSunriseBuildCommand.NotifyCanExecuteChanged();
    }

    private void FilterSunriseBuilds()
    {
        var inst = SelectedInstance;
        var remembered = inst?.SunriseBuildTag ?? "";
        var items = SunriseBuilds.Where(x =>
            SelectedSunriseChannel == "Tất cả" ||
            string.Equals(x.Channel, SelectedSunriseChannel, StringComparison.OrdinalIgnoreCase)).ToList();

        FilteredSunriseBuilds.Clear();
        foreach (var item in items) FilteredSunriseBuilds.Add(item);

        var selected = string.IsNullOrWhiteSpace(remembered)
            ? items.FirstOrDefault()
            : items.FirstOrDefault(x => x.Tag == remembered);
        SelectedSunriseBuild = selected;
        // Không tự pin instance khi người dùng đổi bộ lọc. Build chỉ được lưu sau lệnh Cài.
    }

    private bool CanInstallSunriseBuild() =>
        !IsBusy && !IsGameRunning && SelectedInstance?.IsSunrise == true &&
        IsSunriseLauncherInstalled && SelectedSunriseBuild != null &&
        !string.IsNullOrWhiteSpace(SelectedInstance.SunriseProfileName);

    [RelayCommand(CanExecute = nameof(CanInstallSunriseBuild))]
    private async Task InstallSunriseBuildAsync()
    {
        var inst = SelectedInstance;
        var build = SelectedSunriseBuild;
        if (inst?.IsSunrise != true || build == null) return;

        var path = SunriseService.FindLauncher(inst.SunriseLauncherPath);
        if (path == null)
        {
            IsSunriseLauncherInstalled = false;
            StatusText = "Chưa có Sunrise portable. Bấm Tải Sunrise vào KittyDy0 trước.";
            return;
        }

        inst.SunriseLauncherPath = path;
        inst.SunriseBuildTag = build.Tag;
        if (string.IsNullOrWhiteSpace(inst.SunriseProfileName))
            inst.SunriseProfileName = $"KittyDy0-{inst.Id}";
        FlushSave();

        IsBusy = true;
        Progress = 0;
        _cts = new CancellationTokenSource();
        try
        {
            SunriseStatus = $"Đang cài {build.Channel}: {build.Tag}...";
            await _sunriseService.InstallAndSelectBuildAsync(
                path, build.Tag, inst.SunriseProfileName, AppendLog, ShowSunriseVerificationCode, _cts.Token);

            inst.LastPlayed = DateTime.Now;
            inst.IsInstalled = true;
            _dirty.Add(inst);
            FlushSave();
            await RefreshSunriseBuildsCoreAsync(inst, _cts.Token);
            StatusText = $"Đã cài và ghim Sunrise {build.Tag} vào profile riêng của instance {inst.Name}.";
            SunriseStatus = $"Đã cài {build.Channel} · {build.Tag}. Có thể bấm CHƠI.";
            Progress = 100;
        }
        catch (OperationCanceledException)
        {
            StatusText = "Đã hủy cài build Sunrise.";
        }
        catch (Exception ex)
        {
            AppendLog("Cài build Sunrise thất bại: " + ex);
            var message = ex.Message;
            if (Regex.IsMatch(message, "sign.?in|account|Microsoft|ownership|Minecraft Java", RegexOptions.IgnoreCase))
                message += " — Mở Sunrise Launcher, đăng nhập tài khoản Microsoft sở hữu Minecraft Java Edition rồi thử lại.";
            StatusText = "Không cài được build Sunrise: " + message;
            SunriseStatus = "Cài build thất bại. Xem tab Nhật ký.";
        }
        finally
        {
            IsBusy = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private void DuplicateInstance()
    {
        if (SelectedInstance == null) return;
        FlushSave();
        try
        {
            var copy = InstanceStore.Duplicate(SelectedInstance);
            AddInstance(copy);
            SelectedInstance = copy;
        }
        catch (Exception ex)
        {
            StatusText = "Không nhân bản được: " + ex.Message;
        }
    }

    [RelayCommand]
    private void DeleteInstance()
    {
        var inst = SelectedInstance;
        if (inst == null) return;
        if (IsGameRunning)
        {
            StatusText = "Hãy tắt game trước khi xóa instance.";
            return;
        }

        var ask = MessageBox.Show(
            $"Xóa instance \"{inst.Name}\" cùng toàn bộ dữ liệu (world, mod, cài đặt) của nó?\nKhông thể khôi phục.",
            "Xác nhận xóa", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (ask != MessageBoxResult.Yes) return;

        try
        {
            _dirty.Remove(inst);
            InstanceStore.Delete(inst);
        }
        catch (Exception ex)
        {
            StatusText = "Không xóa được: " + ex.Message;
            return;
        }

        inst.PropertyChanged -= OnInstanceChanged;
        Instances.Remove(inst);
        SelectedInstance = Instances.FirstOrDefault();
    }

    [RelayCommand]
    private void OpenInstanceFolder()
    {
        if (SelectedInstance == null) return;
        var dir = Path.Combine(InstanceStore.GetInstanceDir(SelectedInstance), "minecraft");
        Directory.CreateDirectory(dir);
        OpenFolder(dir);
    }

    [RelayCommand]
    private void RenameInstanceFolder()
    {
        var inst = SelectedInstance;
        if (inst == null) return;
        if (IsGameRunning)
        {
            StatusText = "Hãy đóng game trước khi đổi tên thư mục instance.";
            return;
        }

        InstanceStore.RenameFolder(inst, AppendLog, _config, out var message);
        StatusText = message;
    }

    [RelayCommand]
    private void BrowseJava()
    {
        if (SelectedInstance == null) return;
        var dlg = new OpenFileDialog
        {
            Title = "Chọn java.exe",
            Filter = "Java (java.exe;javaw.exe)|java.exe;javaw.exe|Tất cả file|*.*"
        };
        if (dlg.ShowDialog() == true) SelectedInstance.JavaPath = dlg.FileName;
    }

    [RelayCommand] private void OpenDataFolder() => OpenFolder(AppPaths.Root);

    [RelayCommand]
    private void OpenJavaFolder()
    {
        Directory.CreateDirectory(AppPaths.Java);
        OpenFolder(AppPaths.Java);
    }

    private static void OpenFolder(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true }); }
        catch { /* bỏ qua */ }
    }

    // ---------- Chạy game ----------

    private bool CanPlay() => !IsBusy && SelectedInstance != null &&
        (SelectedInstance.IsSunrise || !IsAuthBusy);

    [RelayCommand(CanExecute = nameof(CanPlay))]
    private async Task PlayAsync()
    {
        var inst = SelectedInstance;
        if (IsBusy || inst == null) return;

        PruneExitedGames();
        if (_games.Count > 0)
        {
            var prompt =
                $"Hiện có {_games.Count} Minecraft đang chạy.\n\nBạn có muốn mở thêm một Minecraft không?";
            var owner = Application.Current?.MainWindow;
            var answer = owner == null
                ? MessageBox.Show(prompt, "Mở thêm Minecraft", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No)
                : MessageBox.Show(owner, prompt, "Mở thêm Minecraft", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
            {
                StatusText = "Đã hủy mở thêm Minecraft. Game đang chạy vẫn được giữ nguyên.";
                return;
            }
            AppendLog($"[Launcher] Người dùng xác nhận mở thêm Minecraft. Đang chạy {_games.Count} game trước đó.");
        }

        // Minecraft Rust dùng cùng lựa chọn tài khoản Microsoft/Offline của KittyDy0.
        if (inst.IsSunrise)
        {
            await StartSunriseGameAsync(inst);
            return;
        }

        var name = PlayerName.Trim();
        if (CurrentAuth == AuthMode.Offline && !Regex.IsMatch(name, "^[A-Za-z0-9_]{3,16}$"))
        {
            StatusText = "Tên người chơi phải dài 3–16 ký tự: chữ, số hoặc dấu gạch dưới.";
            return;
        }

        FlushSave();
        IsBusy = true;
        Progress = 0;
        _cts = new CancellationTokenSource();
        try
        {
            var (session, extraJvm) = await ResolveSessionAsync(name, _cts.Token);
            AppendLog($"=== Chạy {inst.Name} ({inst.VersionId}) với tên {session.Username} [{AuthLabel}] ===");
            var proc = await _runner.LaunchAsync(inst, session, extraJvm, _config, Report, _cts.Token);

            inst.LastPlayed = DateTime.Now;
            inst.IsInstalled = true;
            _dirty.Add(inst);
            FlushSave();

            Progress = 100;
            StatusText = "Game đang chạy...";
            TrackGameProcess(proc);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Đã hủy.";
        }
        catch (Exception ex)
        {
            AppendLog("LỖI: " + ex);
            StatusText = "Lỗi: " + ex.Message + " (xem tab Nhật ký)";
        }
        finally
        {
            IsBusy = false;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private async Task StartSunriseGameAsync(Instance inst)
    {
        if (IsBusy) return;

        IsBusy = true;
        Progress = 0;
        _cts = new CancellationTokenSource();
        var offlineName = PlayerName.Trim();
        MSession? microsoftSession = null;
        GraphicsMode? selectedGraphicsMode = null;
        var rustPreparationStarted = false;
        var retryRustAfterCleanup = false;
        try
        {

            // Tránh lỗi ngay lần chạy đầu nếu người chơi chưa nhập tên Offline.
            // "Player" là tên hợp lệ theo quy tắc Minecraft và được lưu lại vào cấu hình.
            if (CurrentAuth == AuthMode.Offline && offlineName.Length == 0)
            {
                offlineName = "Player";
                PlayerName = offlineName;
            }

            if (CurrentAuth == AuthMode.Offline &&
                !Regex.IsMatch(offlineName, "^[A-Za-z0-9_]{3,16}$"))
                throw new InvalidOperationException("Tên Offline phải dài 3–16 ký tự: chữ, số hoặc dấu gạch dưới.");

            // Show the graphics chooser before login refresh, Vulkan probing or Rust setup.
            // The selected value applies only to this play session; it does not overwrite config.json.
            _config.RustGraphicsSettings ??= new RustGraphicsSettings();
            var savedGraphicsMode = _config.RustGraphicsSettings.Mode;
            selectedGraphicsMode = GraphicsModePickerWindow.Choose(
                Application.Current?.MainWindow, savedGraphicsMode);
            if (!selectedGraphicsMode.HasValue)
            {
                StatusText = "Đã hủy chọn API đồ họa. Chưa khởi chạy game.";
                SunriseStatus = "Bạn có thể bấm Tải & chơi để chọn lại API đồ họa.";
                return;
            }

            AppendLog($"[Rust] API đồ họa được chọn cho lần chạy này: {selectedGraphicsMode.Value}.");

            // Keep the complete Mojang client installation inside the Rust instance.
            // New instances install it during creation; this also repairs older or
            // interrupted installs automatically when the player retries.
            if (!GameRunner.IsVersionInstalled(inst, "26.3"))
            {
                SunriseStatus = "Đang cài Minecraft Java 26.3 vào thư mục instance...";
                StatusText = "Đang tải Minecraft Java 26.3...";
                await _runner.InstallVersionAsync(inst, "26.3", Report, _cts.Token);
            }

            var graphicsSettings = _config.RustGraphicsSettings!;
            var requestedMode = selectedGraphicsMode!.Value;
            var hasAlternativeConfig =
                !string.IsNullOrWhiteSpace(graphicsSettings.AlternativeArgs) ||
                !string.IsNullOrWhiteSpace(graphicsSettings.AlternativeEnv);
            var vulkanAvailable = VulkanProbe.IsAvailable(out var vulkanReason);
            var effectiveMode = requestedMode;

            if (requestedMode == GraphicsMode.Auto)
            {
                effectiveMode = vulkanAvailable
                    ? GraphicsMode.Vulkan
                    : hasAlternativeConfig ? GraphicsMode.Alternative : GraphicsMode.Vanilla;

                AppendLog(vulkanAvailable
                    ? $"[Rust] Graphics Auto: Vulkan khả dụng. {vulkanReason}"
                    : hasAlternativeConfig
                        ? $"[Rust] Graphics Auto: Vulkan không khả dụng ({vulkanReason}); chuyển sang Alternative."
                        : $"[Rust] Graphics Auto: Vulkan không khả dụng ({vulkanReason}); không có AlternativeArgs/Env, chuyển sang Minecraft thường.");
            }
            else
            {
                AppendLog($"[Rust] Graphics mode được chọn: {requestedMode}. Vulkan probe: {vulkanReason}");
            }

            if (requestedMode == GraphicsMode.Vulkan && !vulkanAvailable)
            {
                // Explicit Vulkan is a user override: warn, but do not block the launch.
                AppendLog($"[Rust] CẢNH BÁO: đã ép Vulkan nhưng probe không tìm thấy Vulkan ({vulkanReason}). Tiếp tục thử khởi chạy Sunrise.");
            }

            if (effectiveMode == GraphicsMode.Vanilla)
            {
                if (CurrentAuth == AuthMode.Microsoft)
                {
                    if (_ms == null)
                        throw new AuthException("Đăng nhập Microsoft không khả dụng. Xem tab Nhật ký.");
                    SunriseStatus = "Đang làm mới phiên Microsoft từ tài khoản KittyDy0...";
                    var resolved = await ResolveSessionAsync(offlineName, _cts.Token);
                    microsoftSession = resolved.Session;
                    offlineName = microsoftSession.Username ?? offlineName;
                }

                AppendLog("[Rust] Đang chạy Minecraft Java thường bằng GameRunner thay cho Horizon.");
                SunriseStatus = requestedMode == GraphicsMode.Auto
                    ? "Vulkan không khả dụng và chưa cấu hình Alternative. Đang chạy Minecraft Java 26.3..."
                    : "Đã chọn Minecraft thường. Đang chạy Minecraft Java 26.3...";
                StatusText = "Đang chuẩn bị Minecraft Java thường...";

                MSession vanillaSession;
                string? vanillaExtraJvm = null;
                if (microsoftSession != null)
                {
                    vanillaSession = microsoftSession;
                }
                else
                {
                    // StartSunriseGameAsync updates WPF-bound properties after this await.
                    // Keep the WPF SynchronizationContext so setters/RelayCommand notifications
                    // remain on the UI thread.
                    (vanillaSession, vanillaExtraJvm) =
                        await ResolveSessionAsync(offlineName, _cts.Token);
                }

                // The System resolver now falls back in order: existing KittyDy0-managed
                // Java with the exact major, then Microsoft OpenJDK. This override is local
                // to this fallback launch and does not edit the saved Java preference.
                AppendLog("[Rust] Fallback Minecraft thường: ưu tiên Java hệ thống; nếu thiếu sẽ dùng Java đã tải trong KittyDy0, rồi Microsoft OpenJDK.");
                // GameRunner performs background work internally; this outer await must
                // resume on the UI thread because the following code updates ObservableObject state.
                var vanillaProcess = await _runner.LaunchAsync(
                    inst, vanillaSession, vanillaExtraJvm, _config, Report, _cts.Token,
                    javaSourceOverride: JavaSourceKind.System);

                inst.LastPlayed = DateTime.Now;
                inst.IsInstalled = true;
                _dirty.Add(inst);
                FlushSave();

                Progress = 100;
                StatusText = "Minecraft Java thường đang chạy (dự phòng đồ họa Rust).";
                SunriseStatus = "Đang chơi Minecraft Java thường · phiên bản " + inst.VersionId;
                TrackGameProcess(vanillaProcess);
                return;
            }

            // The official Sunrise desktop launcher requires an owned Microsoft
            // account. Offline Rust play uses the bundled headless Horizon CLI,
            // which consumes KittyDy0's selected offline name directly.
            if (CurrentAuth is AuthMode.Offline or AuthMode.ElyBy)
            {
                rustPreparationStarted = true;
                var rustPlayerName = offlineName;
                var usesElyName = CurrentAuth == AuthMode.ElyBy;
                if (usesElyName)
                {
                    rustPlayerName = _ely.Account?.Username ?? "";
                    if (string.IsNullOrWhiteSpace(rustPlayerName))
                        throw new AuthException("Chưa đăng nhập Ely.by. Vào tab Tài khoản để đăng nhập trước khi chạy Rust.");
                    if (!Regex.IsMatch(rustPlayerName, "^[A-Za-z0-9_]{3,16}$"))
                        throw new AuthException("Tên Ely.by phải dài 3–16 ký tự, chỉ dùng chữ, số hoặc dấu gạch dưới để chạy Rust Offline.");
                    AppendLog($"[Rust] Dùng tên Ely.by {rustPlayerName} làm tên Offline cho Horizon. Token Ely.by không được chuyển vào game Rust.");
                }

                SunriseStatus = usesElyName
                    ? "Đang chuẩn bị Horizon Rust bằng tên Ely.by ở chế độ Offline..."
                    : "Đang chuẩn bị Horizon Rust cho tài khoản Offline...";
                var buildTag = await _horizonRustService.EnsureReadyAsync(
                    instance: inst,
                    playerName: rustPlayerName,
                    microsoft: false,
                    log: AppendLog,
                    status: message => Ui(() => SunriseStatus = message),
                    alternativeArgs: effectiveMode == GraphicsMode.Alternative
                        ? graphicsSettings.AlternativeArgs
                        : null,
                    ct: _cts.Token);
                inst.SunriseBuildTag = buildTag;
                inst.IsInstalled = true;
                FlushSave();
                Progress = 90;
                AppendLog($"=== Chạy Minecraft Rust {buildTag} · Offline ===");
                var offlineProcess = _horizonRustService.StartGame(
                    instance: inst,
                    offlineName: rustPlayerName,
                    microsoftSession: null,
                    graphicsSettings: graphicsSettings,
                    useAlternative: effectiveMode == GraphicsMode.Alternative,
                    log: AppendLog);
                inst.LastPlayed = DateTime.Now;
                _dirty.Add(inst);
                FlushSave();
                Progress = 100;
                StatusText = usesElyName
                    ? $"Minecraft Rust {buildTag} đang chạy bằng tên Ely.by ở chế độ Offline."
                    : $"Minecraft Rust {buildTag} đang chạy Offline.";
                SunriseStatus = usesElyName
                    ? $"Đang chơi · {buildTag} · Ely.by Offline"
                    : $"Đang chơi · {buildTag} · Offline";
                TrackGameProcess(offlineProcess);
                return;
            }

            SunriseStatus = "Đang kiểm tra engine Minecraft Rust...";
            StatusText = "Đang chuẩn bị Minecraft Rust...";
            rustPreparationStarted = true;
            if (string.IsNullOrWhiteSpace(inst.SunriseProfileName))
                inst.SunriseProfileName = $"KittyDy0-{inst.Id}";

            // Sunrise downloads its official portable launcher on a clean machine.
            // Sunrise manages its own Microsoft sign-in and game resources.
            var path = SunriseService.FindManagedLauncher();
            if (path == null)
            {
                SunriseStatus = "Đang tải Sunrise portable chính thức...";
                path = await _sunriseService.DownloadPortableLauncherAsync(AppendLog, _cts.Token);
            }

            inst.SunriseLauncherPath = path;
            IsSunriseLauncherInstalled = true;
            var account = await _sunriseService.GetAccountStatusAsync(path, _cts.Token);
            if (!account.OwnsMinecraftJava)
            {
                if (!account.SignInConfigured)
                    throw new InvalidOperationException("Sunrise chưa được cấu hình đăng nhập Microsoft. Hãy cập nhật Sunrise portable.");
                SunriseStatus = "Cần đăng nhập Microsoft trong Sunrise...";
                await _sunriseService.SignInAsync(path, ShowSunriseVerificationCode, AppendLog, _cts.Token);
                account = await _sunriseService.GetAccountStatusAsync(path, _cts.Token);
                if (!account.OwnsMinecraftJava)
                    throw new InvalidOperationException("Tài khoản Sunrise chưa được xác nhận sở hữu Minecraft Java.");
            }

            var builds = await _sunriseService.GetBuildsAsync(path, _cts.Token);
            var build = builds.FirstOrDefault(b => string.Equals(b.Tag, inst.SunriseBuildTag, StringComparison.OrdinalIgnoreCase))
                ?? builds.FirstOrDefault(b => b.Channel == "Stable" && b.IsAvailable)
                ?? builds.FirstOrDefault(b => b.IsAvailable)
                ?? throw new InvalidOperationException("Không tìm thấy build Sunrise cho Windows.");
            SunriseStatus = $"Đang tải và chuẩn bị Sunrise {build.Tag}...";
            await _sunriseService.InstallAndSelectBuildAsync(
                path, build.Tag, inst.SunriseProfileName, AppendLog, ShowSunriseVerificationCode, _cts.Token);
            inst.SunriseBuildTag = build.Tag;
            inst.IsInstalled = true;
            FlushSave();
            Progress = 90;
            SunriseStatus = "Đang mở Minecraft Rust...";
            AppendLog($"=== Chạy Minecraft Rust {build.Tag} ===");
            var process = _sunriseService.StartGame(path, inst.SunriseProfileName, AppendLog,
                effectiveMode == GraphicsMode.Alternative ? graphicsSettings : null);
            inst.LastPlayed = DateTime.Now;
            _dirty.Add(inst);
            FlushSave();

            Progress = 100;
            StatusText = $"Minecraft Rust {build.Tag} đang chạy.";
            SunriseStatus = $"Đang chơi · {build.Tag} · Sunrise";
            TrackGameProcess(process);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Đã hủy quá trình chuẩn bị hoặc khởi chạy Minecraft Rust.";
            SunriseStatus = "Đã hủy. Bạn có thể bấm Tải & chơi để tiếp tục.";
        }
        catch (Exception ex)
        {
            AppendLog("Không thể chuẩn bị/chạy Minecraft Rust: " + ex);
            StatusText = "Không thể chạy Minecraft Rust: " + ex.Message;
            SunriseStatus = ex.Message;
            Progress = 0;

            // Retrying Horizon cannot repair missing prerequisites. Explain which
            // setup step failed instead of asking the user to repeat the same action.
            var missingGameFiles =
                ex.Message.Contains("Minecraft Java Edition 26.3", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("missing: no versions/26.3", StringComparison.OrdinalIgnoreCase);
            var missingJdk =
                ex.Message.Contains("missing: no Java runtime found", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("Java 25", StringComparison.OrdinalIgnoreCase) ||
                ex.Message.Contains("JDK 25", StringComparison.OrdinalIgnoreCase);
            var missingRustPrerequisite = missingGameFiles || missingJdk;

            if (missingGameFiles)
            {
                MessageBox.Show(
                    "Sunrise CLI và Java 25 JDK đã sẵn sàng, nhưng máy chưa có đủ tệp Minecraft Java 26.3.\n\n" +
                    "Hãy mở Minecraft Launcher chính thức, đăng nhập tài khoản sở hữu Minecraft: Java Edition, " +
                    "cài Minecraft 26.3 và mở game một lần tới màn hình chính. Sau đó quay lại KittyDy0 và bấm Tải & chơi Rust.\n\n" +
                    "Không cần cài lại Sunrise CLI. Bấm thử lại trước khi cài Minecraft 26.3 sẽ tiếp tục báo cùng lỗi.",
                    "Cần cài Minecraft Java 26.3",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            else if (missingJdk)
            {
                MessageBox.Show(
                    "KittyDy0 chưa chuẩn bị được Microsoft OpenJDK 25. Hãy kiểm tra kết nối mạng và dung lượng ổ đĩa, " +
                    "sau đó bấm Tải & chơi Rust để launcher thử tải JDK lại.\n\n" +
                    "Minecraft Java 26.3 cần được cài riêng bằng Minecraft Launcher chính thức của tài khoản sở hữu game.",
                    "Chưa tải được Java 25 JDK",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            // Only offer alternatives after the launcher has actually started the
            // Rust engine preparation. Validation/authentication errors should remain
            // visible as errors rather than unexpectedly launching another game.
            if (rustPreparationStarted && !missingRustPrerequisite)
            {
                var choice = MessageBox.Show(
                    "KittyDy0 không thể cài đặt hoặc chuẩn bị Minecraft Rust/Horizon.\n\n" +
                    "Bạn muốn làm gì tiếp theo?\n\n" +
                    "CÓ: Vào thẳng Minecraft Java thường 26.3.\n" +
                    "KHÔNG: Thử cài đặt/chạy Rust lại.\n" +
                    "HỦY: Ở lại launcher.",
                    "Minecraft Rust chưa sẵn sàng",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Warning,
                    MessageBoxResult.Yes);

                if (choice == MessageBoxResult.Yes)
                {
                    try
                    {
                        await LaunchVanillaAfterRustFailureAsync(
                            inst, offlineName, microsoftSession, _cts?.Token ?? CancellationToken.None);
                    }
                    catch (OperationCanceledException)
                    {
                        StatusText = "Đã hủy chuyển sang Minecraft Java thường.";
                        SunriseStatus = "Đã hủy.";
                    }
                    catch (Exception fallbackError)
                    {
                        AppendLog("Không thể chuyển sang Minecraft Java thường 26.3: " + fallbackError);
                        StatusText = "Rust và Minecraft thường đều chưa chạy được: " + fallbackError.Message;
                        SunriseStatus = "Minecraft thường 26.3 cũng chưa khởi chạy được.";
                    }
                }
                else if (choice == MessageBoxResult.No)
                {
                    retryRustAfterCleanup = true;
                    StatusText = "Đang chuẩn bị thử lại Minecraft Rust...";
                    SunriseStatus = "Đang thử lại cài đặt/chuẩn bị Rust...";
                }
            }
        }
        finally
        {
            IsBusy = false;
            _cts?.Dispose();
            _cts = null;
        }

        // Restart only after the previous operation has released its busy flag and
        // CancellationTokenSource. Each failed retry asks again; it never loops silently.
        if (retryRustAfterCleanup)
            await StartSunriseGameAsync(inst);
    }

    /// <summary>
    /// Runs the standard Minecraft Java 26.3 instance after the user chooses Vanilla
    /// when Rust/Horizon cannot be installed or prepared. It shares the Rust instance's
    /// game directory but does not modify the saved Rust engine/profile settings.
    /// </summary>
    private async Task LaunchVanillaAfterRustFailureAsync(
        Instance rustInstance,
        string offlineName,
        MSession? microsoftSession,
        CancellationToken ct)
    {
        const string vanillaVersion = "26.3";
        AppendLog("[Rust] Người dùng chọn chuyển sang Minecraft Java thường 26.3.");

        MSession vanillaSession;
        string? vanillaExtraJvm = null;
        if (microsoftSession != null)
        {
            vanillaSession = microsoftSession;
        }
        else
        {
            (vanillaSession, vanillaExtraJvm) = await ResolveSessionAsync(offlineName, ct);
        }

        // Use a transient Java-engine view of the same instance ID so the fallback
        // uses the same per-instance game directory but does not overwrite Rust config.
        var vanillaInstance = new Instance
        {
            Id = rustInstance.Id,
            Name = rustInstance.Name + " (Minecraft thường)",
            Engine = "java",
            VersionId = vanillaVersion,
            RamMb = rustInstance.RamMb,
            JavaSource = JavaSourceKind.System,
            JavaPath = rustInstance.JavaPath,
            JvmArgs = rustInstance.JvmArgs,
            AutoJoin = rustInstance.AutoJoin
        };

        StatusText = "Đang chuyển sang Minecraft Java thường 26.3...";
        SunriseStatus = "Đang tải/kiểm tra Minecraft Java 26.3 và khởi chạy...";
        var vanillaProcess = await _runner.LaunchAsync(
            vanillaInstance, vanillaSession, vanillaExtraJvm, _config, Report, ct,
            javaSourceOverride: JavaSourceKind.System);

        rustInstance.LastPlayed = DateTime.Now;
        _dirty.Add(rustInstance);
        FlushSave();

        Progress = 100;
        StatusText = "Minecraft Java thường 26.3 đang chạy (thay thế Rust).";
        SunriseStatus = "Đang chơi Minecraft Java thường · phiên bản 26.3";
        TrackGameProcess(vanillaProcess);
    }

    /// <summary>
    /// Sunrise handles Microsoft OAuth and stores credentials itself. KittyDy0 only opens the
    /// official device page, copies the one-time code and displays it so a first-time user can
    /// finish sign-in without opening the separate Sunrise launcher window.
    /// </summary>
    private void ShowSunriseVerificationCode(string url, string code)
    {
        void ShowPrompt()
        {
            try { Clipboard.SetText(code); } catch { /* clipboard may be unavailable */ }
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                AppendLog("Không mở được trang xác nhận Microsoft: " + ex.Message);
            }

            MessageBox.Show(
                "KittyDy0 đã mở trang xác nhận Microsoft và sao chép mã đăng nhập vào clipboard.\n\n" +
                "Dán mã vào trang vừa mở, đăng nhập tài khoản sở hữu Minecraft: Java Edition rồi hoàn tất xác nhận.\n\n" +
                "Mã của bạn: " + code + "\n\n" +
                "Sau khi xác nhận, KittyDy0 sẽ tự tiếp tục tải tài nguyên và chạy game.",
                "Đăng nhập Microsoft cho Minecraft Rust",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
            ShowPrompt();
        else
            dispatcher.Invoke(ShowPrompt);
    }

    private void TrackGameProcess(Process process)
    {
        if (!_games.Add(process)) return;
        IsGameRunning = true;
        GameStateChanged?.Invoke(true);
        process.Exited += (_, _) => Ui(() => OnGameExited(process));
        if (process.HasExited) OnGameExited(process);
    }

    private void PruneExitedGames()
    {
        foreach (var process in _games.ToArray())
        {
            try
            {
                if (process.HasExited) OnGameExited(process);
            }
            catch
            {
                OnGameExited(process);
            }
        }
    }

    private void OnGameExited(Process p)
    {
        if (!_games.Remove(p)) return;
        var code = -1;
        try { code = p.ExitCode; } catch { }

        var exitHex = unchecked((uint)code);
        try { p.Dispose(); } catch { }
        IsGameRunning = _games.Count > 0;
        StatusText = code == 0
            ? (IsGameRunning ? $"Một Minecraft đã thoát. Còn {_games.Count} game đang chạy." : "Game đã thoát.")
            : $"Game thoát với mã {code} (uint {exitHex}, 0x{exitHex:X8}). Xem tab Nhật ký." +
              (IsGameRunning ? $" Còn {_games.Count} game đang chạy." : "");
        AppendLog($"=== Game đã thoát: ExitCode decimal {code}, uint {exitHex}, hex 0x{exitHex:X8} ===");
        if (exitHex == 0xC0000005)
        {
            var hint = "Access Violation (0xC0000005): thử Graphics Auto/Alternative/Vanilla, cập nhật driver GPU/Vulkan, " +
                       "tắt overlay và kiểm tra AlternativeArgs/AlternativeEnv.";
            AppendLog("[Rust] GỢI Ý: " + hint);
            StatusText += " Có thể liên quan driver đồ họa hoặc overlay.";
            SunriseStatus = hint;
        }
        GameStateChanged?.Invoke(IsGameRunning);
    }

    private bool CanStop() => IsBusy || _games.Count > 0;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop()
    {
        if (IsBusy)
        {
            _cts?.Cancel();
            return;
        }

        foreach (var process in _games.ToArray())
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch { }
        }
    }

    // ---------- Mod loader ----------

    /// <summary>Đưa ô chọn loader về đúng loader đang gắn với instance (hoặc "Không") rồi tải danh sách bản.</summary>
    private void SyncLoaderSelection(Instance? inst)
    {
        if (inst?.IsSunrise == true)
        {
            ++_loaderListStamp; // Hủy kết quả tải loader Java đang chờ.
            _syncingLoader = true;
            try { LoaderTypeLabel = LoaderTypeLabels[0]; }
            finally { _syncingLoader = false; }
            LoaderVersionList.Clear();
            LoaderVersionChoice = null;
            LoaderListStatus = "Sunrise dùng build Stable/Nightly/Dev của dự án; không dùng Fabric/Quilt/Forge/NeoForge.";
            _ = RefreshSunriseBuildsCoreAsync(inst, CancellationToken.None);
            return;
        }

        var label = inst != null && inst.HasLoader ? LoaderInstaller.Label(inst.LoaderType) : LoaderTypeLabels[0];
        _syncingLoader = true;
        try { LoaderTypeLabel = Array.IndexOf(LoaderTypeLabels, label) >= 0 ? label : LoaderTypeLabels[0]; }
        finally { _syncingLoader = false; }
        _ = RefreshLoaderVersionsAsync();
    }

    /// <summary>Tải danh sách bản loader cho phiên bản Minecraft của instance đang chọn. Kết quả cũ bị bỏ nếu đã có lần gọi mới hơn.</summary>
    private async Task RefreshLoaderVersionsAsync()
    {
        var stamp = ++_loaderListStamp;
        var inst = SelectedInstance;
        var type = CurrentLoaderType;

        LoaderVersionList.Clear();
        LoaderVersionChoice = null;
        if (inst == null || type.Length == 0)
        {
            LoaderListStatus = "";
            return;
        }

        var mc = inst.VersionId;
        var name = LoaderInstaller.Label(type);
        // Nếu instance đang dùng đúng loader này thì chọn sẵn bản đã cài
        var want = inst.LoaderType == type && inst.LoaderVersion.Length > 0 ? inst.LoaderVersion : null;

        LoaderVersionList.Add(LatestLoaderLabel);
        LoaderVersionChoice = LatestLoaderLabel;
        LoaderListStatus = $"Đang tải danh sách {name} cho Minecraft {mc}...";

        try
        {
            var list = await new LoaderInstaller(AppendLog).ListVersionsAsync(type, mc, CancellationToken.None);
            if (stamp != _loaderListStamp) return;

            foreach (var v in list) LoaderVersionList.Add(v);
            LoaderVersionChoice = want != null && list.Contains(want) ? want : LatestLoaderLabel;
            LoaderListStatus = list.Count == 0
                ? $"{name} chưa hỗ trợ Minecraft {mc}. Hãy thử phiên bản Minecraft khác."
                : $"Có {list.Count} bản {name} cho Minecraft {mc}.";
        }
        catch (Exception ex)
        {
            if (stamp != _loaderListStamp) return;
            AppendLog($"Không tải được danh sách {name}: {ex.Message}");
            LoaderListStatus = "Không tải được danh sách (kiểm tra mạng). Bạn vẫn có thể chọn \"Mới nhất\".";
        }
    }

    private bool CanInstallLoader() => !IsBusy && !IsGameRunning && SelectedInstance != null &&
        !SelectedInstance.IsSunrise && CurrentLoaderType.Length > 0;

    /// <summary>Tải và cài mod loader đã chọn cho instance đang chọn (Forge/NeoForge sẽ tự tải Java nếu thiếu).</summary>
    [RelayCommand(CanExecute = nameof(CanInstallLoader))]
    private async Task InstallLoaderAsync()
    {
        var inst = SelectedInstance;
        if (inst == null) return;

        var type = CurrentLoaderType;
        var name = LoaderInstaller.Label(type);
        var mc = inst.VersionId;
        var wanted = string.IsNullOrEmpty(LoaderVersionChoice) || LoaderVersionChoice == LatestLoaderLabel
            ? "" : LoaderVersionChoice;

        IsBusy = true;
        Progress = 0;
        var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            AppendLog($"=== Cài {name} {(wanted.Length > 0 ? wanted : "(mới nhất)")} cho Minecraft {mc} ===");
            var launchId = await new LoaderInstaller(AppendLog).InstallAsync(
                type, mc, wanted, c => ResolveInstallerJavaAsync(mc, c), Report, cts.Token);

            var version = wanted.Length > 0 ? wanted : LoaderInstaller.VersionFromId(type, launchId, mc);
            inst.LoaderType = type;
            inst.LoaderVersion = version;
            inst.LaunchId = launchId;
            FlushSave();

            Progress = 100;
            StatusText = $"Đã cài {name} {version} cho \"{inst.Name}\". Bấm CHƠI để vào game.";
            AppendLog($"=== Xong: {name} {version} (id {launchId}) ===");
        }
        catch (OperationCanceledException)
        {
            StatusText = "Đã hủy cài mod loader.";
        }
        catch (Exception ex)
        {
            AppendLog("LỖI cài mod loader: " + ex);
            StatusText = "Lỗi cài mod loader: " + ex.Message + " (xem tab Nhật ký)";
        }
        finally
        {
            IsBusy = false;
            _cts = null;
            cts.Dispose();
        }
    }

    /// <summary>Bỏ liên kết loader khỏi instance (file loader trong thư mục dùng chung và mod trong instance được giữ lại).</summary>
    [RelayCommand]
    private void RemoveLoader()
    {
        var inst = SelectedInstance;
        if (inst == null || !inst.HasLoader || IsBusy || IsGameRunning) return;

        AppendLog($"Gỡ mod loader {inst.LoaderLabel} khỏi \"{inst.Name}\" (file loader và thư mục mods được giữ nguyên).");
        inst.LoaderType = "";
        inst.LoaderVersion = "";
        inst.LaunchId = "";
        FlushSave();
        StatusText = "Đã gỡ mod loader. Instance sẽ chạy Minecraft thuần.";
        SyncLoaderSelection(inst);
    }

    // ---------- Tải về: Mods / Resource Pack / Modpack (Modrinth, CurseForge) ----------
    private IModSource CreateModSource(string source) =>
        source == "CurseForge"
            ? new CurseForgeService(AppendLog, ApiKeys.Resolve(_config))
            : new ModrinthService(AppendLog);


    public ObservableCollection<ModHit> ModResults { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedModActionText))]
    [NotifyCanExecuteChangedFor(nameof(InstallModCommand))]
    private ModHit? selectedModHit;

    public string SelectedModActionText => SelectedModHit?.ActionText ?? "Chọn một thẻ bên trái";

    [ObservableProperty] private string modSource = "Modrinth";

    // Hai RadioButton nguồn tải dùng chung giá trị ModSource.
    public bool IsModrinthSource
    {
        get => ModSource == "Modrinth";
        set { if (value) ModSource = "Modrinth"; }
    }

    public bool IsCurseForgeSource
    {
        get => ModSource == "CurseForge";
        set { if (value) ModSource = "CurseForge"; }
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(NeedsCurseForgeKey))] private bool hasCurseForgeKey;
    [ObservableProperty] private string curseForgeKeyStatus = "Chưa cấu hình API key CurseForge.";
    public bool NeedsCurseForgeKey => !HasCurseForgeKey;
    [ObservableProperty] private string modQuery = "";
    [ObservableProperty] private string modStatus = "";

    // Loại đang xem: Mods / Resource Pack / Shader / Modpack
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCatMods))]
    [NotifyPropertyChangedFor(nameof(IsCatResourcePack))]
    [NotifyPropertyChangedFor(nameof(IsCatShader))]
    [NotifyPropertyChangedFor(nameof(IsCatModpack))]
    [NotifyPropertyChangedFor(nameof(NeedsInstance))]
    [NotifyPropertyChangedFor(nameof(ModTargetText))]
    private ModKind modCategory = ModKind.Mod;

    public bool IsCatMods { get => ModCategory == ModKind.Mod; set { if (value) ModCategory = ModKind.Mod; } }
    public bool IsCatResourcePack { get => ModCategory == ModKind.ResourcePack; set { if (value) ModCategory = ModKind.ResourcePack; } }
    public bool IsCatShader { get => ModCategory == ModKind.Shader; set { if (value) ModCategory = ModKind.Shader; } }
    public bool IsCatModpack { get => ModCategory == ModKind.Modpack; set { if (value) ModCategory = ModKind.Modpack; } }

    /// <summary>Modpack tạo instance mới nên không cần chọn instance.</summary>
    public bool NeedsInstance => ModCategory != ModKind.Modpack;

    // Phân trang
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModPageText))]
    [NotifyPropertyChangedFor(nameof(HasPrevModPage))]
    [NotifyPropertyChangedFor(nameof(HasNextModPage))]
    private int modPage = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModPageText))]
    [NotifyPropertyChangedFor(nameof(HasNextModPage))]
    private int modTotalPages = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPrevModPage))]
    [NotifyPropertyChangedFor(nameof(HasNextModPage))]
    private bool isModSearching;

    public string ModPageText => $"Trang {ModPage} / {ModTotalPages}";
    public bool HasPrevModPage => ModPage > 1 && !IsModSearching;
    public bool HasNextModPage => ModPage < ModTotalPages && !IsModSearching;

    // Cửa sổ chi tiết
    [ObservableProperty] private bool isModDetailOpen;
    [ObservableProperty] private bool isModDetailLoading;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallSelectedModVersionCommand))]
    private ModHit? modDetailHit;
    [ObservableProperty] private ModDetail? modDetail;

    private int _modStamp;

    // Lọc theo phiên bản Minecraft (vd 1.12.2); bỏ trống = theo instance đang chọn
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModTargetText))]
    private string modMcVersion = "";

    // Danh sách phiên bản của mục đang xem chi tiết (để chọn đúng bản muốn cài)
    public ObservableCollection<ModVersionInfo> ModVersions { get; } = new();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(InstallSelectedModVersionCommand))]
    private ModVersionInfo? selectedModVersion;

    [ObservableProperty] private bool isModVersionsLoading;
    [ObservableProperty] private string modVersionsError = "";
    public bool HasModVersions => ModVersions.Count > 0;

    /// <summary>Phiên bản Minecraft người dùng nhập để lọc; null nếu bỏ trống hoặc sai định dạng.</summary>
    private string? ValidModMc()
    {
        var t = (ModMcVersion ?? "").Trim();
        return Regex.IsMatch(t, @"^\d+\.\d+(\.\d+)?$") ? t : null;
    }

    private static string KindName(ModKind k) => k switch
    {
        ModKind.ResourcePack => "resource pack",
        ModKind.Shader => "shader",
        ModKind.Modpack => "modpack",
        _ => "mod"
    };

    /// <summary>Dòng mô tả nơi mục tải về sẽ được cài.</summary>
    public string ModTargetText
    {
        get
        {
            var filter = ValidModMc();
            var i = SelectedInstance;

            if (ModCategory == ModKind.Modpack)
                return "Modpack được tải về rồi nhập thành một instance mới, cài sẵn đúng phiên bản Minecraft và mod loader của gói." +
                       (filter != null ? $" Đang lọc theo Minecraft {filter}." : "");

            if (filter != null)
            {
                var match = Instances.FirstOrDefault(x => x.VersionId == filter);
                if (match == null)
                    return $"Đang xem bản cho Minecraft {filter} · chưa có instance này, khi tải launcher sẽ hỏi tạo instance mới.";
                return ModCategory == ModKind.Shader
                    ? $"Đang xem bản shader cho Minecraft {filter} · sẽ cài vào shaderpacks của \"{match.Name}\". Cần Iris/Oculus hoặc OptiFine tương thích."
                    : $"Đang xem bản cho Minecraft {filter} · sẽ cài vào \"{match.Name}\".";
            }

            if (i == null) return "Chưa có instance nào.";
            if (ModCategory == ModKind.ResourcePack)
                return $"Cài vào thư mục resourcepacks của \"{i.Name}\" · Minecraft {i.VersionId}";
            if (ModCategory == ModKind.Shader)
                return $"Cài vào thư mục shaderpacks của \"{i.Name}\" · Minecraft {i.VersionId}. Để bật shader, instance cần Iris/Oculus hoặc OptiFine tương thích.";
            return i.HasLoader
                ? $"Minecraft {i.VersionId} · {LoaderInstaller.Label(i.LoaderType)} {i.LoaderVersion}".Trim()
                : $"Minecraft {i.VersionId} · chưa có mod loader. Hãy cài loader ở tab Instance trước.";
        }
    }

    partial void OnModMcVersionChanged(string value)
    {
        if (_loading) return;
        var mc = ValidModMc();
        if (mc != null && ModCategory != ModKind.Modpack)
        {
            // Đã có instance đúng phiên bản thì tự chọn (ưu tiên instance có loader)
            var match = Instances.Where(x => x.VersionId == mc).OrderByDescending(x => x.HasLoader).FirstOrDefault();
            if (match != null && SelectedInstance != match) SelectedInstance = match;
        }
        RefreshModCompat();
    }

    partial void OnModQueryChanged(string value)
    {
        if (_loading) return;
        _modSearchDebounceTimer.Stop();
        _modSearchDebounceTimer.Start();
    }

    partial void OnModSourceChanged(string value)
    {
        OnPropertyChanged(nameof(IsModrinthSource));
        OnPropertyChanged(nameof(IsCurseForgeSource));
        OnPropertyChanged(nameof(NeedsCurseForgeKey));
        if (_loading) return;
        _ = SearchModsAsync(); // đổi nguồn thì tải lại từ trang 1
    }

    /// <summary>Kiểm tra proxy CurseForge trên máy chủ KittyDy0. API key không được tải xuống launcher.</summary>
    [RelayCommand]
    private async Task RefreshCurseForgeProxyAsync()
    {
        var localKey = ApiKeys.Resolve(_config);
        if (!string.IsNullOrWhiteSpace(localKey))
        {
            HasCurseForgeKey = true;
            CurseForgeKeyStatus = "Đang dùng API key đã lưu cục bộ.";
            return;
        }

        CurseForgeKeyStatus = "Đang kiểm tra kết nối CurseForge...";
        try
        {
            var available = await ModBrowser.IsCurseForgeProxyAvailableAsync(CancellationToken.None);
            HasCurseForgeKey = available;
            if (available)
            {
                    CurseForgeKeyStatus = "Đã kết nối CurseForge qua máy chủ KittyDy0. Không cần nhập API key.";
                if (ModSource == "CurseForge") await SearchModsAsync();
            }
            else
            {
                // Giữ nguồn hiển thị để người dùng biết CurseForge đang tạm không khả dụng.
                CurseForgeKeyStatus = "Máy chủ KittyDy0 chưa cấu hình CurseForge hoặc chưa kết nối được.";
            }
        }
        catch (Exception ex)
        {
            HasCurseForgeKey = false;
            // Không xóa lựa chọn CurseForge khi kiểm tra mạng thất bại.
            CurseForgeKeyStatus = "Không kiểm tra được máy chủ KittyDy0: " + ex.Message;
        }
    }

    public async Task SaveAndTestCurseForgeKeyAsync(string key)
    {
        ApiKeys.SetUserKey(_config, key);
        _config.Save();
        HasCurseForgeKey = !string.IsNullOrWhiteSpace(ApiKeys.Resolve(_config));
        if (!HasCurseForgeKey)
        {
            CurseForgeKeyStatus = "Chưa nhập API key CurseForge.";
            return;
        }

        CurseForgeKeyStatus = "Đang kiểm tra API key...";
        try
        {
            var valid = await new CurseForgeService(AppendLog, ApiKeys.Resolve(_config))
                .ValidateApiKeyAsync(CancellationToken.None);
            CurseForgeKeyStatus = valid ? "API key CurseForge hợp lệ." : "API key chưa được xác nhận.";
            if (valid && ModSource == "CurseForge") await SearchModsAsync();
        }
        catch (ModException ex)
        {
            CurseForgeKeyStatus = ex.Message;
        }
        catch
        {
            CurseForgeKeyStatus = "Không kiểm tra được API key. Hãy kiểm tra kết nối rồi thử lại.";
        }
    }

    partial void OnModCategoryChanged(ModKind value)
    {
        if (_loading) return;
        ModResults.Clear();
        SelectedModHit = null;
        RefreshModCompat();
        _ = SearchModsAsync(); // đổi loại thì tải lại từ trang 1
    }

    /// <summary>Tìm từ trang 1 (đổi từ khóa, nguồn hoặc loại). Danh sách luôn hiện, không cần chọn instance trước.</summary>
    [RelayCommand]
    private async Task SearchModsAsync()
    {
        ModPage = 1;
        await LoadModPageAsync();
    }

    [RelayCommand]
    private async Task PrevModPageAsync()
    {
        if (!HasPrevModPage) return;
        ModPage--;
        await LoadModPageAsync();
    }

    [RelayCommand]
    private async Task NextModPageAsync()
    {
        if (!HasNextModPage) return;
        ModPage++;
        await LoadModPageAsync();
    }

    /// <summary>Tải trang ModPage của loại và nguồn đang chọn. Kết quả của lần gọi cũ bị bỏ nếu đã có lần gọi mới hơn.</summary>
    private async Task LoadModPageAsync()
    {
        var stamp = ++_modStamp;
        var source = ModSource;
        var kind = ModCategory;
        var page = ModPage;
        var query = ModQuery.Trim();

        // Lọc theo phiên bản Minecraft người dùng nhập; loader chỉ lọc khi instance đúng phiên bản đó và có loader
        var mcFilter = ValidModMc();
        var sel = SelectedInstance;
        string? loaderFilter = kind == ModKind.Mod && mcFilter != null && sel is { HasLoader: true } && sel.VersionId == mcFilter
            ? sel.LoaderType : null;

        IsModSearching = true;
        ModStatus = $"Đang tải {KindName(kind)} từ {source}...";
        ModResults.Clear();
        SelectedModHit = null;
        try
        {
            var res = await CreateModSource(source)
                .SearchAsync(kind, query, page, mcFilter, loaderFilter, CancellationToken.None);
            if (stamp != _modStamp) return;

            ModTotalPages = Math.Clamp((res.Total + ModBrowser.PageSize - 1) / ModBrowser.PageSize, 1, 500);
            foreach (var h in res.Hits) ModResults.Add(h);
            RefreshModCompat();
            // Ảnh icon (kể cả GIF) được tải theo vòng đời control hiển thị trong từng thẻ.

            ModStatus = res.Hits.Count == 0
                ? $"Không tìm thấy {KindName(kind)} nào trên {source}."
                : $"{res.Total:N0} {KindName(kind)} trên {source}." +
                  (kind == ModKind.Modpack ? "" : " Mục không hợp với instance đang chọn sẽ có cảnh báo.");
        }
        catch (ModException ex)
        {
            if (stamp == _modStamp) ModStatus = ex.Message;
        }
        catch (Exception ex)
        {
            if (stamp != _modStamp) return;
            AppendLog("LỖI tải danh sách: " + ex);
            ModStatus = "Không tải được danh sách: " + ex.Message;
        }
        finally
        {
            if (stamp == _modStamp) IsModSearching = false;
        }
    }

    /// <summary>Kiểm tra lại từng mục với instance đang chọn (gọi khi đổi instance, phiên bản, loader hoặc loại).</summary>
    private void RefreshModCompat()
    {
        var inst = SelectedInstance;
        var filter = ValidModMc();
        foreach (var h in ModResults)
        {
            if (h.Kind == ModKind.Modpack)
            {
                h.Warning = "";
            }
            else if (filter != null)
            {
                // Đang xem bản cho phiên bản Minecraft khác: kiểm tra theo phiên bản đó; loader chỉ biết khi instance cùng phiên bản
                var ld = inst is { HasLoader: true } && inst.VersionId == filter ? inst.LoaderType : "";
                h.Warning = h.CheckCompat(filter, ld);
            }
            else if (inst == null)
            {
                h.Warning = "Chưa chọn instance để cài.";
            }
            else if (h.Kind == ModKind.Mod && !inst.HasLoader)
            {
                h.Warning = $"Instance \"{inst.Name}\" chưa có mod loader. Cài loader ở tab Instance trước.";
            }
            else
            {
                h.Warning = h.CheckCompat(inst.VersionId, inst.LoaderType);
            }
        }
    }

    // ----- Chi tiết -----

    [RelayCommand]
    private async Task ShowModDetailAsync(ModHit? hit)
    {
        if (hit == null) return;

        SelectedModHit = hit;
        ModDetailHit = hit;
        ModDetail = null;
        ModVersionsError = "";
        IsModDetailOpen = true;
        IsModDetailLoading = true;
        try
        {
            var inst = SelectedInstance;
            var detail = await CreateModSource(hit.Source).GetDetailAsync(
                hit, inst?.VersionId, inst is { HasLoader: true } ? inst.LoaderType : null, CancellationToken.None);
            if (ModDetailHit == hit) ModDetail = detail;
        }
        catch (Exception ex)
        {
            if (ex is not ModException) AppendLog("LỖI tải chi tiết: " + ex);
            if (ModDetailHit == hit)
                ModDetail = new ModDetail
                {
                    Title = hit.Title, Description = hit.Description, PageUrl = hit.PageUrl,
                    Error = ex is ModException ? ex.Message : "Không tải được chi tiết: " + ex.Message
                };
        }
        finally
        {
            if (ModDetailHit == hit) IsModDetailLoading = false;
        }

        await LoadModVersionsAsync(hit);
    }

    /// <summary>Nạp danh sách phiên bản của mục đang xem và chọn sẵn bản hợp với phiên bản Minecraft đang nhắm tới.</summary>
    private async Task LoadModVersionsAsync(ModHit hit)
    {
        ModVersions.Clear();
        SelectedModVersion = null;
        ModVersionsError = "";
        OnPropertyChanged(nameof(HasModVersions));
        IsModVersionsLoading = true;
        try
        {
            var list = await CreateModSource(hit.Source).GetVersionsAsync(hit, CancellationToken.None);
            if (ModDetailHit != hit) return;

            foreach (var v in list) ModVersions.Add(v);
            OnPropertyChanged(nameof(HasModVersions));

            var inst = SelectedInstance;
            var target = ValidModMc() ?? inst?.VersionId;
            var loader = hit.Kind == ModKind.Mod && inst is { HasLoader: true } && (ValidModMc() == null || inst.VersionId == ValidModMc())
                ? inst.LoaderType : null;
            var accepted = loader == "quilt" ? new[] { "quilt", "fabric" } : loader != null ? new[] { loader } : Array.Empty<string>();

            SelectedModVersion =
                list.FirstOrDefault(v => target != null && v.McVersions.Contains(target) &&
                                         (accepted.Length == 0 || v.Loaders.Count == 0 || v.Loaders.Any(accepted.Contains)))
                ?? list.FirstOrDefault(v => target != null && v.McVersions.Contains(target))
                ?? list.FirstOrDefault();
        }
        catch (Exception ex)
        {
            ModVersionsError = "Không tải được danh sách phiên bản: " + ex.Message;
            AppendLog(ModVersionsError);
        }
        finally
        {
            if (ModDetailHit == hit) IsModVersionsLoading = false;
        }
    }

    [RelayCommand]
    private void CloseModDetail() => IsModDetailOpen = false;

    /// <summary>Mở trang của mục trên trình duyệt (chỉ cho phép liên kết https).</summary>
    [RelayCommand]
    private void OpenModPage(string? url)
    {
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps) return;
        try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }
        catch { StatusText = "Không mở được trình duyệt."; }
    }

    // ----- Tải về -----

    private bool CanInstallMod(ModHit? hit) => hit != null && !IsBusy && !IsGameRunning &&
        (hit.Kind == ModKind.Modpack || SelectedInstance?.IsSunrise != true);

    /// <summary>Tải về theo cách tự động: bản hợp với phiên bản Minecraft đang nhắm tới (ô lọc, hoặc instance đang chọn).</summary>
    [RelayCommand(CanExecute = nameof(CanInstallMod))]
    private async Task InstallModAsync(ModHit? hit)
    {
        if (hit == null) return;
        if (!hit.CanDownload)
        {
            OpenModPage(hit.PageUrl);
            return;
        }
        await InstallModCoreAsync(hit, null);
    }

    private bool CanInstallSelectedVersion() => !IsBusy && !IsGameRunning && ModDetailHit != null &&
        SelectedModVersion != null &&
        (ModDetailHit.Kind == ModKind.Modpack || SelectedInstance?.IsSunrise != true);

    /// <summary>Cài đúng phiên bản người dùng đã chọn trong cửa sổ chi tiết (ví dụ bản cho Minecraft 1.12.2).</summary>
    [RelayCommand(CanExecute = nameof(CanInstallSelectedVersion))]
    private async Task InstallSelectedModVersionAsync() => await InstallModCoreAsync(ModDetailHit, SelectedModVersion);

    /// <summary>
    /// Tải về một mục. Mod và resource pack cài vào instance đúng phiên bản Minecraft: dùng instance đang chọn nếu đúng,
    /// không thì chuyển sang instance có sẵn đúng phiên bản, không có thì hỏi để tạo instance mới (kèm mod loader).
    /// Modpack được tải rồi nhập thành instance mới.
    /// </summary>
    private async Task InstallModCoreAsync(ModHit? hit, ModVersionInfo? ver)
    {
        if (hit == null) return;
        IsModDetailOpen = false;

        if (hit.Kind == ModKind.Modpack)
        {
            await InstallModpackAsync(hit, ver);
            return;
        }

        // Phiên bản Minecraft cần cài cho: theo bản đã chọn, hoặc ô lọc, hoặc instance đang chọn
        var filter = ValidModMc();
        var inst = SelectedInstance;
        string? mc = ver != null
            ? (filter != null && ver.McVersions.Contains(filter) ? filter
               : inst != null && ver.McVersions.Contains(inst.VersionId) ? inst.VersionId
               : ver.McVersions.FirstOrDefault())
            : filter ?? inst?.VersionId;
        if (mc == null)
        {
            ModStatus = "Hãy chọn một instance hoặc nhập phiên bản Minecraft.";
            return;
        }

        // Instance đích phải đúng phiên bản Minecraft
        if (inst == null || inst.VersionId != mc)
        {
            var existing = Instances.Where(i => i.VersionId == mc).OrderByDescending(i => i.HasLoader).FirstOrDefault();
            if (existing != null)
            {
                inst = existing;
                SelectedInstance = existing;
            }
            else
            {
                inst = await CreateInstanceForModAsync(hit, ver, mc);
                if (inst == null) return; // người dùng hủy hoặc tạo lỗi
            }
        }

        if (hit.Kind == ModKind.Mod && !inst.HasLoader)
        {
            ModStatus = "Instance này chưa có mod loader. Hãy cài loader ở tab Instance trước.";
            MessageBox.Show($"Instance \"{inst.Name}\" chưa có mod loader nên chưa cài mod được.\n\n" +
                            "Vào tab Instance, mục Mod loader để cài Fabric/Quilt/Forge/NeoForge trước.",
                "Chưa có mod loader", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Bản đã chọn dành cho loader khác với loader của instance
        if (ver != null && hit.Kind == ModKind.Mod && ver.Loaders.Count > 0)
        {
            var accepted = inst.LoaderType == "quilt" ? new[] { "quilt", "fabric" } : new[] { inst.LoaderType };
            if (!ver.Loaders.Any(accepted.Contains))
            {
                var ask = MessageBox.Show(
                    $"Phiên bản này dành cho {string.Join(", ", ver.Loaders.Select(LoaderInstaller.Label))} " +
                    $"nhưng instance \"{inst.Name}\" dùng {LoaderInstaller.Label(inst.LoaderType)}.\n\nVẫn cài?",
                    "Cảnh báo mod loader", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
                if (ask != MessageBoxResult.Yes) return;
            }
        }
        // Cài tự động mà mục không hợp phiên bản/loader thì cảnh báo, mặc định là không cài
        else if (ver == null && hit.HasWarning)
        {
            var ask = MessageBox.Show(
                $"{hit.Title}\n\n⚠ {hit.Warning}\n\n" +
                $"Instance \"{inst.Name}\" dùng Minecraft {inst.VersionId}" +
                (hit.Kind == ModKind.Mod ? $" và {inst.LoaderLabel}" : "") + ".\n" +
                "Vẫn thử cài? Launcher chỉ cài nếu tìm được file đúng phiên bản.",
                "Cảnh báo phiên bản", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (ask != MessageBoxResult.Yes) return;
        }

        IsBusy = true;
        Progress = 0;
        var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            var what = KindName(hit.Kind);
            AppendLog($"=== Cài {what} {hit.Title} ({hit.Source}) vào \"{inst.Name}\": Minecraft {mc}" +
                      (hit.Kind == ModKind.Mod ? $", {inst.LoaderLabel}" : "") +
                      (ver != null ? $", bản đã chọn: {ver.Name}" : "") + " ===");
            var res = await CreateModSource(hit.Source).InstallAsync(
                hit, mc, inst.LoaderType, inst.GameDir, Report, cts.Token, ver?.Id);

            Progress = 100;
            foreach (var w in res.Warnings) AppendLog("CẢNH BÁO: " + w);
            var deps = res.Installed.Count - 1;
            ModStatus = $"Đã cài {hit.Title}" + (deps > 0 ? $" cùng {deps} mod phụ thuộc" : "") +
                        $" vào \"{inst.Name}\" (Minecraft {mc})." + (res.Warnings.Count > 0 ? " Có cảnh báo, xem tab Nhật ký." : "");
            StatusText = ModStatus;
        }
        catch (OperationCanceledException)
        {
            ModStatus = "Đã hủy tải.";
            StatusText = ModStatus;
        }
        catch (ModException ex)
        {
            AppendLog("LỖI tải về: " + ex.Message);
            ModStatus = ex.Message;
            StatusText = ex.Message;
        }
        catch (Exception ex)
        {
            AppendLog("LỖI tải về: " + ex);
            ModStatus = "Lỗi tải về: " + ex.Message + " (xem tab Nhật ký)";
            StatusText = ModStatus;
        }
        finally
        {
            IsBusy = false;
            _cts = null;
            cts.Dispose();
        }
    }

    /// <summary>Chọn mod loader phù hợp cho một instance mới: theo loader mà bản/mục hỗ trợ; Minecraft cũ (dưới 1.14) chỉ có Forge.</summary>
    private static string? PickLoaderFor(ModHit hit, ModVersionInfo? ver, string mc)
    {
        if (hit.Kind != ModKind.Mod) return null;

        var found = new List<string>();
        if (ver != null) found.AddRange(ver.Loaders);
        found.AddRange(hit.Loaders);
        if (hit.Builds != null) found.AddRange(hit.Builds.Where(b => b.Mc == mc && b.Loader.Length > 0).Select(b => b.Loader));
        var available = found.Select(l => l.ToLowerInvariant()).Distinct().ToList();

        var old = Version.TryParse(mc, out var v) && v < new Version(1, 14);
        var order = old ? new[] { "forge" } : new[] { "fabric", "forge", "neoforge", "quilt" };
        foreach (var l in order)
            if (available.Contains(l)) return l;
        return old ? "forge" : available.FirstOrDefault() ?? "fabric";
    }

    /// <summary>Hỏi rồi tạo instance mới đúng phiên bản Minecraft (kèm mod loader nếu cần). Trả về null nếu hủy hoặc lỗi.</summary>
    private async Task<Instance?> CreateInstanceForModAsync(ModHit hit, ModVersionInfo? ver, string mc)
    {
        var cur = SelectedInstance;
        var loader = PickLoaderFor(hit, ver, mc);
        var what = loader != null ? $"Minecraft {mc} + {LoaderInstaller.Label(loader)}" : $"Minecraft {mc}";

        var ask = MessageBox.Show(
            (cur != null ? $"Instance đang chọn (\"{cur.Name}\") dùng Minecraft {cur.VersionId}, còn bạn muốn cài cho Minecraft {mc}.\n\n" : "") +
            $"Tạo instance mới \"{what}\" rồi cài \"{hit.Title}\" vào đó?\n\n" +
            $"Launcher sẽ tự tải Minecraft {mc}" + (loader != null ? " và mod loader" : "") + ", có thể mất vài phút.",
            "Chưa có instance đúng phiên bản", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
        if (ask != MessageBoxResult.Yes) return null;

        var ni = new Instance
        {
            Name = loader != null ? $"Minecraft {mc} {LoaderInstaller.Label(loader)}" : $"Minecraft {mc}",
            VersionId = mc,
            RamMb = _config.DefaultRamMb
        };

        IsBusy = true;
        Progress = 0;
        var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            AppendLog($"=== Tạo instance \"{ni.Name}\" cho {what} ===");
            if (loader != null)
            {
                var launchId = await new LoaderInstaller(AppendLog).InstallAsync(
                    loader, mc, "", c => ResolveInstallerJavaAsync(mc, c), Report, cts.Token);
                ni.LoaderType = loader;
                ni.LoaderVersion = LoaderInstaller.VersionFromId(loader, launchId, mc);
                ni.LaunchId = launchId;
            }
            InstanceStore.Save(ni);
            AddInstance(ni);
            SelectedInstance = ni;
            return ni;
        }
        catch (OperationCanceledException)
        {
            ModStatus = "Đã hủy tạo instance.";
            try { InstanceStore.Delete(ni); } catch { }
            return null;
        }
        catch (Exception ex)
        {
            AppendLog("LỖI tạo instance: " + ex);
            ModStatus = "Không tạo được instance: " + ex.Message + " (xem tab Nhật ký)";
            StatusText = ModStatus;
            try { InstanceStore.Delete(ni); } catch { }
            return null;
        }
        finally
        {
            IsBusy = false;
            _cts = null;
            cts.Dispose();
        }
    }

    /// <summary>Tải file modpack (đúng phiên bản đã chọn, hoặc bản mới nhất hợp với ô lọc Minecraft) rồi nhập thành instance mới.</summary>
    private async Task InstallModpackAsync(ModHit hit, ModVersionInfo? ver)
    {
        string? path = null;
        IsBusy = true;
        Progress = 0;
        var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            var browser = new ModBrowser(AppendLog, ApiKeys.Resolve(_config));

            // Không chọn bản cụ thể mà có lọc Minecraft: lấy bản mới nhất hợp với phiên bản đó
            var filter = ValidModMc();
            if (ver == null && filter != null)
            {
                Report(-1, $"Đang tìm bản của {hit.Title} cho Minecraft {filter}...");
                var all = await browser.GetVersionsAsync(hit, cts.Token);
                ver = all.FirstOrDefault(v => v.McVersions.Contains(filter) && v.Type == "release")
                      ?? all.FirstOrDefault(v => v.McVersions.Contains(filter))
                      ?? throw new ModException($"{hit.Title}: không có bản cho Minecraft {filter}. Hãy mở Chi tiết để chọn phiên bản khác.");
            }

            AppendLog($"=== Tải modpack {hit.Title} ({hit.Source})" + (ver != null ? $", bản {ver.Name}" : "") + " ===");
            path = await browser.DownloadModpackAsync(hit, Path.Combine(AppPaths.Cache, "modpacks"), Report, cts.Token, ver?.Id);
            Progress = 100;
            ModStatus = $"Đã tải {Path.GetFileName(path)}. Đang nhập modpack...";
        }
        catch (OperationCanceledException)
        {
            ModStatus = "Đã hủy tải.";
            StatusText = ModStatus;
        }
        catch (ModException ex)
        {
            AppendLog("LỖI tải modpack: " + ex.Message);
            ModStatus = ex.Message;
            StatusText = ex.Message;
        }
        catch (Exception ex)
        {
            AppendLog("LỖI tải modpack: " + ex);
            ModStatus = "Lỗi tải modpack: " + ex.Message + " (xem tab Nhật ký)";
            StatusText = ModStatus;
        }
        finally
        {
            IsBusy = false;
            _cts = null;
            cts.Dispose();
        }

        // Nhập sau khi đã nhả trạng thái bận (luồng nhập tự đặt trạng thái bận của riêng nó)
        if (path != null)
        {
            await ImportModpackFileAsync(path, confirm: false);
            ModStatus = StatusText;
        }
    }

    // ---------- Tài khoản ----------

    private bool CanAuth() => !IsAuthBusy;

    /// <summary>Lấy phiên đăng nhập theo chế độ đang chọn (làm mới token nếu cần).</summary>
    private async Task<(MSession Session, string? ExtraJvm)> ResolveSessionAsync(string offlineName, CancellationToken ct)
    {
        switch (CurrentAuth)
        {
            case AuthMode.Microsoft:
            {
                if (_ms == null) throw new AuthException("Đăng nhập Microsoft không khả dụng. Xem tab Nhật ký.");
                Report(-1, "Đang làm mới phiên đăng nhập Microsoft...");
                var s = await _ms.TrySilentAsync();
                if (s == null || string.IsNullOrEmpty(s.AccessToken))
                    throw new AuthException("Chưa đăng nhập Microsoft hoặc phiên đã hết hạn. Hãy đăng nhập ở tab Tài khoản.");
                MsAccountName = s.Username ?? "";
                return (s, null);
            }

            case AuthMode.ElyBy:
            {
                Report(-1, "Đang kiểm tra phiên đăng nhập Ely.by...");
                var acc = await _ely.EnsureValidAsync(ct);
                ElyAccountName = acc.Username;
                var jar = await AuthlibInjector.EnsureAsync(AppendLog, ct);
                var session = new MSession(acc.Username, acc.AccessToken, acc.Uuid);
                // Dấu ngoặc kép để đường dẫn có dấu cách vẫn đúng; "ely.by" là dạng rút gọn authlib-injector hiểu
                return (session, $"\"-javaagent:{jar}=ely.by\"");
            }

            default:
                return (MSession.CreateOfflineSession(offlineName), null);
        }
    }

    /// <summary>Khi mở launcher: thử làm mới phiên Microsoft ngầm để hiện đúng tên (lỗi thì giữ nguyên, không báo).</summary>
    private async Task RestoreMicrosoftAsync()
    {
        if (CurrentAuth != AuthMode.Microsoft || _ms == null || MsAccountName.Length == 0) return;
        try
        {
            var s = await _ms.TrySilentAsync();
            if (CurrentAuth == AuthMode.Microsoft && s != null && !string.IsNullOrEmpty(s.Username))
            {
                MsAccountName = s.Username;
                _msAccountUuid = s.UUID ?? "";
                await LoadPlayerHeadAsync(_msAccountUuid, MsAccountName);
            }
        }
        catch { /* không có mạng thì thôi */ }
    }

    /// <summary>Tải đầu skin người chơi từ UUID của tài khoản đang đăng nhập.</summary>
    private async Task LoadPlayerHeadAsync(string? uuid, string? username)
    {
        var requestId = Interlocked.Increment(ref _playerHeadRequestId);
        var isEly = CurrentAuth == AuthMode.ElyBy;
        PlayerHeadImage = !string.IsNullOrWhiteSpace(username) ? CreateDefaultPlayerHead() : null;

        var identifier = !string.IsNullOrWhiteSpace(uuid) &&
            Regex.IsMatch(uuid, @"^(?:[0-9a-fA-F]{32}|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})$")
                ? uuid
                : Regex.IsMatch(username ?? "", @"^[A-Za-z0-9_]{3,16}$") ? username : null;
        if (string.IsNullOrWhiteSpace(identifier)) return;

        try
        {
            BitmapSource? bitmap;
            if (isEly)
            {
                var skinName = username ?? identifier;
                bitmap = await DownloadPlayerSkinAsync(
                    new Uri("https://skinsystem.ely.by/skins/" + Uri.EscapeDataString(skinName) + ".png"),
                    elySkin: true);
                if (bitmap == null)
                {
                    var textureUrl = await GetElySkinTextureUrlAsync(skinName);
                    if (textureUrl != null)
                        bitmap = await DownloadPlayerSkinAsync(textureUrl, elySkin: true);
                }

                if (bitmap == null)
                {
                    AppendLog($"[Skin] API Ely.by chưa trả skin cho {skinName}; đang giữ ảnh đầu mặc định.");
                    return;
                }
            }
            else
            {
                var url = new Uri("https://mc-heads.net/avatar/" + Uri.EscapeDataString(identifier) + "/64");
                bitmap = await DownloadPlayerSkinAsync(url, elySkin: false);
                if (bitmap == null) return;
            }

            if (requestId == Volatile.Read(ref _playerHeadRequestId) &&
                CurrentAuth == (isEly ? AuthMode.ElyBy : AuthMode.Microsoft))
                PlayerHeadImage = isEly ? RenderSkinHead(bitmap) : bitmap;

            if (isEly) AppendLog($"[Skin] Đã tải skin Ely.by cho {username}.");
        }
        catch (Exception ex)
        {
            AppendLog($"[Skin] Tải skin thất bại cho {username}: {ex.Message}");
        }
    }

    private static async Task<Uri?> GetElySkinTextureUrlAsync(string username)
    {
        var url = "https://skinsystem.ely.by/textures/" + Uri.EscapeDataString(username);
        using var response = await PlayerHeadHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > 1_000_000) return null;

        var bytes = await response.Content.ReadAsByteArrayAsync();
        if (bytes.Length is 0 or > 1_000_000) return null;
        using var document = JsonDocument.Parse(bytes);
        if (!document.RootElement.TryGetProperty("SKIN", out var skin) ||
            !skin.TryGetProperty("url", out var skinUrl) ||
            skinUrl.ValueKind != JsonValueKind.String ||
            !Uri.TryCreate(skinUrl.GetString(), UriKind.Absolute, out var uri))
            return null;

        if (uri.Scheme == Uri.UriSchemeHttp && IsAllowedElySkinHost(uri.Host))
            uri = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;
        return uri.Scheme == Uri.UriSchemeHttps && IsAllowedElySkinHost(uri.Host) ? uri : null;
    }

    private static async Task<BitmapSource?> DownloadPlayerSkinAsync(Uri url, bool elySkin)
    {
        using var response = await PlayerHeadHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();

        var finalUri = response.RequestMessage?.RequestUri;
        if (finalUri == null || finalUri.Scheme != Uri.UriSchemeHttps ||
            !(elySkin
                ? IsAllowedElySkinHost(finalUri.Host)
                : finalUri.Host.Equals("mc-heads.net", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("API skin chuyển hướng sang địa chỉ không được hỗ trợ.");
        if (response.Content.Headers.ContentLength is > 1_000_000) return null;

        var bytes = await response.Content.ReadAsByteArrayAsync();
        if (bytes.Length is 0 or > 1_000_000) return null;
        using var stream = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = 64;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static bool IsAllowedElySkinHost(string host) =>
        host.Equals("ely.by", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".ely.by", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("textures.minecraft.net", StringComparison.OrdinalIgnoreCase);

    private static ImageSource RenderSkinHead(BitmapSource skin)
    {
        if (skin.PixelWidth < 64 || skin.PixelHeight < 32) return CreateDefaultPlayerHead();
        int scale = skin.PixelWidth / 64;
        var face = new CroppedBitmap(skin, new Int32Rect(8 * scale, 8 * scale, 8 * scale, 8 * scale));
        var hat = new CroppedBitmap(skin, new Int32Rect(40 * scale, 8 * scale, 8 * scale, 8 * scale));
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.NearestNeighbor);
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(face, new Rect(0, 0, 64, 64));
            dc.DrawImage(hat, new Rect(0, 0, 64, 64));
        }
        var result = new RenderTargetBitmap(64, 64, 96, 96, PixelFormats.Pbgra32);
        result.Render(visual);
        result.Freeze();
        return result;
    }

    private static ImageSource CreateDefaultPlayerHead()
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(165, 112, 76)), null, new Rect(0, 0, 64, 64));
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(66, 43, 29)), null, new Rect(0, 0, 64, 16));
            dc.DrawRectangle(Brushes.White, null, new Rect(8, 28, 16, 8));
            dc.DrawRectangle(Brushes.White, null, new Rect(40, 28, 16, 8));
            dc.DrawRectangle(Brushes.SlateBlue, null, new Rect(16, 28, 8, 8));
            dc.DrawRectangle(Brushes.SlateBlue, null, new Rect(40, 28, 8, 8));
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(106, 66, 45)), null, new Rect(24, 48, 16, 8));
        }
        var result = new RenderTargetBitmap(64, 64, 96, 96, PixelFormats.Pbgra32);
        result.Render(visual);
        result.Freeze();
        return result;
    }

    private void ClearPlayerHead()
    {
        Interlocked.Increment(ref _playerHeadRequestId);
        PlayerHeadImage = null;
    }

    [RelayCommand(CanExecute = nameof(CanAuth))]
    private async Task MicrosoftSignInAsync()
    {
        if (_ms == null)
        {
            AuthMessage = "Đăng nhập Microsoft không khả dụng. Xem tab Nhật ký.";
            return;
        }

        IsAuthBusy = true;
        AuthMessage = "Đang mở cửa sổ đăng nhập Microsoft...";
        try
        {
            var s = await _ms.SignInAsync();
            MsAccountName = s.Username ?? "";
            _msAccountUuid = s.UUID ?? "";
            _config.MicrosoftName = MsAccountName;
            _config.Save();
            if (CurrentAuth == AuthMode.Microsoft)
                await LoadPlayerHeadAsync(_msAccountUuid, MsAccountName);
            AuthMessage = $"Đã đăng nhập Microsoft: {MsAccountName}";
        }
        catch (Exception ex)
        {
            AppendLog("LỖI đăng nhập Microsoft: " + ex);
            AuthMessage = FriendlyAuthError(ex);
        }
        finally
        {
            IsAuthBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanAuth))]
    private async Task MicrosoftSignOutAsync()
    {
        IsAuthBusy = true;
        try
        {
            if (_ms != null) await _ms.SignOutAsync();
        }
        catch (Exception ex)
        {
            AppendLog("LỖI đăng xuất Microsoft: " + ex.Message);
        }
        finally
        {
            MsAccountName = "";
            _msAccountUuid = "";
            if (CurrentAuth == AuthMode.Microsoft) ClearPlayerHead();
            _config.MicrosoftName = "";
            _config.Save();
            AuthMessage = "Đã đăng xuất Microsoft.";
            IsAuthBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanAuth))]
    private async Task ElyLoginAsync()
    {
        var pass = ElyPassword;
        ElyPassword = ""; // không giữ mật khẩu lâu hơn cần thiết
        var user = ElyUser.Trim();
        var totp = ElyTotp.Trim();

        if (user.Length == 0 || pass.Length == 0)
        {
            AuthMessage = "Nhập tên đăng nhập (hoặc email) và mật khẩu Ely.by.";
            return;
        }

        IsAuthBusy = true;
        AuthMessage = "Đang đăng nhập Ely.by...";
        try
        {
            var acc = await _ely.LoginAsync(user, pass, totp, CancellationToken.None);
            ElyAccountName = acc.Username;
            ElyUser = "";
            ElyTotp = "";
            if (CurrentAuth == AuthMode.ElyBy)
                await LoadPlayerHeadAsync(acc.Uuid, acc.Username);
            AuthMessage = $"Đã đăng nhập Ely.by: {acc.Username}";
        }
        catch (AuthException ex)
        {
            AuthMessage = ex.Message;
        }
        catch (Exception ex)
        {
            AppendLog("LỖI đăng nhập Ely.by: " + ex);
            AuthMessage = FriendlyAuthError(ex);
        }
        finally
        {
            IsAuthBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanAuth))]
    private async Task ElyLogoutAsync()
    {
        IsAuthBusy = true;
        try { await _ely.LogoutAsync(); }
        finally
        {
            ElyAccountName = "";
            if (CurrentAuth == AuthMode.ElyBy) ClearPlayerHead();
            AuthMessage = "Đã đăng xuất Ely.by.";
            IsAuthBusy = false;
        }
    }

    /// <summary>Đổi lỗi kỹ thuật thành câu dễ hiểu: mất mạng, không sở hữu game, đóng cửa sổ đăng nhập...</summary>
    private static string FriendlyAuthError(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is AuthException) return e.Message;
        }

        var all = string.Join(" ", EnumerateChain(ex).Select(e => e.GetType().Name + " " + e.Message));

        if (EnumerateChain(ex).Any(e => e is System.Net.Http.HttpRequestException or System.Net.Sockets.SocketException))
            return "Không có mạng hoặc không kết nối được máy chủ đăng nhập. Kiểm tra Internet rồi thử lại.";
        if (EnumerateChain(ex).Any(e => e is OperationCanceledException) ||
            all.Contains("cancel", StringComparison.OrdinalIgnoreCase))
            return "Bạn đã đóng cửa sổ đăng nhập.";
        if (all.Contains("NotOwn", StringComparison.OrdinalIgnoreCase) ||
            all.Contains("not own", StringComparison.OrdinalIgnoreCase) ||
            all.Contains("entitle", StringComparison.OrdinalIgnoreCase) ||
            all.Contains("game ownership", StringComparison.OrdinalIgnoreCase))
            return "Tài khoản này không sở hữu Minecraft Java Edition bản quyền.";

        return "Đăng nhập thất bại: " + ex.Message;
    }

    private static IEnumerable<Exception> EnumerateChain(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException) yield return e;
    }

    // ---------- Xuất modpack (.mrpack Modrinth / .zip CurseForge) ----------

    private bool CanExportModpack() => SelectedInstance is { IsJava: true } && !IsBusy && !IsGameRunning;

    [RelayCommand(CanExecute = nameof(CanExportModpack))]
    private async Task ExportModpackAsync(string? format)
    {
        var inst = SelectedInstance;
        if (inst == null || !inst.IsJava)
        {
            StatusText = "Hãy chọn một instance Minecraft Java để xuất modpack.";
            return;
        }

        var isMrpack = string.Equals(format, "mrpack", StringComparison.OrdinalIgnoreCase);
        if (!isMrpack && !string.Equals(format, "zip", StringComparison.OrdinalIgnoreCase)) return;

        var extension = isMrpack ? ".mrpack" : ".zip";
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var safeName = new string(inst.Name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        if (safeName.Length == 0) safeName = "KittyDy0-Modpack";

        var dlg = new SaveFileDialog
        {
            Title = isMrpack ? "Xuất modpack Modrinth (.mrpack)" : "Xuất modpack CurseForge (.zip)",
            Filter = isMrpack ? "Modrinth Modpack (*.mrpack)|*.mrpack" : "CurseForge Modpack (*.zip)|*.zip",
            DefaultExt = extension,
            AddExtension = true,
            OverwritePrompt = true,
            FileName = safeName + extension
        };
        if (dlg.ShowDialog() != true) return;

        var outputPath = Path.GetExtension(dlg.FileName).Equals(extension, StringComparison.OrdinalIgnoreCase)
            ? dlg.FileName
            : Path.ChangeExtension(dlg.FileName, extension);

        IsBusy = true;
        Progress = 0;
        try
        {
            AppendLog($"=== Xuất {(isMrpack ? "Modrinth .mrpack" : "CurseForge .zip")} từ instance \"{inst.Name}\" ===");
            var result = await Task.Run(() =>
                ModpackExporter.Export(inst, outputPath, isMrpack, Report, CancellationToken.None));

            Progress = 100;
            var sizeMb = result.TotalBytes / 1024d / 1024d;
            StatusText = $"Đã xuất {Path.GetFileName(outputPath)} · {result.FileCount:N0} tệp.";
            AppendLog($"Đã xuất modpack: {outputPath} ({result.FileCount:N0} tệp, {sizeMb:0.##} MB dữ liệu).");

            MessageBox.Show(
                $"Đã xuất modpack thành công!\n\n" +
                $"Tệp: {outputPath}\n" +
                $"Định dạng: {(isMrpack ? "Modrinth (.mrpack)" : "CurseForge (.zip)")}\n" +
                $"Số tệp được đóng gói: {result.FileCount:N0}\n" +
                $"Dung lượng dữ liệu: {sizeMb:0.##} MB\n\n" +
                "Gói có chứa bản sao các file mod trong thư mục overrides/mods. Chỉ chia sẻ các file này khi giấy phép hoặc tác giả cho phép phân phối.",
                "Xuất modpack", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Đã hủy xuất modpack.";
        }
        catch (Exception ex)
        {
            AppendLog("LỖI xuất modpack: " + ex);
            StatusText = "Không xuất được modpack: " + ex.Message;
            MessageBox.Show(StatusText, "Xuất modpack", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ---------- Nhập modpack (.mrpack / .zip) ----------

    private bool CanImport() => !IsBusy && !IsGameRunning;

    [RelayCommand(CanExecute = nameof(CanImport))]
    private async Task ImportModpackAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Chọn modpack",
            Filter = "Modpack (*.mrpack;*.zip)|*.mrpack;*.zip|Tất cả file|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        await ImportModpackFileAsync(dlg.FileName, confirm: false);
    }

    /// <summary>
    /// Nhập modpack từ một đường dẫn (dùng cho nút "Nhập modpack" và khi Windows mở file .mrpack bằng launcher).
    /// confirm = true thì hỏi xác nhận trước, vì file đến từ bên ngoài.
    /// </summary>
    public async Task ImportModpackFileAsync(string path, bool confirm)
    {
        if (IsBusy || IsGameRunning)
        {
            MessageBox.Show("Launcher đang bận (đang tải hoặc đang chạy game). Hãy thử mở lại file sau khi xong.",
                "KittyDy0 Launcher", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!File.Exists(path))
        {
            StatusText = "Không tìm thấy file modpack: " + path;
            return;
        }

        ModpackInfo info;
        try
        {
            info = ModpackInstaller.Inspect(path);
        }
        catch (Exception ex)
        {
            AppendLog("LỖI đọc modpack: " + ex);
            StatusText = "Không đọc được modpack: " + ex.Message;
            return;
        }

        if (confirm)
        {
            var title = string.IsNullOrWhiteSpace(info.Name) ? Path.GetFileNameWithoutExtension(path) : info.Name.Trim();
            var what = info.Kind == ModpackKind.Plain
                ? "file zip (không có manifest)"
                : $"modpack \"{title}\" (Minecraft {info.McVersion}" +
                  (info.LoaderType.Length > 0 ? $", {LoaderInstaller.Label(info.LoaderType)} {info.LoaderVersion}" : "") + ")";
            var go = MessageBox.Show($"Nhập {what} vào KittyDy0 Launcher?\n\nFile: {path}",
                "Nhập modpack", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (go != MessageBoxResult.Yes) return;
        }

        // Modpack có manifest -> tạo instance mới. Zip thường -> giải nén vào instance đang chọn.
        Instance target;
        var isNew = info.Kind != ModpackKind.Plain;
        if (isNew)
        {
            var name = string.IsNullOrWhiteSpace(info.Name) ? Path.GetFileNameWithoutExtension(path) : info.Name.Trim();
            target = new Instance { Name = name, VersionId = info.McVersion, RamMb = _config.DefaultRamMb };
        }
        else
        {
            if (SelectedInstance == null)
            {
                StatusText = "Hãy chọn một instance để giải nén file zip vào.";
                return;
            }
            target = SelectedInstance;
            var ask = MessageBox.Show(
                $"File zip này không có manifest nên launcher không biết phiên bản Minecraft hay loader.\n\n" +
                $"Giải nén vào instance \"{target.Name}\"? File trùng tên sẽ bị ghi đè.",
                "Cài file zip", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (ask != MessageBoxResult.Yes) return;
        }

        FlushSave();
        IsBusy = true;
        Progress = 0;
        var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            AppendLog($"=== Nhập modpack: {Path.GetFileName(path)} ({info.Kind}) ===");

            // 1. Cài mod loader (nếu modpack cần)
            if (isNew && !string.IsNullOrEmpty(info.LoaderType))
            {
                AppendLog($"Modpack dùng Minecraft {info.McVersion} + {LoaderInstaller.Label(info.LoaderType)} {info.LoaderVersion}");
                var launchId = await new LoaderInstaller(AppendLog).InstallAsync(
                    info.LoaderType, info.McVersion, info.LoaderVersion,
                    c => ResolveInstallerJavaAsync(info.McVersion, c), Report, cts.Token);
                target.LoaderType = info.LoaderType;
                target.LoaderVersion = info.LoaderVersion;
                target.LaunchId = launchId;
            }

            // 2. Tải mod và chép file cấu hình vào thư mục game của instance
            var result = await new ModpackInstaller(AppendLog, ApiKeys.Resolve(_config))
                .InstallAsync(path, info, target.GameDir, Report, cts.Token);

            // 3. Lưu instance mới
            if (isNew)
            {
                InstanceStore.Save(target);
                AddInstance(target);
                SelectedInstance = target;
            }

            Progress = 100;
            foreach (var w in result.Warnings) AppendLog("CẢNH BÁO: " + w);
            StatusText = result.Warnings.Count == 0
                ? $"Đã cài \"{target.Name}\" ({result.Installed} file). Bấm CHƠI để vào game."
                : $"Đã cài \"{target.Name}\" nhưng có {result.Warnings.Count} cảnh báo, xem tab Nhật ký.";
            AppendLog($"=== Xong: {target.Name}, {result.Installed} file ===");
        }
        catch (OperationCanceledException)
        {
            StatusText = "Đã hủy nhập modpack.";
            CleanUpFailedImport(target, isNew);
        }
        catch (Exception ex)
        {
            AppendLog("LỖI nhập modpack: " + ex);
            StatusText = "Lỗi nhập modpack: " + ex.Message + " (xem tab Nhật ký)";
            CleanUpFailedImport(target, isNew);
        }
        finally
        {
            IsBusy = false;
            _cts = null;
            cts.Dispose();
        }
    }

    /// <summary>Instance mới nhập dở thì xóa thư mục tạm; zip thường nhập vào instance cũ thì giữ nguyên.</summary>
    private static void CleanUpFailedImport(Instance target, bool isNew)
    {
        if (!isNew) return;
        try { InstanceStore.Delete(target); } catch { /* bỏ qua */ }
    }

    /// <summary>Java để chạy installer của Forge/NeoForge (theo nguồn Java trong cài đặt chung).</summary>
    private async Task<string> ResolveInstallerJavaAsync(string mcVersion, CancellationToken ct)
    {
        var major = await _catalog.GetRequiredJavaMajorAsync(mcVersion, ct);
        var source = _config.JavaSource;
        if (source == JavaSourceKind.Custom) source = JavaSourceKind.Auto; // chưa có đường dẫn riêng ở cấp chung

        var jm = new JavaManager(AppendLog);
        var exe = await jm.ResolveAsync(major, source, "", Report, ct);
        exe ??= await jm.DownloadChainAsync(major, null, Report, ct); // Mojang trả null: installer cần java.exe thật
        return exe ?? throw new InvalidOperationException($"Không có Java {major} để chạy trình cài mod loader.");
    }

    // ---------- Java ----------

    private bool CanInstallJava() => !IsBusy && !IsGameRunning;

    [RelayCommand(CanExecute = nameof(CanInstallJava))]
    private async Task InstallJavaAsync()
    {
        if (!int.TryParse(JavaInstallMajor, out var major)) return;

        IsBusy = true;
        Progress = 0;
        var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            var exe = await new JavaManager(AppendLog)
                .DownloadChainAsync(major, JavaManager.VendorOf(_config.JavaSource), Report, cts.Token);
            Progress = 100;
            StatusText = exe != null ? $"Đã sẵn sàng Java {major}." : $"Không tải được Java {major} từ các nguồn.";
        }
        catch (OperationCanceledException)
        {
            StatusText = "Đã hủy.";
        }
        catch (Exception ex)
        {
            AppendLog("LỖI: " + ex);
            StatusText = "Lỗi: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
            _cts = null;
            cts.Dispose();
            RefreshManagedJava();
        }
    }

    private void RefreshManagedJava()
    {
        var list = JavaManager.ListManaged();
        ManagedJavaText = list.Length == 0 ? "Chưa có Java nào do launcher tải." : string.Join(", ", list);
    }

    // ---------- Nhật ký & tiến trình ----------

    private void Report(double pct, string text) => Ui(() =>
    {
        if (pct >= 0) Progress = Math.Min(100, pct);
        StatusText = text;
    });

    /// <summary>Gọi được từ mọi luồng; nhật ký được gom lại rồi đẩy lên giao diện mỗi 250ms.</summary>
    public void AppendLog(string line)
    {
        lock (_logLock)
        {
            _logSb.AppendLine(line);
            if (_logSb.Length > 300_000) _logSb.Remove(0, 100_000);
            _logDirty = true;
        }
    }

    private void FlushLog()
    {
        string? text = null;
        lock (_logLock)
        {
            if (_logDirty)
            {
                text = _logSb.ToString();
                _logDirty = false;
            }
        }
        if (text != null) LogText = text;
    }

    [RelayCommand]
    private void ClearLog()
    {
        lock (_logLock)
        {
            _logSb.Clear();
            _logDirty = true;
        }
    }

    [RelayCommand]
    private void CopyLog()
    {
        try { Clipboard.SetText(LogText); } catch { }
    }

    private static void Ui(Action a)
    {
        var d = Application.Current?.Dispatcher;
        if (d == null || d.CheckAccess()) a();
        else d.BeginInvoke(a);
    }
}

