using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KittyDy0Launcher;

/// <summary>Một bản game Sunrise được chính launcher Sunrise công bố.</summary>
public sealed class SunriseBuildOption
{
    public string Tag { get; init; } = "";
    public string Name { get; init; } = "";
    public string Date { get; init; } = "";
    public string Channel { get; init; } = "Stable";
    public bool IsPrerelease { get; init; }
    public bool IsInstalled { get; init; }
    public string Display => $"{Channel} · {Name} · {Tag}" + (IsInstalled ? " · Đã tải" : "");
}

/// <summary>
/// Adapter cho Sunrise Launcher chính thức. Sunrise tự quản lý tải build, kiểm tra checksum,
/// chuẩn bị tài nguyên, tài khoản Microsoft và chạy game. KittyDy0 chỉ gọi CLI được công bố.
/// </summary>
public sealed class SunriseService
{
    private const string LauncherRepository = "https://api.github.com/repos/sunrise-org/sunrise-launcher";
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("KittyDy0Launcher/1.0");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static string DefaultLauncherPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs", "Sunrise Launcher", "sunrise-launcher.exe");

    public static string? FindLauncher(string? savedPath = null)
    {
        if (!string.IsNullOrWhiteSpace(savedPath) && File.Exists(savedPath))
            return Path.GetFullPath(savedPath);
        return File.Exists(DefaultLauncherPath) ? DefaultLauncherPath : null;
    }

    public async Task<string> InstallOfficialLauncherAsync(Action<string>? log, CancellationToken ct)
    {
        log?.Invoke("Đang tìm bản Sunrise Launcher Windows x64 ổn định mới nhất...");
        using var releaseResponse = await Http.GetAsync(
            LauncherRepository + "/releases/latest",
            HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        releaseResponse.EnsureSuccessStatusCode();

        await using var releaseStream = await releaseResponse.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var release = await JsonDocument.ParseAsync(releaseStream, cancellationToken: ct).ConfigureAwait(false);

        if (!release.RootElement.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("GitHub không trả về danh sách tệp cài Sunrise Launcher.");

        var installerUrl = FindAssetUrl(assets, "sunrise-launcher-setup.exe");
        var sumsUrl = FindAssetUrl(assets, "SHA256SUMS");
        if (installerUrl == null || sumsUrl == null)
            throw new InvalidDataException("Bản phát hành Sunrise mới nhất thiếu installer Windows hoặc SHA256SUMS.");

        var cacheDir = Path.Combine(AppPaths.Cache, "sunrise");
        Directory.CreateDirectory(cacheDir);
        var installerPath = Path.Combine(cacheDir, "sunrise-launcher-setup.exe");
        var sumsPath = Path.Combine(cacheDir, "SHA256SUMS");

        log?.Invoke("Đang tải bộ cài chính thức từ sunrise-org/sunrise-launcher...");
        await DownloadFileAsync(installerUrl, installerPath, ct).ConfigureAwait(false);
        await DownloadFileAsync(sumsUrl, sumsPath, ct).ConfigureAwait(false);

        var expected = FindSha256(await File.ReadAllTextAsync(sumsPath, ct).ConfigureAwait(false),
            "sunrise-launcher-setup.exe");
        if (expected == null)
            throw new InvalidDataException("SHA256SUMS của Sunrise không có checksum cho installer Windows.");

        await using (var input = File.OpenRead(installerPath))
        {
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(input, ct).ConfigureAwait(false));
            if (!CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(actual), Convert.FromHexString(expected)))
                throw new InvalidDataException("Checksum installer Sunrise không khớp SHA256SUMS. Đã dừng cài đặt.");
        }

        log?.Invoke("Checksum khớp. Đang cài Sunrise Launcher vào LocalAppData (không cần quyền Admin)...");
        using var setup = StartCli(installerPath, new[] { "setup", "--quiet" });
        var outputTask = setup.StandardOutput.ReadToEndAsync();
        var errorTask = setup.StandardError.ReadToEndAsync();
        await setup.WaitForExitAsync(ct).ConfigureAwait(false);
        var output = await outputTask.ConfigureAwait(false);
        var error = await errorTask.ConfigureAwait(false);
        if (setup.ExitCode != 0)
            throw new InvalidOperationException(FormatProcessError(setup.ExitCode, output, error));

        var installedPath = FindLauncher();
        if (installedPath == null)
            throw new FileNotFoundException("Bộ cài kết thúc nhưng không tìm thấy sunrise-launcher.exe trong thư mục cài mặc định.");

        log?.Invoke("Đã cài Sunrise Launcher: " + installedPath);
        return installedPath;
    }

