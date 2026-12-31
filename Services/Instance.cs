using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace KittyDy0Launcher;

/// <summary>Nguồn Java. Global = lấy theo cài đặt chung của launcher.</summary>
public enum JavaSourceKind { Global, Auto, Mojang, Adoptium, Azul, Microsoft, System, Custom }

/// <summary>
/// Một instance = một bản cài tách biệt: phiên bản Minecraft riêng, thư mục game riêng
/// (saves, mods, resourcepacks, options...), RAM và Java riêng.
/// </summary>
public partial class Instance : ObservableObject
{
    /// <summary>Tên hiển thị, thứ tự phải khớp với enum JavaSourceKind.</summary>
    public static readonly string[] JavaSourceLabels =
    {
        "Theo cài đặt chung",
        "Tự động (khuyên dùng)",
        "Mojang (thư viện tự tải)",
        "Adoptium Temurin",
        "Azul Zulu",
        "Microsoft OpenJDK",
        "Java có sẵn trên máy",
        "Chọn file java.exe thủ công"
    };

    [ObservableProperty] private string id = Guid.NewGuid().ToString("N")[..8];
    // Tên thư mục vật lý; rỗng trong instance mới cho tới khi InstanceStore.Save tạo tên an toàn.
    [ObservableProperty] private string folderName = "";
    [ObservableProperty] private string name = "Instance mới";
    [ObservableProperty] private string versionId = "";
    // "java" là Minecraft Java/CmlLib; "sunrise" là game Rust chạy qua launcher riêng.
    [ObservableProperty] private string engine = "java";
    // Đường dẫn Sunrise Launcher portable do KittyDy0 tải, hoặc bản cài chính thức cũ.
    [ObservableProperty] private string sunriseLauncherPath = "";
    // Mỗi instance KittyDy0 ánh xạ tới một profile riêng trong Sunrise.
    [ObservableProperty] private string sunriseProfileName = "";
    // Build tag chính xác do Sunrise cung cấp (Stable/Nightly/Dev).
    [ObservableProperty] private string sunriseBuildTag = "";
    // Rust/Horizon files for this instance live below its folder so deleting the
    // instance also removes its engine data, Java runtime and private sessions.
    [ObservableProperty] private bool rustDataIsolated;
    [ObservableProperty] private int ramMb = 4096;
    [ObservableProperty] private JavaSourceKind javaSource = JavaSourceKind.Global;
    [ObservableProperty] private string javaPath = "";
    [ObservableProperty] private string jvmArgs = "";
    [ObservableProperty] private bool autoJoin;
    [ObservableProperty] private DateTime created = DateTime.Now;
    [ObservableProperty] private DateTime? lastPlayed;

    // Mod loader (do nhập modpack cài vào). LoaderType rỗng = Minecraft thuần.
    // LaunchId là id phiên bản thực sự để chạy (vd fabric-loader-0.16.9-1.21.1), rỗng thì chạy VersionId.
    [ObservableProperty] private string loaderType = "";
    [ObservableProperty] private string loaderVersion = "";
    [ObservableProperty] private string launchId = "";

    [ObservableProperty]
    [property: JsonIgnore]
    private bool isInstalled;

    [JsonIgnore]
    public int RamGb
    {
        get => Math.Max(1, RamMb / 1024);
        set => RamMb = value * 1024;
    }

    [JsonIgnore]
    public string JavaSourceLabel
    {
        get => JavaSourceLabels[(int)JavaSource];
        set
        {
            var i = Array.IndexOf(JavaSourceLabels, value);
            if (i >= 0) JavaSource = (JavaSourceKind)i;
        }
    }

    [JsonIgnore] public string LoaderBadge => HasLoader ? " · " + LoaderInstaller.Label(LoaderType) : "";
    [JsonIgnore] public bool HasLoader => !string.IsNullOrEmpty(LoaderType);
    [JsonIgnore]
    public string LoaderLabel => HasLoader
        ? $"Mod loader: {LoaderInstaller.Label(LoaderType)} {LoaderVersion}".Trim()
        : "";

    [JsonIgnore] public bool IsCustomJava => JavaSource == JavaSourceKind.Custom;
    [JsonIgnore] public bool IsSunrise => string.Equals(Engine, "sunrise", StringComparison.OrdinalIgnoreCase);
    [JsonIgnore] public bool IsJava => !IsSunrise;
    [JsonIgnore] public string EngineBadge => IsSunrise
        ? "Rust · " + (string.IsNullOrWhiteSpace(SunriseBuildTag) ? "Sunrise" : SunriseBuildTag)
        : VersionId;
    [JsonIgnore] public string InstalledText => IsSunrise
        ? (File.Exists(SunriseLauncherPath) ? "Đã tải engine" : "Chưa tải engine")
        : (IsInstalled ? "Đã tải" : "Chưa tải");
    [JsonIgnore] public string Dir => InstanceStore.GetInstanceDir(this);
    [JsonIgnore] public string GameDir => Path.Combine(InstanceStore.GetInstanceDir(this), "minecraft");

    partial void OnEngineChanged(string value)
    {
        OnPropertyChanged(nameof(IsSunrise));
        OnPropertyChanged(nameof(IsJava));
        OnPropertyChanged(nameof(EngineBadge));
        OnPropertyChanged(nameof(InstalledText));
    }

    partial void OnSunriseLauncherPathChanged(string value) => OnPropertyChanged(nameof(InstalledText));

    partial void OnSunriseBuildTagChanged(string value) => OnPropertyChanged(nameof(EngineBadge));

    partial void OnVersionIdChanged(string value) => OnPropertyChanged(nameof(EngineBadge));

    partial void OnRamMbChanged(int value) => OnPropertyChanged(nameof(RamGb));

    partial void OnJavaSourceChanged(JavaSourceKind value)
    {
        OnPropertyChanged(nameof(JavaSourceLabel));
        OnPropertyChanged(nameof(IsCustomJava));
    }

    partial void OnIsInstalledChanged(bool value) => OnPropertyChanged(nameof(InstalledText));

    partial void OnLoaderTypeChanged(string value)
    {
        OnPropertyChanged(nameof(HasLoader));
        OnPropertyChanged(nameof(LoaderLabel));
        OnPropertyChanged(nameof(LoaderBadge));
    }

    partial void OnLoaderVersionChanged(string value) => OnPropertyChanged(nameof(LoaderLabel));
}

