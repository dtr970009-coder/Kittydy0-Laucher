using System.Diagnostics;
using System.IO.Compression;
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
    public bool IsAvailable { get; init; }
    public bool IsInstalled { get; init; }
    public string Display => $"{Channel} · {Name} · {Tag}" + (IsInstalled ? " · Đã tải" : "");
}

public sealed class SunriseAccountStatus
{
    public bool SignInConfigured { get; init; }
    public bool OwnsMinecraftJava { get; init; }
    public int AccountCount { get; init; }
}

/// <summary>
/// Adapter for the unchanged official Sunrise portable launcher. Authentication remains in
/// Sunrise; KittyDy0 only orchestrates its documented CLI and displays the device-code prompt.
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

    private static string PortableRuntimeRoot => Path.Combine(AppPaths.Root, "sunrise-runtime");
    private static string PortableCurrentFile => Path.Combine(PortableRuntimeRoot, "current.txt");
    private static string LegacyLauncherPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs", "Sunrise Launcher", "sunrise-launcher.exe");

    public static string DefaultLauncherPath => GetPortableLauncherPath() ?? LegacyLauncherPath;

    // Automatic setup uses the managed portable copy, so an older system install
    // cannot silently select a CLI that requires preinstalled Minecraft files.
    public static string? FindManagedLauncher() => GetPortableLauncherPath();

    private static string? GetPortableLauncherPath()
    {
        try
        {
            if (!File.Exists(PortableCurrentFile)) return null;
            var relative = File.ReadAllText(PortableCurrentFile).Trim();
            if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) ||
                relative.Contains("..", StringComparison.Ordinal))
                return null;

            var root = Path.GetFullPath(PortableRuntimeRoot) + Path.DirectorySeparatorChar;
            var candidate = Path.GetFullPath(Path.Combine(PortableRuntimeRoot, relative));
            if (!candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(candidate))
                return null;
            return candidate;
        }
        catch
        {
            return null;
        }
    }

    public static string? FindLauncher(string? savedPath = null)
    {
        // Prefer the KittyDy0-managed portable copy, but keep compatibility with an existing
        // official per-user install or a path saved by an older KittyDy0 build.
        if (GetPortableLauncherPath() is { } portable)
            return portable;
        if (!string.IsNullOrWhiteSpace(savedPath) && File.Exists(savedPath))
            return Path.GetFullPath(savedPath);
        return File.Exists(LegacyLauncherPath) ? LegacyLauncherPath : null;
    }

    /// <summary>
    /// Downloads the unchanged official Windows ZIP and runs it in portable form from KittyDy0's
    /// data folder. No setup.exe, registry entry, Start-menu shortcut or admin permission is used.
    /// </summary>
    public async Task<string> DownloadPortableLauncherAsync(Action<string>? log, CancellationToken ct)
    {
        log?.Invoke("Đang kiểm tra bản portable Windows x64 mới nhất từ Sunrise...");
        using var releaseResponse = await Http.GetAsync(
            LauncherRepository + "/releases/latest",
            HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        releaseResponse.EnsureSuccessStatusCode();

        await using var releaseStream = await releaseResponse.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var release = await JsonDocument.ParseAsync(releaseStream, cancellationToken: ct).ConfigureAwait(false);

        var root = release.RootElement;
        var versionTag = TryString(root, "tag_name");
        if (string.IsNullOrWhiteSpace(versionTag) ||
            !Regex.IsMatch(versionTag, @"^[A-Za-z0-9._-]+$"))
            throw new InvalidDataException("GitHub không trả về mã phiên bản Sunrise hợp lệ.");

        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("GitHub không trả về danh sách tệp Sunrise.");

        const string archiveName = "sunrise-launcher-windows-x64.zip";
        var archiveUrl = FindAssetUrl(assets, archiveName);
        var sumsUrl = FindAssetUrl(assets, "SHA256SUMS");
        if (archiveUrl == null || sumsUrl == null)
            throw new InvalidDataException("Bản phát hành Sunrise mới nhất thiếu ZIP portable Windows hoặc SHA256SUMS.");

        var currentPath = GetPortableLauncherPath();
        var currentVersion = ReadPortableVersion(currentPath);
        if (currentPath != null && string.Equals(currentVersion, versionTag, StringComparison.OrdinalIgnoreCase))
        {
            log?.Invoke($"Đã có Sunrise portable {versionTag}; dùng lại bản hiện có.");
            return currentPath;
        }

        var cacheDir = Path.Combine(AppPaths.Cache, "sunrise");
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(PortableRuntimeRoot);
        var archivePath = Path.Combine(cacheDir, archiveName);
        var sumsPath = Path.Combine(cacheDir, "SHA256SUMS");

        log?.Invoke("Đang tải ZIP portable chính thức (không phải bộ cài)...");
        await DownloadFileAsync(archiveUrl, archivePath, ct).ConfigureAwait(false);
        await DownloadFileAsync(sumsUrl, sumsPath, ct).ConfigureAwait(false);

        var expected = FindSha256(await File.ReadAllTextAsync(sumsPath, ct).ConfigureAwait(false), archiveName);
        if (expected == null)
            throw new InvalidDataException("SHA256SUMS không có checksum cho ZIP portable Windows.");

        await using (var input = File.OpenRead(archivePath))
        {
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(input, ct).ConfigureAwait(false));
            if (!CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(actual), Convert.FromHexString(expected)))
                throw new InvalidDataException("Checksum ZIP Sunrise không khớp SHA256SUMS. Đã dừng giải nén.");
        }

        var staging = Path.Combine(PortableRuntimeRoot, ".staging-" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(PortableRuntimeRoot, versionTag);
        try
        {
            Directory.CreateDirectory(staging);
            ExtractZipSafely(archivePath, staging, ct);

            var executables = Directory.GetFiles(staging, "sunrise-launcher.exe", SearchOption.AllDirectories);
            if (executables.Length != 1)
                throw new InvalidDataException("ZIP Sunrise không chứa đúng một sunrise-launcher.exe.");

            var relativeExe = Path.GetRelativePath(staging, executables[0]);
            var notice = string.Join(Environment.NewLine, new[]
            {
                "Required Notice: Copyright The Sunrise contributors (https://github.com/sunrise-org/sunrise-launcher)",
                "Required Notice: Copyright The Sunrise contributors (https://github.com/sunrise-org/sunrise)",
                "Licensor Line of Business: Sunrise, a Minecraft-compatible game client, server and launcher (https://github.com/sunrise-org/sunrise)",
                "Sunrise Launcher portable is downloaded unchanged from its official GitHub release.",
                $"Launcher version: {versionTag}",
                $"Launcher license: https://github.com/sunrise-org/sunrise-launcher/blob/{versionTag}/LICENSE",
                "Game source and license: https://github.com/sunrise-org/sunrise",
                ""
            });
            await File.WriteAllTextAsync(Path.Combine(staging, "THIRD_PARTY_NOTICES.txt"), notice, ct)
                .ConfigureAwait(false);

            if (Directory.Exists(target))
                Directory.Delete(target, recursive: true);
            Directory.Move(staging, target);

            var installedExe = Path.GetFullPath(Path.Combine(target, relativeExe));
            if (!File.Exists(installedExe))
                throw new FileNotFoundException("Không tìm thấy Sunrise Launcher sau khi giải nén.");

            var pointerRelative = Path.GetRelativePath(PortableRuntimeRoot, installedExe);
            var pointerTemp = PortableCurrentFile + ".tmp";
            await File.WriteAllTextAsync(pointerTemp, pointerRelative, ct).ConfigureAwait(false);
            File.Move(pointerTemp, PortableCurrentFile, overwrite: true);

            log?.Invoke($"Đã tải Sunrise portable {versionTag} vào thư mục dữ liệu KittyDy0 (không cài vào Windows).");
            return installedExe;
        }
        catch
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
            throw;
        }
    }

    private static string? ReadPortableVersion(string? launcherPath)
    {
        if (string.IsNullOrWhiteSpace(launcherPath)) return null;
        try
        {
            var current = Path.GetFullPath(launcherPath);
            var runtimeRoot = Path.GetFullPath(PortableRuntimeRoot);
            var root = runtimeRoot + Path.DirectorySeparatorChar;
            if (!current.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            var relative = Path.GetRelativePath(runtimeRoot, current);
            return relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        }
        catch { return null; }
    }

    private static void ExtractZipSafely(string archivePath, string destination, CancellationToken ct)
    {
        var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        long totalExpanded = 0;
        const long maxExpandedBytes = 512L * 1024 * 1024;

        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();

            // Refuse symbolic links and absolute/traversal paths from an untrusted archive.
            var unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixType == 0xA000)
                throw new InvalidDataException("ZIP Sunrise chứa symbolic link; đã dừng giải nén.");

            var normalized = entry.FullName.Replace('\\', '/');
            if (normalized.StartsWith("/", StringComparison.Ordinal) ||
                Regex.IsMatch(normalized, @"^[A-Za-z]:"))
                throw new InvalidDataException("ZIP Sunrise chứa đường dẫn tuyệt đối; đã dừng giải nén.");

            var outputPath = Path.GetFullPath(Path.Combine(destination,
                normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!outputPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("ZIP Sunrise chứa đường dẫn thoát khỏi thư mục; đã dừng giải nén.");

            totalExpanded += entry.Length;
            if (totalExpanded > maxExpandedBytes)
                throw new InvalidDataException("ZIP Sunrise vượt quá giới hạn giải nén an toàn.");

            if (normalized.EndsWith("/", StringComparison.Ordinal))
            {
                Directory.CreateDirectory(outputPath);
                continue;
            }

            var parent = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
            using var source = entry.Open();
            using var target = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
            source.CopyTo(target);
        }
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
                IsAvailable = available,
                IsInstalled = installed
            });
        }
        return results;
    }

    public async Task<SunriseAccountStatus> GetAccountStatusAsync(string launcherPath, CancellationToken ct)
    {
        var json = await RunCliAsync(launcherPath, ct, "--json", "account").ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Sunrise không trả về trạng thái tài khoản hợp lệ.");

        var count = root.TryGetProperty("accounts", out var accounts) && accounts.ValueKind == JsonValueKind.Array
            ? accounts.GetArrayLength()
            : 0;
        return new SunriseAccountStatus
        {
            SignInConfigured = TryBool(root, "sign_in_configured", out var configured) && configured,
            OwnsMinecraftJava = TryBool(root, "owner", out var owner) && owner,
            AccountCount = count
        };
    }

    /// <summary>
    /// Uses Sunrise's official Microsoft device-code flow. The code is shown to the user by the
    /// host app; credentials and tokens are never read or handled by KittyDy0.
    /// </summary>
    public async Task SignInAsync(
        string launcherPath,
        Action<string, string>? onVerificationCode,
        Action<string>? log,
        CancellationToken ct)
    {
        using var process = StartCli(launcherPath, new[] { "account", "sign-in" });
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = ReadStandardErrorAsync(process, onVerificationCode, log);
        using var registration = ct.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            throw;
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(stdout)) log?.Invoke("[Sunrise] " + stdout.Trim());
        if (process.ExitCode != 0)
            throw new InvalidOperationException(FormatProcessError(process.ExitCode, stdout, stderr));
    }

    private static async Task<string> ReadStandardErrorAsync(
        Process process, Action<string, string>? onVerificationCode, Action<string>? log)
    {
        var output = new StringBuilder();
        var codeShown = false;
        string? line;
        while ((line = await process.StandardError.ReadLineAsync().ConfigureAwait(false)) != null)
        {
            output.AppendLine(line);
            log?.Invoke("[Sunrise] " + line);

            if (codeShown || onVerificationCode == null) continue;
            var match = Regex.Match(line,
                @"open\s+(?<url>https?://\S+)\s+and enter the code\s+(?<code>[A-Za-z0-9-]+)",
                RegexOptions.IgnoreCase);
            if (!match.Success) continue;

            codeShown = true;
            var url = match.Groups["url"].Value.TrimEnd('.', ',', ')');
            var code = match.Groups["code"].Value.TrimEnd('.', ',', ')');
            onVerificationCode(url, code);
        }
        return output.ToString();
    }

    public async Task InstallAndSelectBuildAsync(
        string launcherPath,
        string tag,
        string profileName,
        Action<string>? log,
        Action<string, string>? onVerificationCode,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tag)) throw new ArgumentException("Chưa chọn build Sunrise.", nameof(tag));
        if (string.IsNullOrWhiteSpace(profileName)) throw new ArgumentException("Profile Sunrise không hợp lệ.", nameof(profileName));

        await EnsureProfileAsync(launcherPath, profileName, log, ct).ConfigureAwait(false);

        log?.Invoke($"Đang tải và kiểm tra build Sunrise {tag}...");
        var installJson = await RunCliLoggedAsync(launcherPath, ct, log, "--json", "install", tag)
            .ConfigureAwait(false);
        using var installResult = JsonDocument.Parse(installJson);
        var prepared = TryBool(installResult.RootElement, "prepared", out var isPrepared) && isPrepared;

        if (!prepared)
        {
            var account = await GetAccountStatusAsync(launcherPath, ct).ConfigureAwait(false);
            if (!account.SignInConfigured)
                throw new InvalidOperationException("Bản Sunrise hiện tại không bật đăng nhập Microsoft. Hãy cập nhật Sunrise portable rồi thử lại.");

            if (!account.OwnsMinecraftJava)
            {
                log?.Invoke("Cần xác nhận tài khoản Microsoft sở hữu Minecraft: Java Edition...");
                await SignInAsync(launcherPath, onVerificationCode, log, ct).ConfigureAwait(false);
                account = await GetAccountStatusAsync(launcherPath, ct).ConfigureAwait(false);
                if (!account.OwnsMinecraftJava)
                    throw new InvalidOperationException("Tài khoản vừa đăng nhập chưa được xác nhận sở hữu Minecraft: Java Edition. Hãy đăng nhập đúng tài khoản đã mua game.");
            }

            // The official prepare command downloads only files absent from Sunrise's verified
            // local store and prepares the selected build for the first launch.
            log?.Invoke("Đang tải và chuẩn bị tài nguyên game...");
            await RunCliLoggedAsync(launcherPath, ct, log, "prepare", "--download", "--version", tag)
                .ConfigureAwait(false);
        }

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

    public Process StartGame(string launcherPath, string profileName, Action<string>? log, RustGraphicsSettings? alternative = null)
    {
        var args = new List<string> { "play", "--instance", profileName };
        if (alternative != null)
            foreach (var arg in GameRunner.SplitArgs(alternative.AlternativeArgs ?? ""))
                args.Add("--arg=" + arg);
        var info = CreateCliStartInfo(launcherPath, args);
        if (alternative != null)
            HorizonRustService.ApplyAlternativeEnvironment(info, alternative.AlternativeEnv, log);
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
        if (Regex.IsMatch(message, @"26\.3\.(json|jar)|no versions[/\\]26\.3", RegexOptions.IgnoreCase))
            message += Environment.NewLine + "Sunrise đang thiếu tệp Minecraft 26.3. Kiểm tra đăng nhập Microsoft sở hữu Minecraft Java và kết nối mạng, sau đó thử lại. Nếu vẫn lỗi, gửi toàn bộ Nhật ký Sunrise.";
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
