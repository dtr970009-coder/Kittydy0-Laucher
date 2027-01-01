using CmlLib.Core.Auth;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KittyDy0Launcher;

/// <summary>
/// Runs the headless Sunrise fork that supports both offline names and imported Microsoft
/// sessions. The account selector remains owned by KittyDy0; tokens are passed in a
/// short-lived session file and never appear in process arguments or logs.
/// </summary>
public sealed class HorizonRustService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly Regex BuildRow = new(
        @"(?m)^\s*>\s*(?<tag>[A-Za-z0-9._-]+)\s+\d+(?:\.\d+)?\s+MB",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex InstalledBuildRow = new(
        @"(?m)^\s*\*\s*(?<tag>[A-Za-z0-9._-]+)\s+Minecraft\s+(?<minecraft>[A-Za-z0-9._-]+)\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public string CliPath => ResolveCliPath();

    private static string ResolveCliPath()
    {
        // In a self-extracting single-file build AppContext.BaseDirectory can point
        // into %TEMP%\\.net. The CLI is installed beside the actual launcher exe.
        var appBaseCli = Path.Combine(AppContext.BaseDirectory, "sunrise-cli.exe");
        if (File.Exists(appBaseCli))
            return appBaseCli;

        var processPath = Environment.ProcessPath;
        var executableDirectory = string.IsNullOrWhiteSpace(processPath)
            ? null
            : Path.GetDirectoryName(processPath);
        if (!string.IsNullOrWhiteSpace(executableDirectory))
        {
            var adjacentCli = Path.Combine(executableDirectory, "sunrise-cli.exe");
            if (File.Exists(adjacentCli))
                return adjacentCli;
        }

        return appBaseCli;
    }
    private static string DataRootFor(Instance instance) => instance.RustDataIsolated
        ? Path.Combine(instance.Dir, "rust")
        : Path.Combine(AppPaths.Root, "horizon-rust");

    private static string SessionsRootFor(Instance instance) => Path.Combine(DataRootFor(instance), "sessions");
    public bool IsAvailable => File.Exists(CliPath);

    public async Task<string> EnsureReadyAsync(
        Instance instance,
        string playerName,
        bool microsoft,
        Action<string>? log,
        Action<string>? status,
        string? alternativeArgs,
        Func<string, CancellationToken, Task> ensureMinecraftVersion,
        CancellationToken ct)
    {
        if (!IsAvailable)
            throw new FileNotFoundException(
                "Thiếu sunrise-cli.exe. Hãy cài lại KittyDy0 Launcher từ bản build mới nhất.", CliPath);

        if (!Regex.IsMatch(playerName, "^[A-Za-z0-9_]{3,16}$"))
            throw new InvalidOperationException("Tên người chơi phải dài 3–16 ký tự: chữ, số hoặc dấu gạch dưới.");

        // Older Rust instances used the shared Horizon data folder. Copy its cache
        // into the instance once so engine files and Java are removed with that instance.
        await EnsureInstanceDataIsolatedAsync(instance, log, status, ct).ConfigureAwait(false);

        var dataRoot = DataRootFor(instance);
        Directory.CreateDirectory(dataRoot);
        Directory.CreateDirectory(SessionsRootFor(instance));
        CleanupOldSessionFiles(instance);
        WriteConfig(instance, playerName, microsoft, null, alternativeArgs);

        status?.Invoke("Đang kiểm tra engine Minecraft Rust đã cài...");
        var statusOutput = await RunCliAsync(instance, new[] { "status" }, log, ct).ConfigureAwait(false);
        var noBuild = statusOutput.Contains("none installed", StringComparison.OrdinalIgnoreCase);
        string? latestTag = null;

        if (noBuild)
        {
            status?.Invoke("Đang tìm build Horizon từ GitHub hoặc mirror chính thức...");
            // --refresh bypasses any cached GitHub release list. When GitHub returns 404,
            // the bundled CLI falls back to Horizon's signed official download mirror.
            var buildsOutput = await RunCliAsync(instance, new[] { "builds", "--refresh" }, log, ct).ConfigureAwait(false);
            var latest = BuildRow.Match(buildsOutput);
            latestTag = latest.Success ? latest.Groups["tag"].Value : null;
            var tag = latestTag ?? "latest";
            status?.Invoke($"Đang tải engine Rust {tag}...");
            await RunCliAsync(instance, new[] { "install", tag }, log, ct).ConfigureAwait(false);
            statusOutput = await RunCliAsync(instance, new[] { "status" }, log, ct).ConfigureAwait(false);
        }

        if (statusOutput.Contains("none installed", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Chưa cài được engine Horizon. Mở Nhật ký để xem lỗi tải hoặc xác minh gói.");

        // Always verify that Java 25 is a full JDK, not merely a JRE. The CLI's
        // status command accepts a Java 25 runtime, but Horizon's preparer needs javac.
        // The runtime is stored beside this Rust instance's engine data when isolation
        // is enabled, so removing that instance also removes its JDK cache.
        status?.Invoke("Đang kiểm tra JDK 25 (cần javac để chuẩn bị Horizon)...");
        var javaHome = await EnsureJdk25HomeAsync(instance, log, status, ct).ConfigureAwait(false);
        WriteConfig(instance, playerName, microsoft, javaHome, alternativeArgs);
        statusOutput = await RunCliAsync(instance, new[] { "status" }, log, ct).ConfigureAwait(false);

        if (statusOutput.Contains("missing: no Java runtime found", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(statusOutput, @"(?im)^\s*old Java\b"))
            throw new InvalidOperationException(
                "KittyDy0 đã kiểm tra JDK 25 nhưng Sunrise CLI vẫn chưa nhận Java. Hãy xem Nhật ký Sunrise để biết bước cài Java nào chưa hoàn tất rồi thử lại.");

        var completedPinnedHorizonPrepare = false;
        if (statusOutput.Contains("needs preparing:", StringComparison.OrdinalIgnoreCase))
        {
            // An installed nightly can move to a different Minecraft version. Follow the
            // version in its own research-lock instead of assuming 26.3 forever.
            // Check the current published Horizon build before preparing.
            // Installing a newer tag creates a separate build directory; the user's worlds,
            // instances and old build are left untouched. This config leaves build_tag and
            // last_build unset, so Sunrise selects the most recently installed build.
            var installedBuild = InstalledBuildRow.Match(statusOutput);
            if (installedBuild.Success)
            {
                status?.Invoke("Đang kiểm tra bản cập nhật engine Horizon...");
                var availableOutput = await RunCliAsync(instance,
                    new[] { "builds", "--refresh" }, log, ct).ConfigureAwait(false);
                var availableBuild = BuildRow.Match(availableOutput);
                var availableTag = availableBuild.Success
                    ? availableBuild.Groups["tag"].Value
                    : null;
                var installedTag = installedBuild.Groups["tag"].Value;

                if (!string.IsNullOrWhiteSpace(availableTag) &&
                    !availableTag.Equals(installedTag, StringComparison.OrdinalIgnoreCase))
                {
                    status?.Invoke($"Đang cập nhật engine Horizon {installedTag} → {availableTag}...");
                    log?.Invoke($"[Rust] Build {installedTag} cũ hơn bản đang phát hành {availableTag}; cài build mới trước khi Prepare.");
                    await RunCliAsync(instance, new[] { "install", availableTag }, log, ct).ConfigureAwait(false);
                    latestTag = availableTag;
                    statusOutput = await RunCliAsync(instance, new[] { "status" }, log, ct).ConfigureAwait(false);

                    if (statusOutput.Contains("none installed", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Không tìm thấy build Horizon sau khi cập nhật. Kiểm tra lại nhật ký cài đặt.");
                    var selectedBuild = InstalledBuildRow.Match(statusOutput);
                    if (!selectedBuild.Success ||
                        !selectedBuild.Groups["tag"].Value.Equals(availableTag, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException(
                            "Đã tải build Horizon mới nhưng Sunrise chưa chọn được build đó. Hãy khởi động lại launcher rồi thử lại.");
                }
                else if (string.IsNullOrWhiteSpace(availableTag))
                {
                    log?.Invoke("[Rust] Không đọc được build mới nhất từ danh sách; tiếp tục kiểm tra thư viện của build hiện tại.");
                }
            }

            // The local launcher may rewrite or hold a Mojang-republished 26.3.json
            // that this Horizon build does not pin. Fetch the exact manifest hash recorded
            // by this build's own research-lock.json into .local/minecraft/<version>/manifest.json.
            var buildDir = FindBuildDirectory(statusOutput);
            status?.Invoke("Đang tải và xác minh metadata Minecraft chính thức từ Mojang...");
            var pinnedManifest = await EnsurePinnedMinecraftManifestAsync(
                buildDir, log, status, ct).ConfigureAwait(false);
            var minecraftVersion = await ReadMinecraftVersionFromManifestAsync(
                pinnedManifest, ct).ConfigureAwait(false);
            await ensureMinecraftVersion(minecraftVersion, ct).ConfigureAwait(false);
            var minecraftDir = Path.GetFullPath(instance.GameDir);

            // Fill the selected Minecraft library cache from the exact pinned manifest,
            // not from the launcher-rewritten version JSON.
            status?.Invoke("Đang kiểm tra và bổ sung thư viện Minecraft theo metadata Horizon...");
            await EnsureMinecraftLibrariesAsync(
                minecraftDir, pinnedManifest, log, status, ct).ConfigureAwait(false);

            // Library verification must finish first. Restore Mojang's exact original JSON
            // last, immediately before prepare, because external tooling may rewrite it.
            await EnsureOriginalMojangVersionJsonAsync(
                minecraftDir, buildDir, pinnedManifest, log, status, ct).ConfigureAwait(false);

            var serverJar = await EnsurePinnedServerJarAsync(
                instance, pinnedManifest, log, status, ct).ConfigureAwait(false);

            status?.Invoke($"Đang chuẩn bị tài nguyên Horizon từ Minecraft {minecraftVersion}...");
            await RunHorizonPrepareAsync(
                buildDir, minecraftDir, javaHome, serverJar, log, ct).ConfigureAwait(false);
            var preparedMarker = Path.Combine(
                buildDir, ".local", "horizon-client", minecraftVersion, "horizon-resources.json");
            statusOutput = await RunCliAsync(instance, new[] { "status" }, log, ct).ConfigureAwait(false);
            if (statusOutput.Contains("needs preparing:", StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(preparedMarker))
            {
                log?.Invoke(
                    $"[Rust] horizon-prepare đã thoát, nhưng Sunrise vẫn báo chưa chuẩn bị xong hoặc chưa thấy {preparedMarker}. " +
                    "Chạy Sunrise prepare để đồng bộ tài nguyên theo đúng build mà lệnh play sử dụng.");
                status?.Invoke("Đang hoàn tất trạng thái tài nguyên Horizon...");
                await RunCliAsync(instance, new[] { "prepare" }, log, ct).ConfigureAwait(false);
                statusOutput = await RunCliAsync(instance, new[] { "status" }, log, ct).ConfigureAwait(false);
            }

            completedPinnedHorizonPrepare =
                !statusOutput.Contains("needs preparing:", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(preparedMarker);
            if (!completedPinnedHorizonPrepare)
                throw new InvalidDataException(
                    "Sunrise vẫn chưa nhận tài nguyên Horizon đã chuẩn bị. Hãy xem nhật ký Prepare; " +
                    $"đang thiếu tệp: {preparedMarker}");
            log?.Invoke(
                $"[Rust] Horizon đã chuẩn bị Minecraft {minecraftVersion} và Sunrise đã xác nhận tệp tài nguyên hoàn tất.");
        }

        if (statusOutput.Contains("none installed", StringComparison.OrdinalIgnoreCase) ||
            statusOutput.Contains("missing: no Java runtime found", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(statusOutput, @"(?im)^\s*old Java\b") ||
            (statusOutput.Contains("needs preparing:", StringComparison.OrdinalIgnoreCase) &&
             !completedPinnedHorizonPrepare))
            throw new InvalidOperationException(
                "Horizon vẫn chưa sẵn sàng. Kiểm tra Nhật ký; cần engine đã cài, đúng phiên bản Minecraft mà build yêu cầu và Java 25 JDK để hoàn tất chuẩn bị.");

        status?.Invoke("Engine Rust đã sẵn sàng.");
        return latestTag ?? instance.SunriseBuildTag ?? "Horizon";
    }

    private static readonly HttpClient MinecraftLibraryHttp = new()
    {
        Timeout = TimeSpan.FromMinutes(2)
    };

    private static async Task<string> ReadMinecraftVersionFromManifestAsync(
        string manifestPath,
        CancellationToken ct)
    {
        using var document = JsonDocument.Parse(
            await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false));
        var version = document.RootElement.TryGetProperty("id", out var id)
            ? id.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(version) ||
            !Regex.IsMatch(version, @"^[A-Za-z0-9._-]+$"))
            throw new InvalidDataException("Metadata Mojang đã ghim không có ID phiên bản Minecraft hợp lệ.");
        return version;
    }

    private async Task<string> EnsurePinnedServerJarAsync(
        Instance instance,
        string manifestPath,
        Action<string>? log,
        Action<string>? status,
        CancellationToken ct)
    {
        using var document = JsonDocument.Parse(
            await File.ReadAllBytesAsync(manifestPath, ct).ConfigureAwait(false));
        var root = document.RootElement;
        var version = root.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
        if (string.IsNullOrWhiteSpace(version) ||
            !Regex.IsMatch(version, @"^[A-Za-z0-9._-]+$"))
            throw new InvalidDataException("Metadata Minecraft đã ghim không có ID hợp lệ để tải server jar.");

        if (!root.TryGetProperty("downloads", out var downloads) ||
            downloads.ValueKind != JsonValueKind.Object ||
            !downloads.TryGetProperty("server", out var server) ||
            server.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"Metadata Minecraft {version} không có downloads.server.");

        var url = server.TryGetProperty("url", out var urlElement) ? urlElement.GetString() : null;
        var sha1 = server.TryGetProperty("sha1", out var shaElement) ? shaElement.GetString() : null;
        var size = server.TryGetProperty("size", out var sizeElement) && sizeElement.TryGetInt64(out var parsedSize)
            ? parsedSize
            : 0L;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.EndsWith(".mojang.com", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(sha1) || !Regex.IsMatch(sha1, @"^[a-fA-F0-9]{40}$") ||
            size <= 0)
            throw new InvalidDataException($"Metadata Minecraft {version} có thông tin server jar không hợp lệ.");

        var cacheDirectory = Path.Combine(DataRootFor(instance), "cache");
        Directory.CreateDirectory(cacheDirectory);
        var destination = Path.Combine(cacheDirectory, $"{version}-server.jar");
        var problem = await GetLibraryFileProblemAsync(destination, size, sha1, ct).ConfigureAwait(false);
        if (problem == null)
        {
            log?.Invoke($"[Rust] Server jar Minecraft {version} trong cache đã đúng kích thước và SHA-1 {sha1}.");
            return destination;
        }

        status?.Invoke($"Đang tải và xác minh server jar Minecraft {version}...");
        log?.Invoke($"[Rust] Cần tải server jar Minecraft {version}: {problem}");
        var temporary = destination + ".kittydy0-download";
        try
        {
            using var response = await MinecraftLibraryHttp.GetAsync(
                uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.LongLength != size)
                throw new InvalidDataException(
                    $"Kích thước server jar Minecraft {version} không khớp. Cần {size}, nhận {bytes.LongLength} byte.");

            var actualSha1 = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(bytes));
            if (!actualSha1.Equals(sha1, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"SHA-1 server jar Minecraft {version} không khớp metadata Mojang. Cần {sha1}, nhận {actualSha1}.");

            await File.WriteAllBytesAsync(temporary, bytes, ct).ConfigureAwait(false);
            var temporaryProblem = await GetLibraryFileProblemAsync(temporary, size, sha1, ct).ConfigureAwait(false);
            if (temporaryProblem != null)
                throw new InvalidDataException($"Server jar tạm chưa qua xác minh: {temporaryProblem}.");

            File.Move(temporary, destination, overwrite: true);
            log?.Invoke($"[Rust] Đã tải và xác minh server jar Minecraft {version} (SHA-1 {actualSha1}).");
            return destination;
        }
        catch
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            throw;
        }
    }

    private static string FindBuildDirectory(string statusOutput)
    {
        var match = Regex.Match(statusOutput,
            @"(?im)^\s*needs preparing:\s*(.+?)\s*$");
        if (!match.Success)
            throw new InvalidOperationException("Sunrise không cung cấp đường dẫn tài nguyên Horizon cần Prepare.");

        var resourcesDirectory = Path.GetFullPath(match.Groups[1].Value.Trim().Trim('"'));
        // <build>/.local/horizon-client/<version> -> <build>
        var buildDirectory = Path.GetFullPath(Path.Combine(resourcesDirectory, "..", "..", ".."));
        var lockPath = Path.Combine(buildDirectory, "research-lock.json");
        if (!File.Exists(lockPath))
            throw new FileNotFoundException(
                "Build Horizon thiếu research-lock.json; hãy cài lại đúng gói build chính thức.",
                lockPath);
        return buildDirectory;
    }

    /// <summary>
    /// Downloads the exact Mojang version manifest pinned by this Horizon build.
    /// The manifest is stored inside the build's private .local/minecraft cache, as required
    /// by horizon-prepare; the user's version files are never written outside this instance.
    /// </summary>
    private async Task<string> EnsurePinnedMinecraftManifestAsync(
        string buildDirectory,
        Action<string>? log,
        Action<string>? status,
        CancellationToken ct)
    {
        var lockPath = Path.Combine(buildDirectory, "research-lock.json");
        using var lockDocument = JsonDocument.Parse(
            await File.ReadAllTextAsync(lockPath, ct).ConfigureAwait(false));

        if (!lockDocument.RootElement.TryGetProperty("minecraft", out var minecraft) ||
            !minecraft.TryGetProperty("version", out var versionElement) ||
            !minecraft.TryGetProperty("manifest_sha1", out var hashElement))
            throw new InvalidDataException("research-lock.json không có version hoặc manifest_sha1 của Minecraft.");

        var version = versionElement.GetString();
        var pinnedSha1 = hashElement.GetString();
        if (string.IsNullOrWhiteSpace(version) ||
            !Regex.IsMatch(version, @"^[A-Za-z0-9._-]+$") ||
            string.IsNullOrWhiteSpace(pinnedSha1) ||
            !Regex.IsMatch(pinnedSha1, @"^[a-fA-F0-9]{40}$"))
            throw new InvalidDataException("Thông tin phiên bản hoặc SHA-1 trong research-lock.json không hợp lệ.");

        var acceptedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { pinnedSha1 };
        if (minecraft.TryGetProperty("accepted_manifest_sha1", out var accepted) &&
            accepted.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in accepted.EnumerateArray())
            {
                var hash = item.GetString();
                if (!string.IsNullOrWhiteSpace(hash) && Regex.IsMatch(hash, @"^[a-fA-F0-9]{40}$"))
                    acceptedHashes.Add(hash);
            }
        }

        var manifestPath = Path.Combine(
            buildDirectory, ".local", "minecraft", version, "manifest.json");
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);

        if (File.Exists(manifestPath))
        {
            var existing = await File.ReadAllBytesAsync(manifestPath, ct).ConfigureAwait(false);
            var existingSha1 = Convert.ToHexString(
                System.Security.Cryptography.SHA1.HashData(existing));
            if (acceptedHashes.Contains(existingSha1))
            {
                log?.Invoke($"[Rust] Metadata Minecraft {version} trong cache Horizon đã hợp lệ (SHA-1 {existingSha1}).");
                return manifestPath;
            }
        }

        var url = $"https://piston-meta.mojang.com/v1/packages/{pinnedSha1}/{version}.json";
        status?.Invoke($"Đang tải metadata Mojang Minecraft {version}...");
        using var response = await MinecraftLibraryHttp.GetAsync(
            url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var actualSha1 = Convert.ToHexString(
            System.Security.Cryptography.SHA1.HashData(bytes));
        if (!actualSha1.Equals(pinnedSha1, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"Metadata Mojang tải về không khớp SHA-1 Horizon. Mong đợi {pinnedSha1}, nhận {actualSha1}.");

        using (var manifestDocument = JsonDocument.Parse(bytes))
        {
            if (!manifestDocument.RootElement.TryGetProperty("id", out var idElement) ||
                !string.Equals(idElement.GetString(), version, StringComparison.Ordinal))
                throw new InvalidDataException($"Metadata Mojang không phải phiên bản Minecraft {version}.");
            if (!manifestDocument.RootElement.TryGetProperty("libraries", out var libraries) ||
                libraries.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Metadata Mojang không chứa danh sách thư viện hợp lệ.");
        }

        var temporary = manifestPath + ".kittydy0-download";
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, ct).ConfigureAwait(false);
            File.Move(temporary, manifestPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            throw;
        }

        log?.Invoke($"[Rust] Đã tải metadata Mojang Minecraft {version} và xác minh SHA-1 {actualSha1}.");
        return manifestPath;
    }

    /// <summary>
    /// Restores the shared Minecraft version JSON and Horizon's private manifest from the
    /// byte-exact Mojang version manifest. The shared file is backed up before its first overwrite.
    /// </summary>
    private async Task EnsureOriginalMojangVersionJsonAsync(
        string minecraftDirectory,
        string buildDirectory,
        string pinnedManifestPath,
        Action<string>? log,
        Action<string>? status,
        CancellationToken ct)
    {
        var originalBytes = await File.ReadAllBytesAsync(pinnedManifestPath, ct).ConfigureAwait(false);
        using var pinnedDocument = JsonDocument.Parse(originalBytes);
        var version = pinnedDocument.RootElement.GetProperty("id").GetString();
        if (string.IsNullOrWhiteSpace(version) ||
            !Regex.IsMatch(version, @"^[A-Za-z0-9._-]+$"))
            throw new InvalidDataException("Không xác định được ID phiên bản từ metadata Mojang đã ghim.");

        var lockPath = Path.Combine(buildDirectory, "research-lock.json");
        using var lockDocument = JsonDocument.Parse(
            await File.ReadAllTextAsync(lockPath, ct).ConfigureAwait(false));
        var minecraftLock = lockDocument.RootElement.GetProperty("minecraft");
        var expectedSha1 = minecraftLock.GetProperty("manifest_sha1").GetString();
        if (string.IsNullOrWhiteSpace(expectedSha1) ||
            !Regex.IsMatch(expectedSha1, @"^[a-fA-F0-9]{40}$"))
            throw new InvalidDataException("SHA-1 phiên bản Minecraft trong research-lock.json không hợp lệ.");

        var acceptedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { expectedSha1 };
        if (minecraftLock.TryGetProperty("accepted_manifest_sha1", out var accepted) &&
            accepted.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in accepted.EnumerateArray())
            {
                var hash = item.GetString();
                if (!string.IsNullOrWhiteSpace(hash) && Regex.IsMatch(hash, @"^[a-fA-F0-9]{40}$"))
                    acceptedHashes.Add(hash);
            }
        }

        var pinnedHash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(originalBytes));
        if (!acceptedHashes.Contains(pinnedHash))
            throw new InvalidDataException(
                $"Metadata Horizon Minecraft {version} không khớp SHA-1 đã ghim. " +
                $"Cần {expectedSha1}, nhận {pinnedHash}. Không ghi đè file.");
        if (!string.Equals(version, minecraftLock.GetProperty("version").GetString(), StringComparison.Ordinal))
            throw new InvalidDataException("Metadata Minecraft đã ghim không khớp phiên bản trong research-lock.json.");

        var sharedJsonPath = Path.Combine(minecraftDirectory, "versions", version, version + ".json");
        var privateManifestPath = Path.Combine(buildDirectory, ".local", "minecraft", version, "manifest.json");

        static async Task<string?> GetSha1Async(string path, CancellationToken token)
        {
            if (!File.Exists(path)) return null;
            var bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
            return Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(bytes));
        }

        var sharedHash = await GetSha1Async(sharedJsonPath, ct).ConfigureAwait(false);
        var privateHash = await GetSha1Async(privateManifestPath, ct).ConfigureAwait(false);
        var sharedOk = sharedHash != null && acceptedHashes.Contains(sharedHash);
        var privateOk = privateHash != null && acceptedHashes.Contains(privateHash);

        if (sharedOk)
            log?.Invoke($"[Rust] JSON Minecraft {version} trong .minecraft đã đúng SHA-1 {sharedHash}; không cần khôi phục.");
        if (privateOk)
            log?.Invoke($"[Rust] Manifest Minecraft {version} riêng của Horizon đã đúng SHA-1 {privateHash}.");

        if (sharedOk && privateOk) return;

        status?.Invoke($"Đang xác minh và khôi phục JSON Minecraft {version} đã ghim cho Horizon...");
        log?.Invoke(
            $"[Rust] Dùng metadata {version} đã tải và xác minh theo research-lock của Horizon " +
            $"(SHA-1 {pinnedHash}); không phụ thuộc catalog Mojang có thể được cập nhật lại.");

        if (!sharedOk)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(sharedJsonPath)!);
            if (File.Exists(sharedJsonPath))
            {
                var backupPath = sharedJsonPath + ".bak";
                if (!File.Exists(backupPath))
                {
                    File.Copy(sharedJsonPath, backupPath, overwrite: false);
                    log?.Invoke($"[Rust] Đã sao lưu JSON cũ: {backupPath}");
                }
            }

            await File.WriteAllBytesAsync(sharedJsonPath, originalBytes, ct).ConfigureAwait(false);
            log?.Invoke($"[Rust] Đã khôi phục {sharedJsonPath}; SHA-1 {pinnedHash}.");
        }

        if (!privateOk)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(privateManifestPath)!);
            await File.WriteAllBytesAsync(privateManifestPath, originalBytes, ct).ConfigureAwait(false);
            log?.Invoke($"[Rust] Đã khôi phục manifest Horizon {privateManifestPath}; SHA-1 {pinnedHash}.");
        }

        var finalSharedHash = await GetSha1Async(sharedJsonPath, ct).ConfigureAwait(false);
        var finalPrivateHash = await GetSha1Async(privateManifestPath, ct).ConfigureAwait(false);
        if (finalSharedHash == null || !acceptedHashes.Contains(finalSharedHash) ||
            finalPrivateHash == null || !acceptedHashes.Contains(finalPrivateHash))
            throw new InvalidDataException(
                $"Khôi phục metadata Minecraft {version} chưa đạt SHA-1 yêu cầu. " +
                $"Shared={finalSharedHash ?? "missing"}, Horizon={finalPrivateHash ?? "missing"}, " +
                $"cần một trong các SHA-1 đã ghim: {string.Join(", ", acceptedHashes)}.");

        log?.Invoke($"[Rust] Hoàn tất: cả hai JSON Minecraft {version} đều đúng SHA-1 đã ghim {pinnedHash}.");
    }

    private static async Task EnsureInstanceDataIsolatedAsync(
        Instance instance,
        Action<string>? log,
        Action<string>? status,
        CancellationToken ct)
    {
        if (instance.RustDataIsolated) return;

        var sharedRoot = Path.Combine(AppPaths.Root, "horizon-rust");
        var instanceRoot = Path.Combine(instance.Dir, "rust");
        status?.Invoke("Đang chuyển dữ liệu Rust cũ vào thư mục riêng của instance...");

        await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(instanceRoot);
            if (Directory.Exists(sharedRoot))
                CopyMissingFiles(sharedRoot, instanceRoot, ct);
        }, ct).ConfigureAwait(false);

        instance.RustDataIsolated = true;
        InstanceStore.Save(instance);
        log?.Invoke($"[Rust] Đã chuyển instance sang dữ liệu riêng: {instanceRoot}. Dữ liệu dùng chung cũ vẫn được giữ nguyên.");
    }

    private static void CopyMissingFiles(string source, string destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(destination);

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            ct.ThrowIfCancellationRequested();
            if (Path.GetFileName(directory).Equals("sessions", StringComparison.OrdinalIgnoreCase))
                continue;
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                continue;
            CopyMissingFiles(directory, Path.Combine(destination, Path.GetFileName(directory)), ct);
        }

        foreach (var file in Directory.EnumerateFiles(source))
        {
            ct.ThrowIfCancellationRequested();
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                continue;
            var target = Path.Combine(destination, Path.GetFileName(file));
            if (!File.Exists(target)) File.Copy(file, target, overwrite: false);
        }
    }

    /// <summary>
    /// Verifies and repairs every Mojang artifact required by the current Windows x64 platform.
    /// Platform rules are evaluated before downloads; every written file is checked again afterward.
    /// </summary>
    private async Task EnsureMinecraftLibrariesAsync(
        string minecraftDirectory,
        string manifestPath,
        Action<string>? log,
        Action<string>? status,
        CancellationToken ct)
    {
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException("Không tìm thấy metadata Minecraft đã xác minh cho Horizon.", manifestPath);

        using var document = JsonDocument.Parse(
            await File.ReadAllBytesAsync(manifestPath, ct).ConfigureAwait(false));
        if (!document.RootElement.TryGetProperty("libraries", out var libraries) ||
            libraries.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Metadata Minecraft không có danh sách libraries hợp lệ.");

        var librariesRoot = Path.GetFullPath(Path.Combine(minecraftDirectory, "libraries"));
        Directory.CreateDirectory(librariesRoot);
        var rootPrefix = librariesRoot.EndsWith(Path.DirectorySeparatorChar)
            ? librariesRoot
            : librariesRoot + Path.DirectorySeparatorChar;

        var artifacts = new List<(string Name, string RelativePath, string Url, string Sha1, long Size)>();
        var skippedForPlatform = 0;
        foreach (var library in libraries.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();

            var name = library.TryGetProperty("name", out var nameValue)
                ? nameValue.GetString() ?? "(không có tên)"
                : "(không có tên)";

            if (!IsLibraryAllowedForWindowsX64(library))
            {
                skippedForPlatform++;
                log?.Invoke($"[Rust] Bỏ qua thư viện không áp dụng cho Windows x64: {name}");
                continue;
            }

            if (!library.TryGetProperty("downloads", out var downloads) ||
                downloads.ValueKind != JsonValueKind.Object ||
                !downloads.TryGetProperty("artifact", out var artifact) ||
                artifact.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException(
                    $"Thư viện áp dụng cho Windows x64 nhưng thiếu downloads.artifact: {name}. " +
                    "Launcher dừng để không báo hoàn tất khi chưa xác minh được file.");
            }

            var relativePath = artifact.TryGetProperty("path", out var pathValue)
                ? pathValue.GetString() ?? ""
                : "";
            var url = artifact.TryGetProperty("url", out var urlValue)
                ? urlValue.GetString() ?? ""
                : "";
            var sha1 = artifact.TryGetProperty("sha1", out var shaValue)
                ? shaValue.GetString() ?? ""
                : "";
            var size = artifact.TryGetProperty("size", out var sizeValue) &&
                       sizeValue.TryGetInt64(out var parsedSize)
                ? parsedSize
                : 0L;

            if (string.IsNullOrWhiteSpace(relativePath))
                throw new InvalidDataException($"Metadata thiếu artifact.path cho thư viện: {name}");
            if (IsUnsupportedNativeArchitecturePath(relativePath))
            {
                skippedForPlatform++;
                log?.Invoke($"[Rust] Bỏ qua artifact native arm64/x86 không dùng trên Windows x64: {relativePath}");
                continue;
            }
            if (string.IsNullOrWhiteSpace(sha1) || !Regex.IsMatch(sha1, @"^[a-fA-F0-9]{40}$") || size <= 0)
                throw new InvalidDataException($"Metadata thiếu SHA-1/kích thước hợp lệ cho thư viện: {name} ({relativePath})");
            if (string.IsNullOrWhiteSpace(url))
                throw new InvalidDataException($"Metadata thiếu artifact.url cho thư viện: {name} ({relativePath})");

            var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar)
                                          .Replace('\\', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(normalized) ||
                normalized.Split(Path.DirectorySeparatorChar).Any(part => part == ".." || part.Length == 0))
                throw new InvalidDataException("Đường dẫn thư viện không an toàn: " + relativePath);

            var destination = Path.GetFullPath(Path.Combine(librariesRoot, normalized));
            if (!destination.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Thư viện nằm ngoài thư mục .minecraft: " + relativePath);

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps ||
                !uri.Host.Equals("libraries.minecraft.net", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    "Nguồn tải thư viện không phải libraries.minecraft.net chính thức: " + relativePath);

            artifacts.Add((name, relativePath, uri.AbsoluteUri, sha1, size));
        }

        if (artifacts.Count == 0)
            throw new InvalidDataException(
                "Metadata không có artifact nào áp dụng cho Windows x64; không thể xác nhận thư viện Minecraft.");

        // Duplicate paths must refer to identical bytes; otherwise the manifest is inconsistent.
        var uniqueArtifacts = new Dictionary<string, (string Name, string RelativePath, string Url, string Sha1, long Size)>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var artifact in artifacts)
        {
            if (uniqueArtifacts.TryGetValue(artifact.RelativePath, out var previous))
            {
                if (!previous.Sha1.Equals(artifact.Sha1, StringComparison.OrdinalIgnoreCase) ||
                    previous.Size != artifact.Size)
                    throw new InvalidDataException(
                        $"Metadata khai báo trùng đường dẫn nhưng khác SHA-1/kích thước: {artifact.RelativePath}");
                continue;
            }

            uniqueArtifacts.Add(artifact.RelativePath, artifact);
        }

        var checkedCount = 0;
        var repaired = 0;
        foreach (var artifact in uniqueArtifacts.Values)
        {
            ct.ThrowIfCancellationRequested();
            checkedCount++;

            var normalized = artifact.RelativePath.Replace('/', Path.DirectorySeparatorChar)
                                                  .Replace('\\', Path.DirectorySeparatorChar);
            var destination = Path.GetFullPath(Path.Combine(librariesRoot, normalized));
            var problem = await GetLibraryFileProblemAsync(
                destination, artifact.Size, artifact.Sha1, ct).ConfigureAwait(false);

            if (problem == null)
            {
                log?.Invoke($"[Rust] Đã xác minh thư viện ({checkedCount}/{uniqueArtifacts.Count}): {artifact.RelativePath}");
                continue;
            }

            log?.Invoke($"[Rust] Cần tải/sửa thư viện ({checkedCount}/{uniqueArtifacts.Count}): {artifact.RelativePath} — {problem}");
            status?.Invoke($"Đang tải/sửa thư viện Minecraft ({checkedCount}/{uniqueArtifacts.Count}): {Path.GetFileName(destination)}");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

            var temporary = destination + ".kittydy0-download";
            try
            {
                var bytes = await MinecraftLibraryHttp.GetByteArrayAsync(artifact.Url, ct).ConfigureAwait(false);
                if (bytes.LongLength != artifact.Size)
                    throw new InvalidDataException(
                        $"Kích thước thư viện tải về không khớp: {artifact.RelativePath}. " +
                        $"Mong đợi {artifact.Size}, nhận {bytes.LongLength} byte.");

                var downloadedSha1 = Convert.ToHexString(
                    System.Security.Cryptography.SHA1.HashData(bytes));
                if (!downloadedSha1.Equals(artifact.Sha1, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(
                        $"SHA-1 thư viện tải về không khớp: {artifact.RelativePath}. " +
                        $"Mong đợi {artifact.Sha1}, nhận {downloadedSha1}.");

                await File.WriteAllBytesAsync(temporary, bytes, ct).ConfigureAwait(false);
                var temporaryProblem = await GetLibraryFileProblemAsync(
                    temporary, artifact.Size, artifact.Sha1, ct).ConfigureAwait(false);
                if (temporaryProblem != null)
                    throw new InvalidDataException(
                        $"File tạm thư viện không vượt qua xác minh: {artifact.RelativePath} — {temporaryProblem}");

                File.Move(temporary, destination, overwrite: true);
                var finalProblem = await GetLibraryFileProblemAsync(
                    destination, artifact.Size, artifact.Sha1, ct).ConfigureAwait(false);
                if (finalProblem != null)
                    throw new InvalidDataException(
                        $"Đã ghi thư viện nhưng file đích vẫn không hợp lệ: {artifact.RelativePath} — {finalProblem}");

                repaired++;
                log?.Invoke($"[Rust] Đã tải, xác minh SHA-1 và lưu thư viện: {artifact.RelativePath}");
            }
            catch
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
                throw;
            }
        }

        // Final pass: never emit a success summary if any required artifact is still absent or invalid.
        var remaining = new List<string>();
        foreach (var artifact in uniqueArtifacts.Values)
        {
            ct.ThrowIfCancellationRequested();
            var destination = Path.Combine(
                librariesRoot,
                artifact.RelativePath.Replace('/', Path.DirectorySeparatorChar)
                                     .Replace('\\', Path.DirectorySeparatorChar));
            var problem = await GetLibraryFileProblemAsync(
                destination, artifact.Size, artifact.Sha1, ct).ConfigureAwait(false);
            if (problem != null)
                remaining.Add($"{artifact.RelativePath} ({problem})");
        }

        if (remaining.Count > 0)
        {
            var details = string.Join("; ", remaining.Take(10));
            throw new InvalidDataException(
                $"Còn {remaining.Count} thư viện Minecraft thiếu hoặc sai sau khi kiểm tra lần cuối: {details}");
        }

        log?.Invoke(
            $"[Rust] Đã kiểm tra và xác minh đủ {uniqueArtifacts.Count} thư viện/artifact Windows x64; " +
            $"đã tải/sửa {repaired}; bỏ qua {skippedForPlatform} artifact không áp dụng.");
    }

    /// <summary>
    /// Minecraft rules are ordered: the last matching rule determines whether a library is allowed.
    /// The target platform is the launcher's Windows x64 runtime (amd64).
    /// </summary>
    private static bool IsLibraryAllowedForWindowsX64(JsonElement library)
    {
        if (!library.TryGetProperty("rules", out var rules))
            return true;
        if (rules.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Trường rules của một thư viện Minecraft không phải mảng.");

        var allowed = false;
        const string osName = "windows";
        const string osArchitecture = "amd64";
        var osVersion = Environment.OSVersion.Version.ToString();

        foreach (var rule in rules.EnumerateArray())
        {
            if (!rule.TryGetProperty("action", out var actionValue))
                throw new InvalidDataException("Một rule Minecraft bị thiếu action.");
            var action = actionValue.GetString();
            if (!string.Equals(action, "allow", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(action, "disallow", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Action trong rules Minecraft không hợp lệ: " + action);

            var matches = true;
            if (rule.TryGetProperty("os", out var os) && os.ValueKind == JsonValueKind.Object)
            {
                if (os.TryGetProperty("name", out var nameValue) &&
                    !string.Equals(nameValue.GetString(), osName, StringComparison.OrdinalIgnoreCase))
                    matches = false;

                if (matches && os.TryGetProperty("arch", out var archValue))
                {
                    var pattern = archValue.GetString();
                    if (!string.IsNullOrWhiteSpace(pattern) &&
                        !Regex.IsMatch(osArchitecture, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                        matches = false;
                }

                if (matches && os.TryGetProperty("version", out var versionValue))
                {
                    var pattern = versionValue.GetString();
                    if (!string.IsNullOrWhiteSpace(pattern) &&
                        !Regex.IsMatch(osVersion, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                        matches = false;
                }
            }

            if (matches)
                allowed = string.Equals(action, "allow", StringComparison.OrdinalIgnoreCase);
        }

        return allowed;
    }

    private static bool IsUnsupportedNativeArchitecturePath(string relativePath)
    {
        // Mojang sometimes publishes platform-native entries as separate libraries with
        // an OS rule only; filter the explicitly named ARM64 and 32-bit x86 artifacts too.
        return Regex.IsMatch(
            relativePath.Replace('\\', '/'),
            @"(?i)(?:^|[-_/])(?:arm64|aarch64|i[3-6]86)(?:[-_/.]|$)|(?:^|[-_/])x86(?![_-]?64)(?:[-_/.]|$)");
    }

    private static async Task<string?> GetLibraryFileProblemAsync(
        string path,
        long expectedSize,
        string expectedSha1,
        CancellationToken ct)
    {
        if (!File.Exists(path))
            return "file chưa tồn tại";

        var info = new FileInfo(path);
        if (info.Length != expectedSize)
            return $"sai kích thước (cần {expectedSize}, hiện {info.Length} byte)";

        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        using var sha1 = System.Security.Cryptography.SHA1.Create();
        var actualSha1 = Convert.ToHexString(
            await sha1.ComputeHashAsync(stream, ct).ConfigureAwait(false));
        if (!actualSha1.Equals(expectedSha1, StringComparison.OrdinalIgnoreCase))
            return $"sai SHA-1 (cần {expectedSha1}, hiện {actualSha1})";

        return null;
    }

    private async Task<string> EnsureJdk25HomeAsync(
        Instance instance,
        Action<string>? log,
        Action<string>? status,
        CancellationToken ct)
    {
        var java = new JavaManager(message => log?.Invoke("[Java] " + message));
        string? javaExe = null;
        if (!instance.RustDataIsolated)
        {
            try
            {
                javaExe = await java.ResolveAsync(
                    25,
                    JavaSourceKind.System,
                    "",
                    (percent, message) => status?.Invoke(message),
                    ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // No Java 25 system installation; use the managed Microsoft JDK below.
            }
        }

        static bool IsJdk(string? exe)
        {
            if (string.IsNullOrWhiteSpace(exe)) return false;
            var bin = Path.GetDirectoryName(exe);
            return bin != null && File.Exists(Path.Combine(bin, "javac.exe"));
        }

        if (!IsJdk(javaExe))
        {
            status?.Invoke("Đang tải Microsoft OpenJDK 25 (JDK)...");
            try
            {
                javaExe = await java.EnsureMicrosoftJdkAsync(
                    25,
                    (percent, message) => status?.Invoke(message),
                    ct,
                    instance.RustDataIsolated ? Path.Combine(DataRootFor(instance), "java") : null).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "Không tải được Microsoft OpenJDK 25. Kiểm tra kết nối mạng và dung lượng ổ đĩa rồi thử lại.", ex);
            }
        }

        if (!IsJdk(javaExe))
            throw new InvalidOperationException("Không tìm thấy javac.exe trong JDK 25. Hãy cài Microsoft JDK 25 rồi thử lại.");

        var javaBin = Path.GetDirectoryName(javaExe)!;
        return Directory.GetParent(javaBin)?.FullName
            ?? throw new InvalidOperationException("Không xác định được thư mục gốc của JDK 25.");
    }

    public Process StartGame(
        Instance instance,
        string offlineName,
        MSession? microsoftSession,
        RustGraphicsSettings graphicsSettings,
        bool useAlternative,
        Action<string>? log)
    {
        if (!IsAvailable)
            throw new FileNotFoundException("Không tìm thấy sunrise-cli.exe.", CliPath);

        var args = new List<string>
        {
            "--data-dir", DataRootFor(instance),
            "--instance", SafeInstanceId(instance.Id)
        };
        string? sessionFile = null;

        if (microsoftSession != null)
        {
            sessionFile = WriteTemporarySession(instance, microsoftSession);
            args.Add("--session");
            args.Add(sessionFile);
        }
        else
        {
            args.Add("--offline");
            args.Add("--name");
            args.Add(offlineName);
        }
        args.Add("play");

        var info = CreateStartInfo(args);
        if (useAlternative)
            ApplyAlternativeEnvironment(info, graphicsSettings.AlternativeEnv, log);

        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        if (sessionFile != null)
            process.Exited += (_, _) => TryDelete(sessionFile);

        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) log?.Invoke("[Rust] " + e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) log?.Invoke("[Rust] " + e.Data);
        };

        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Windows không khởi chạy được Sunrise CLI.");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return process;
        }
        catch
        {
            if (sessionFile != null) TryDelete(sessionFile);
            process.Dispose();
            throw;
        }
    }

    internal static void ApplyAlternativeEnvironment(
        ProcessStartInfo info,
        string? environmentText,
        Action<string>? log)
    {
        if (string.IsNullOrWhiteSpace(environmentText)) return;

        var lines = environmentText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;

            var equalsAt = line.IndexOf('=');
            if (equalsAt <= 0)
                throw new InvalidOperationException(
                    $"AlternativeEnv dòng {i + 1} không hợp lệ. Dùng định dạng KEY=VALUE.");

            var key = line[..equalsAt].Trim();
            var value = line[(equalsAt + 1)..];
            if (!Regex.IsMatch(key, @"^[A-Za-z_][A-Za-z0-9_]*$"))
                throw new InvalidOperationException(
                    $"Tên biến môi trường ở AlternativeEnv dòng {i + 1} không hợp lệ: {key}");

            info.Environment[key] = value;
            // Do not print values: environment entries may contain private paths or tokens.
            log?.Invoke($"[Rust] Đã áp dụng biến môi trường Alternative: {key}");
        }
    }

    private void WriteConfig(
        Instance instance,
        string playerName,
        bool microsoft,
        string? javaHome,
        string? alternativeArgs)
    {
        var id = SafeInstanceId(instance.Id);
        var config = new
        {
            settings = new
            {
                minecraft_dir = Path.GetFullPath(instance.GameDir),
                java_home = javaHome,
                copy_sounds = true,
                player_name = playerName,
                account = microsoft ? "microsoft" : "offline",
                session = (object?)null,
                last_build = (string?)null
            },
            instances = new[]
            {
                new
                {
                    id,
                    name = instance.Name,
                    game_dir = Path.GetFullPath(instance.GameDir),
                    build_tag = (string?)null,
                    world = (string?)null,
                    seed = (string?)null,
                    render_distance = 12,
                    width = 1280,
                    height = 720,
                    fullscreen = false,
                    creative = false,
                    // Sunrise CLI reads this field and passes it to Horizon's Launch API.
                    // Keep it empty unless Alternative mode was selected for this launch.
                    extra_args = alternativeArgs ?? "",
                    connect = (string?)null,
                    last_played = (ulong?)null,
                    play_seconds = 0UL
                }
            },
            selected_instance = id
        };

        var dataRoot = DataRootFor(instance);
        Directory.CreateDirectory(dataRoot);
        File.WriteAllText(
            Path.Combine(dataRoot, "sunrise.json"),
            JsonSerializer.Serialize(config, JsonOptions),
            new UTF8Encoding(false));
    }

    private string WriteTemporarySession(Instance instance, MSession session)
    {
        if (string.IsNullOrWhiteSpace(session.Username) ||
            string.IsNullOrWhiteSpace(session.UUID) ||
            string.IsNullOrWhiteSpace(session.AccessToken))
            throw new InvalidOperationException("Phiên Microsoft trong KittyDy0 chưa đầy đủ. Hãy đăng nhập lại.");

        var xuid = typeof(MSession).GetProperty("Xuid")?.GetValue(session)?.ToString()
            ?? typeof(MSession).GetProperty("XUID")?.GetValue(session)?.ToString();
        var payload = new
        {
            name = session.Username,
            uuid = session.UUID.Replace("-", "", StringComparison.Ordinal),
            access_token = session.AccessToken,
            user_type = "msa",
            xuid = string.IsNullOrWhiteSpace(xuid) ? null : xuid
        };

        var sessionsRoot = SessionsRootFor(instance);
        Directory.CreateDirectory(sessionsRoot);
        var path = Path.Combine(sessionsRoot, "session-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(payload), new UTF8Encoding(false));
        return path;
    }

    private async Task<string> RunCliAsync(
        Instance instance,
        IReadOnlyList<string> arguments,
        Action<string>? log,
        CancellationToken ct)
    {
        var info = CreateStartInfo(new[] { "--data-dir", DataRootFor(instance) }.Concat(arguments));
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;

        using var process = new Process { StartInfo = info };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (stdout) stdout.AppendLine(e.Data);
            log?.Invoke("[Rust] " + e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (stderr) stderr.AppendLine(e.Data);
            log?.Invoke("[Rust] " + e.Data);
        };

        if (!process.Start())
            throw new InvalidOperationException("Windows không khởi chạy được sunrise-cli.exe.");

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var registration = ct.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            process.WaitForExit();
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        string output;
        string errors;
        lock (stdout) output = stdout.ToString();
        lock (stderr) errors = stderr.ToString();

        if (process.ExitCode != 0)
        {
            var detail = (errors + Environment.NewLine + output).Trim();
            if (detail.Length > 2200) detail = detail[^2200..];
            var exitCode = process.ExitCode;
            var exitHex = unchecked((uint)exitCode);
            var crashHint = exitHex == 0xC0000005
                ? Environment.NewLine +
                  "Gợi ý: 0xC0000005 là Access Violation. Kiểm tra driver GPU/Vulkan, lớp phủ (overlay), " +
                  "các biến AlternativeEnv và tham số AlternativeArgs; thử Auto hoặc Vanilla để đối chiếu."
                : "";
            throw new InvalidOperationException(
                $"Sunrise CLI ExitCode: decimal {exitCode}, uint {exitHex}, hex 0x{exitHex:X8}." +
                crashHint +
                (detail.Length == 0 ? "" : Environment.NewLine + detail));
        }
        return output;
    }

    private static async Task RunHorizonPrepareAsync(
        string buildDirectory,
        string minecraftDirectory,
        string javaHome,
        string serverJar,
        Action<string>? log,
        CancellationToken ct)
    {
        var preparePath = Path.Combine(buildDirectory, "horizon-prepare.exe");
        if (!File.Exists(preparePath))
            throw new FileNotFoundException(
                "Build Horizon không có horizon-prepare.exe; hãy cài lại build chính thức.", preparePath);

        var info = new ProcessStartInfo
        {
            FileName = preparePath,
            WorkingDirectory = buildDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[]
        {
            "--prepare", "--root", buildDirectory,
            "--minecraft-dir", minecraftDirectory,
            "--server-jar", serverJar
        })
            info.ArgumentList.Add(argument);

        var javaBin = Path.Combine(javaHome, "bin");
        info.Environment["JAVA_HOME"] = javaHome;
        info.Environment["PATH"] = javaBin + Path.PathSeparator +
            (info.Environment.TryGetValue("PATH", out var existingPath)
                ? existingPath
                : Environment.GetEnvironmentVariable("PATH") ?? "");

        using var process = new Process { StartInfo = info };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (stdout) stdout.AppendLine(e.Data);
            log?.Invoke("[Rust] " + e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (stderr) stderr.AppendLine(e.Data);
            log?.Invoke("[Rust] " + e.Data);
        };

        if (!process.Start())
            throw new InvalidOperationException("Windows không khởi chạy được horizon-prepare.exe.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var registration = ct.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        });

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            process.WaitForExit();
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        if (process.ExitCode != 0)
        {
            string standardOutput;
            string standardError;
            lock (stdout) standardOutput = stdout.ToString();
            lock (stderr) standardError = stderr.ToString();
            var detail = (standardError + Environment.NewLine + standardOutput).Trim();
            if (detail.Length > 2200) detail = detail[^2200..];
            throw new InvalidOperationException(
                $"Horizon Prepare thất bại (ExitCode {process.ExitCode})." +
                (detail.Length == 0 ? "" : Environment.NewLine + detail));
        }
    }

    private ProcessStartInfo CreateStartInfo(IEnumerable<string> arguments)
    {
        var info = new ProcessStartInfo
        {
            FileName = CliPath,
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    private static string SafeInstanceId(string id)
    {
        var safe = Regex.Replace(id ?? "", @"[^A-Za-z0-9_-]", "_");
        return string.IsNullOrWhiteSpace(safe) ? "main" : safe;
    }

    private void CleanupOldSessionFiles(Instance instance)
    {
        try
        {
            foreach (var file in Directory.GetFiles(SessionsRootFor(instance), "session-*.json"))
                if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-1))
                    TryDelete(file);
        }
        catch { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

