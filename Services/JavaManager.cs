using System.Diagnostics;
using System.Net.Http;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KittyDy0Launcher;

/// <summary>
/// Tìm và tự tải Java từ nhiều nguồn: Adoptium Temurin, Azul Zulu, Microsoft OpenJDK
/// (Mojang do CmlLib tự xử lý). Java do launcher tải nằm ở %AppData%\KittyDy0Launcher\java.
/// </summary>
public class JavaManager
{
    private static readonly HttpClient Http = CreateClient();
    private readonly Action<string> _log;

    public JavaManager(Action<string> log) => _log = log;

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("KittyDy0Launcher/1.0");
        return c;
    }

    /// <summary>Mojang ghi Java 16 cho 1.17, nhưng Java 17 chạy tốt và có sẵn ở mọi nguồn.</summary>
    public static int Normalize(int major) => major == 16 ? 17 : major;

    public static string? VendorOf(JavaSourceKind s) => s switch
    {
        JavaSourceKind.Adoptium => "adoptium",
        JavaSourceKind.Azul => "azul",
        JavaSourceKind.Microsoft => "microsoft",
        _ => null
    };

    private static string VendorLabel(string v) => v switch
    {
        "adoptium" => "Adoptium Temurin",
        "azul" => "Azul Zulu",
        "microsoft" => "Microsoft OpenJDK",
        _ => v
    };

    public static string ManagedDir(string vendor, int major) => Path.Combine(AppPaths.Java, $"{vendor}-{major}");

    /// <summary>Tìm bin\java.exe bên trong một thư mục Java đã giải nén.</summary>
    public static string? FindJavaExe(string dir)
    {
        if (!Directory.Exists(dir)) return null;
        try
        {
            return Directory.EnumerateFiles(dir, "java.exe", SearchOption.AllDirectories)
                .FirstOrDefault(f => string.Equals(Path.GetFileName(Path.GetDirectoryName(f)), "bin",
                    StringComparison.OrdinalIgnoreCase));
        }
        catch { return null; }
    }

    public static string[] ListManaged()
    {
        if (!Directory.Exists(AppPaths.Java)) return Array.Empty<string>();
        return Directory.GetDirectories(AppPaths.Java)
            .Select(d => Path.GetFileName(d))
            .Where(n => !string.IsNullOrEmpty(n) && !n.EndsWith(".tmp"))
            .OrderBy(n => n)
            .ToArray();
    }

    /// <summary>
    /// Trả về đường dẫn java.exe cần dùng. Trả về null nghĩa là để thư viện CmlLib dùng Java của Mojang.
    /// </summary>
    public async Task<string?> ResolveAsync(int major, JavaSourceKind source, string customPath,
        Action<double, string>? progress, CancellationToken ct)
    {
        major = Normalize(major);

        switch (source)
        {
            case JavaSourceKind.Custom:
                if (string.IsNullOrWhiteSpace(customPath) || !File.Exists(customPath))
                    throw new FileNotFoundException("Không tìm thấy file java.exe đã chọn: " + customPath);
                return customPath;

            case JavaSourceKind.Mojang:
                return null;

            case JavaSourceKind.System:
            {
                var systemJava = await FindSystemJavaAsync(major, ct);
                if (systemJava != null)
                {
                    _log($"Nguồn Java thực dùng: System — Java {major} tại {systemJava}");
                    return systemJava;
                }

                _log($"Không tìm thấy Java {major} đúng phiên bản trong PATH/JAVA_HOME hoặc Program Files.");

                var managedJava = await FindAnyManagedAsync(major, ct);
                if (managedJava != null)
                {
                    _log($"Nguồn Java thực dùng: KittyDy0 managed — Java {major} tại {managedJava}");
                    return managedJava;
                }

                _log($"Không có Java {major} đúng phiên bản trong {AppPaths.Java}; đang tải Microsoft OpenJDK...");
                var microsoftJava = await EnsureMicrosoftJdkAsync(major, progress, ct);
                var microsoftMajor = await GetMajorAsync(microsoftJava, ct);
                ct.ThrowIfCancellationRequested();
                if (microsoftMajor != major)
                    throw new InvalidOperationException(
                        $"Microsoft OpenJDK tải về không đúng phiên bản. Cần Java {major}, nhận Java {microsoftMajor}.");

                _log($"Nguồn Java thực dùng: Microsoft OpenJDK — Java {major} tại {microsoftJava}");
                return microsoftJava;
            }

            case JavaSourceKind.Adoptium:
            case JavaSourceKind.Azul:
            case JavaSourceKind.Microsoft:
            {
                var vendor = VendorOf(source)!;
                var existing = FindJavaExe(ManagedDir(vendor, major));
                if (existing != null) return existing;
                return await DownloadChainAsync(major, vendor, progress, ct);
            }

            default: // Auto (và Global đã được quy về Auto)
            {
                var managed = await FindAnyManagedAsync(major, ct);
                if (managed != null)
                {
                    _log($"Nguồn Java thực dùng: KittyDy0 managed — Java {major} tại {managed}");
                    return managed;
                }

                var sys = await FindSystemJavaAsync(major, ct);
                if (sys != null) return sys;

                var downloaded = await DownloadChainAsync(major, null, progress, ct);
                if (downloaded != null) return downloaded;

                _log("Mọi nguồn Java đều lỗi, chuyển sang Java của Mojang.");
                return null;
            }
        }
    }

    /// <summary>
    /// Finds a launcher-managed runtime by inspecting bin\\java.exe and checking its real
    /// major version, rather than trusting only the managed folder name.
    /// </summary>
    private static async Task<string?> FindAnyManagedAsync(int major, CancellationToken ct)
    {
        if (!Directory.Exists(AppPaths.Java)) return null;

        foreach (var directory in Directory.GetDirectories(AppPaths.Java))
        {
            ct.ThrowIfCancellationRequested();
            if (directory.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                continue;

            var javaExe = FindJavaExe(directory);
            if (javaExe == null)
                continue;

            var actualMajor = await GetMajorAsync(javaExe, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (actualMajor == major)
                return javaExe;

        }

        return null;
    }

    /// <summary>
    /// Đảm bảo có Microsoft OpenJDK/JDK đúng major. Horizon cần JDK (không chỉ JRE)
    /// để chạy trình chuẩn bị tài nguyên.
    /// </summary>
    public async Task<string> EnsureMicrosoftJdkAsync(
        int major,
        Action<double, string>? progress,
        CancellationToken ct,
        string? installRoot = null)
    {
        if (major < 11)
            throw new ArgumentOutOfRangeException(nameof(major), "Microsoft JDK chỉ hỗ trợ Java 11 trở lên.");

        major = Normalize(major);
        var managedDir = GetManagedDir("microsoft", major, installRoot);
        var existing = FindJavaExe(managedDir);
        if (!string.IsNullOrWhiteSpace(existing))
        {
            var actualMajor = await GetMajorAsync(existing, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var bin = Path.GetDirectoryName(existing);
            if (actualMajor == major && bin != null && File.Exists(Path.Combine(bin, "javac.exe")))
                return existing;

            // Replace only the installer's own microsoft-<major> cache when it is an
            // incomplete JRE or contains the wrong Java major.
            _log($"Microsoft Java cache không phải JDK {major} hợp lệ (phát hiện Java {actualMajor}); đang cài lại Microsoft JDK {major}.");
            var oldRuntime = managedDir;
            if (Directory.Exists(oldRuntime))
                Directory.Delete(oldRuntime, recursive: true);
        }

        var installed = await EnsureManagedAsync("microsoft", major, progress, ct, installRoot).ConfigureAwait(false);
        var installedMajor = await GetMajorAsync(installed, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (installedMajor != major)
            throw new InvalidOperationException(
                $"Microsoft OpenJDK cài đặt không đúng phiên bản. Cần Java {major}, nhận Java {installedMajor}.");
        var installedBin = Path.GetDirectoryName(installed);
        if (installedBin == null || !File.Exists(Path.Combine(installedBin, "javac.exe")))
            throw new InvalidOperationException($"Microsoft OpenJDK {major} thiếu javac.exe, không phải JDK hoàn chỉnh.");
        return installed;
    }

    /// <summary>Thử lần lượt các nguồn tải; nguồn ưu tiên (nếu có) được thử trước.</summary>
    public async Task<string?> DownloadChainAsync(int major, string? firstVendor,
        Action<double, string>? progress, CancellationToken ct)
    {
        major = Normalize(major);
        var order = new List<string> { "adoptium", "azul", "microsoft" };
        if (firstVendor != null && order.Remove(firstVendor)) order.Insert(0, firstVendor);

        foreach (var vendor in order)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await EnsureManagedAsync(vendor, major, progress, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log($"Nguồn {VendorLabel(vendor)} lỗi: {ex.Message}");
            }
        }
        return null;
    }

    private async Task<string> EnsureManagedAsync(string vendor, int major,
        Action<double, string>? progress, CancellationToken ct, string? installRoot = null)
    {
        var dir = GetManagedDir(vendor, major, installRoot);
        var exe = FindJavaExe(dir);
        if (exe != null) return exe;

        var label = VendorLabel(vendor);
        var url = await GetDownloadUrlAsync(vendor, major, ct);
        var storageRoot = string.IsNullOrWhiteSpace(installRoot) ? AppPaths.Root : installRoot;
        var cacheDir = string.IsNullOrWhiteSpace(installRoot) ? AppPaths.Cache : Path.Combine(installRoot, "cache");
        Directory.CreateDirectory(storageRoot);
        Directory.CreateDirectory(cacheDir);
        var zip = Path.Combine(cacheDir, $"java-{vendor}-{major}.zip");

        _log($"Tải Java {major} từ {label}: {url}");
        progress?.Invoke(0, $"Đang tải Java {major} ({label})...");
        await DownloadFileAsync(url, zip,
            pct => progress?.Invoke(pct * 100, $"Đang tải Java {major} ({label})... {pct:P0}"), ct);

        progress?.Invoke(100, $"Đang giải nén Java {major}...");
        var tmp = dir + ".tmp";
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        await Task.Run(() => ZipFile.ExtractToDirectory(zip, tmp), ct);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.Move(tmp, dir);
        try { File.Delete(zip); } catch { }

        exe = FindJavaExe(dir) ?? throw new FileNotFoundException("Giải nén xong nhưng không thấy java.exe.");
        _log($"Đã cài Java {major} ({label}) tại {dir}");
        return exe;
    }

    private static string GetManagedDir(string vendor, int major, string? installRoot) =>
        string.IsNullOrWhiteSpace(installRoot)
            ? ManagedDir(vendor, major)
            : Path.Combine(installRoot, $"{vendor}-{major}");

    private static async Task<string> GetDownloadUrlAsync(string vendor, int major, CancellationToken ct)
    {
        switch (vendor)
        {
            case "adoptium":
                return $"https://api.adoptium.net/v3/binary/latest/{major}/ga/windows/x64/jre/hotspot/normal/eclipse";

            case "azul":
            {
                var api = "https://api.azul.com/metadata/v1/zulu/packages/?java_version=" + major +
                          "&os=windows&arch=x64&archive_type=zip&java_package_type=jre&javafx_bundled=false" +
                          "&latest=true&release_status=ga&availability_types=CA&page=1&page_size=1";
                var json = await Http.GetStringAsync(api, ct);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0 &&
                    root[0].TryGetProperty("download_url", out var u) && u.GetString() is { Length: > 0 } s)
                    return s;
                throw new InvalidOperationException($"Azul không có bản Java {major}.");
            }

            case "microsoft":
                if (major < 11) throw new InvalidOperationException("Microsoft OpenJDK chỉ có từ Java 11 trở lên.");
                return $"https://aka.ms/download-jdk/microsoft-jdk-{major}-windows-x64.zip";

            default:
                throw new InvalidOperationException("Nguồn Java không hợp lệ: " + vendor);
        }
    }

    private static async Task DownloadFileAsync(string url, string dest, Action<double>? onPercent, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? -1;

        await using var src = await resp.Content.ReadAsStreamAsync(ct);
        await using var dst = File.Create(dest);
        var buf = new byte[81920];
        long read = 0;
        var lastReport = 0.0;
        int n;
        while ((n = await src.ReadAsync(buf, ct)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            read += n;
            if (total > 0)
            {
                var pct = (double)read / total;
                if (pct - lastReport >= 0.01) { lastReport = pct; onPercent?.Invoke(pct); }
            }
        }
    }

    // ---------- Java có sẵn trên máy ----------

    public async Task<string?> FindSystemJavaAsync(int major, CancellationToken ct)
    {
        var candidates = new List<string>();
        void Add(string? p)
        {
            if (!string.IsNullOrWhiteSpace(p) && File.Exists(p) &&
                !candidates.Contains(p, StringComparer.OrdinalIgnoreCase))
                candidates.Add(p);
        }

        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome)) Add(Path.Combine(javaHome, "bin", "java.exe"));

        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try { Add(Path.Combine(d.Trim().Trim('"'), "java.exe")); } catch { }
        }

        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        };
        var vendors = new[] { "Java", "Eclipse Adoptium", "Eclipse Foundation", "Microsoft", "Zulu",
                              "Amazon Corretto", "BellSoft", "Semeru", "AdoptOpenJDK" };
        foreach (var root in roots)
        {
            foreach (var vendor in vendors)
            {
                var vd = Path.Combine(root, vendor);
                if (!Directory.Exists(vd)) continue;
                try
                {
                    foreach (var sub in Directory.GetDirectories(vd))
                        Add(Path.Combine(sub, "bin", "java.exe"));
                }
                catch { }
            }
        }

        foreach (var c in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (await GetMajorAsync(c, ct) == major) return c;
        }
        return null;
    }

    /// <summary>Chạy "java -version" để biết số phiên bản chính (8, 17, 21...). Lỗi trả về -1.</summary>
    public static async Task<int> GetMajorAsync(string javaExe, CancellationToken ct)
    {
        Process? p = null;
        try
        {
            var psi = new ProcessStartInfo(javaExe, "-version")
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            p = Process.Start(psi);
            if (p == null) return -1;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            var err = await p.StandardError.ReadToEndAsync(cts.Token);
            await p.WaitForExitAsync(cts.Token);

            var m = Regex.Match(err, @"version ""(\d+)(?:\.(\d+))?");
            if (!m.Success) return -1;
            var first = int.Parse(m.Groups[1].Value);
            if (first == 1 && m.Groups[2].Success) return int.Parse(m.Groups[2].Value); // 1.8.0 → 8
            return first;
        }
        catch { return -1; }
        finally
        {
            try { if (p != null && !p.HasExited) p.Kill(); } catch { }
            p?.Dispose();
        }
    }
}