    public async Task<IReadOnlyList<SunriseBuildOption>> GetBuildsAsync(
        string launcherPath, CancellationToken ct)
    {
        var json = await RunCliAsync(launcherPath, ct, "--json", "versions").ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Sunrise CLI versions --json trả về dữ liệu không đúng định dạng.");

        var results = new List<SunriseBuildOption>();
        foreach (var row in root.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !TryString(row, "tag", out var tag))
                continue;

            var available = TryBool(row, "available_here", out var hasAsset) && hasAsset;
            var installed = TryBool(row, "installed", out var isInstalled) && isInstalled;
            // Keep already installed builds visible even after Sunrise prunes their release assets.
            if (!available && !installed) continue;

            var prerelease = TryBool(row, "prerelease", out var pre) && pre;
            var channel = GetChannel(tag);
            results.Add(new SunriseBuildOption
            {
                Tag = tag,
                Name = TryString(row, "name"),
                Date = TryString(row, "date"),
                Channel = channel,
                IsPrerelease = prerelease,
                IsInstalled = installed
            });
        }
        return results;
    }

    public async Task InstallAndSelectBuildAsync(
        string launcherPath, string tag, string profileName, Action<string>? log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tag)) throw new ArgumentException("Chưa chọn build Sunrise.", nameof(tag));
        if (string.IsNullOrWhiteSpace(profileName)) throw new ArgumentException("Profile Sunrise không hợp lệ.", nameof(profileName));

        await EnsureProfileAsync(launcherPath, profileName, log, ct).ConfigureAwait(false);

        log?.Invoke($"Đang tải và cài build Sunrise {tag}...");
        await RunCliLoggedAsync(launcherPath, ct, log, "--json", "install", tag).ConfigureAwait(false);

        // Build mới thường chưa có tài nguyên đã chuẩn bị. Lệnh prepare chính thức tải các
        // tệp cần thiết từ Mojang cho tài khoản Minecraft Java Edition đã đăng nhập.
        log?.Invoke("Đang chuẩn bị tài nguyên Minecraft cho build đã chọn...");
        await RunCliLoggedAsync(launcherPath, ct, log, "prepare", "--download", "--version", tag).ConfigureAwait(false);

        log?.Invoke($"Đang ghim build {tag} vào profile {profileName}...");
        await RunCliLoggedAsync(launcherPath, ct, log, "--json", "switch", tag, "--profile", profileName)
            .ConfigureAwait(false);
    }

    public async Task EnsureProfileAsync(
        string launcherPath, string profileName, Action<string>? log, CancellationToken ct)
    {
        var output = await RunCliAsync(launcherPath, ct, "--json", "instance", "list").ConfigureAwait(false);
        using var document = JsonDocument.Parse(output);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Sunrise CLI không trả về danh sách profile hợp lệ.");

        foreach (var item in document.RootElement.EnumerateArray())
        {
            var name = TryString(item, "name");
            var id = TryString(item, "id");
            if (string.Equals(name, profileName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, profileName, StringComparison.OrdinalIgnoreCase))
                return;
        }

        log?.Invoke($"Đang tạo profile Sunrise riêng: {profileName}...");
        await RunCliLoggedAsync(launcherPath, ct, log, "--json", "instance", "create", profileName)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Makes sure the profile exists and is pinned to its build. Used on Play as well so
    /// duplicated KittyDy0 instances get a genuinely separate Sunrise profile.
    /// </summary>
    public async Task SelectInstalledBuildForProfileAsync(
        string launcherPath, string tag, string profileName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tag)) throw new ArgumentException("Chưa chọn build Sunrise.", nameof(tag));
        await EnsureProfileAsync(launcherPath, profileName, null, ct).ConfigureAwait(false);
        await RunCliAsync(launcherPath, ct, "--json", "switch", tag, "--profile", profileName)
            .ConfigureAwait(false);
    }

    public Process StartGame(string launcherPath, string profileName, Action<string>? log)
    {
        var info = CreateCliStartInfo(launcherPath, new[] { "play", "--instance", profileName });
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        if (log != null)
        {
            process.OutputDataReceived += (_, e) => { if (e.Data != null) log("[Sunrise] " + e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) log("[Sunrise] " + e.Data); };
        }
        if (!process.Start()) throw new InvalidOperationException("Windows không khởi chạy được Sunrise game.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    public void OpenOfficialLauncher(string launcherPath)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = launcherPath,
            WorkingDirectory = Path.GetDirectoryName(launcherPath) ?? AppPaths.Root,
            UseShellExecute = true
        });
    }

    public static string GetChannel(string tag)
    {
        if (tag.StartsWith("dev-", StringComparison.OrdinalIgnoreCase)) return "Dev";
        if (tag.Equals("nightly", StringComparison.OrdinalIgnoreCase) ||
            tag.StartsWith("nightly-", StringComparison.OrdinalIgnoreCase)) return "Nightly";
        return "Stable";
    }

    private static Task<string> RunCliAsync(
        string launcherPath, CancellationToken ct, params string[] args)
        => RunCliLoggedAsync(launcherPath, ct, null, args);

    private static async Task<string> RunCliLoggedAsync(
        string launcherPath, CancellationToken ct, Action<string>? log, params string[] args)
    {
        using var process = StartCli(launcherPath, args);
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var registration = ct.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(stdout)) log?.Invoke(stdout.Trim());
        if (process.ExitCode != 0)
            throw new InvalidOperationException(FormatProcessError(process.ExitCode, stdout, stderr));
        return stdout.Trim();
    }

    private static Process StartCli(string launcherPath, IEnumerable<string> args)
    {
        var process = new Process { StartInfo = CreateCliStartInfo(launcherPath, args) };
        if (!process.Start()) throw new InvalidOperationException("Windows không khởi chạy được Sunrise CLI.");
        return process;
    }

    private static ProcessStartInfo CreateCliStartInfo(string launcherPath, IEnumerable<string> args)
    {
        var info = new ProcessStartInfo
        {
            FileName = launcherPath,
            WorkingDirectory = Path.GetDirectoryName(launcherPath) ?? AppPaths.Root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    private static string FormatProcessError(int exitCode, string stdout, string stderr)
    {
        var message = string.Join(Environment.NewLine, new[] { stderr.Trim(), stdout.Trim() }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        if (string.IsNullOrWhiteSpace(message)) message = "Sunrise CLI không cung cấp thông báo lỗi.";
        return $"Sunrise CLI kết thúc với mã {exitCode}: {message}";
    }

    private static async Task DownloadFileAsync(string url, string path, CancellationToken ct)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None,
            81920, useAsync: true);
        await input.CopyToAsync(output, ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string? FindAssetUrl(JsonElement assets, string name)
    {
        foreach (var asset in assets.EnumerateArray())
        {
            if (string.Equals(TryString(asset, "name"), name, StringComparison.OrdinalIgnoreCase))
                return TryString(asset, "browser_download_url");
        }
        return null;
    }

    private static string? FindSha256(string sums, string assetName)
    {
        foreach (var line in sums.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var match = Regex.Match(line.Trim(),
                @"^(?<hash>[A-Fa-f0-9]{64})\s+\*?(?<name>.+)$");
            if (!match.Success) continue;
            if (string.Equals(Path.GetFileName(match.Groups["name"].Value.Trim()), assetName,
                    StringComparison.OrdinalIgnoreCase))
                return match.Groups["hash"].Value.ToUpperInvariant();
        }
        return null;
    }

    private static string TryString(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object &&
        row.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? ""
            : "";

    private static bool TryString(JsonElement row, string name, out string value)
    {
        value = TryString(row, name);
        return value.Length > 0;
    }

    private static bool TryBool(JsonElement row, string name, out bool value)
    {
        value = false;
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty(name, out var property))
            return false;

        if (property.ValueKind == JsonValueKind.True)
        {
            value = true;
            return true;
        }
        return property.ValueKind == JsonValueKind.False;
    }
}
