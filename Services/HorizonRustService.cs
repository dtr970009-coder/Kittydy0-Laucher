using CmlLib.Core;
using CmlLib.Core.Auth;
using System.Security.Cryptography;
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
    private static readonly HttpClient VanillaHttp = CreateVanillaHttpClient();

    private static HttpClient CreateVanillaHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("KittyDy0Launcher/1.0");
        return client;
    }

    private static readonly Regex BuildRow = new(
        @"(?m)^\s*>\s*(?<tag>[A-Za-z0-9._-]+)\s+\d+(?:\.\d+)?\s+MB",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Horizon pins this exact Mojang package manifest for Minecraft 26.3.
    // The regular Mojang version JSON is not interchangeable with this file.
    private const string HorizonManifestUrl =
        "https://piston-meta.mojang.com/v1/packages/11f1aefe473eefba0af62e3286c33b692807b2eb/26.3.json";
    private const string HorizonManifestSha1 = "11f1aefe473eefba0af62e3286c33b692807b2eb";


    public string CliPath => Path.Combine(AppContext.BaseDirectory, "sunrise-cli.exe");
    private string DataRoot => Path.Combine(AppPaths.Root, "horizon-rust");
    private string SessionsRoot => Path.Combine(DataRoot, "sessions");
    public bool IsAvailable => File.Exists(CliPath);

    /// <summary>Thư mục Minecraft mặc định mà Sunrise/Horizon đọc theo cấu hình hiện tại.</summary>
    public string MinecraftDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");

    public async Task<string> EnsureReadyAsync(
        Instance instance,
        string playerName,
        bool microsoft,
        Action<string>? log,
        Action<string>? status,
        CancellationToken ct)
    {
        if (!IsAvailable)
            throw new FileNotFoundException(
                "Thiếu sunrise-cli.exe. Hãy cài lại KittyDy0 Launcher từ bản build mới nhất.", CliPath);

        if (!Regex.IsMatch(playerName, "^[A-Za-z0-9_]{3,16}$"))
            throw new InvalidOperationException("Tên người chơi phải dài 3–16 ký tự: chữ, số hoặc dấu gạch dưới.");

        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(SessionsRoot);
        CleanupOldSessionFiles();
        WriteConfig(instance, playerName, microsoft, null);

        status?.Invoke("Đang kiểm tra engine Minecraft Rust đã cài...");
        var statusOutput = await RunCliAsync(new[] { "status" }, log, ct).ConfigureAwait(false);
        var noBuild = statusOutput.Contains("none installed", StringComparison.OrdinalIgnoreCase);
        string? latestTag = null;

        if (noBuild)
        {
            status?.Invoke("Đang tìm build Horizon từ GitHub hoặc mirror chính thức...");
            // --refresh bypasses any cached GitHub release list. When GitHub returns 404,
            // the bundled CLI falls back to Horizon's signed official download mirror.
            var buildsOutput = await RunCliAsync(new[] { "builds", "--refresh" }, log, ct).ConfigureAwait(false);
            var latest = BuildRow.Match(buildsOutput);
            latestTag = latest.Success ? latest.Groups["tag"].Value : null;
            var tag = latestTag ?? "latest";
            status?.Invoke($"Đang tải engine Rust {tag}...");
            await RunCliAsync(new[] { "install", tag }, log, ct).ConfigureAwait(false);
            statusOutput = await RunCliAsync(new[] { "status" }, log, ct).ConfigureAwait(false);
        }

        if (statusOutput.Contains("none installed", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Chưa cài được engine Horizon. Mở Nhật ký để xem lỗi tải hoặc xác minh gói.");

        // Tự tải đúng Vanilla client + version JSON từ manifest Mojang vào .minecraft.
        // Không phụ thuộc việc người dùng đã mở Minecraft Launcher trước đó hay chưa.
        await EnsureVanillaClientAsync(log, status, ct).ConfigureAwait(false);
        statusOutput = await RunCliAsync(new[] { "status" }, log, ct).ConfigureAwait(false);

        // Always verify that Java 25 is a full JDK, not merely a JRE. The CLI's
        // status command accepts a Java 25 runtime, but Horizon's preparer needs javac.
        status?.Invoke("Đang kiểm tra JDK 25 (cần javac để chuẩn bị Horizon)...");
        var javaHome = await EnsureJdk25HomeAsync(log, status, ct).ConfigureAwait(false);
        WriteConfig(instance, playerName, microsoft, javaHome);
        statusOutput = await RunCliAsync(new[] { "status" }, log, ct).ConfigureAwait(false);

        // Check the game client only after installing/configuring the required JDK.
        // This ensures a machine missing BOTH components still receives its managed JDK 25.
        if (statusOutput.Contains("missing: no versions/26.3/26.3", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"KittyDy0 đã tải Vanilla 26.3 vào \"{MinecraftDirectory}\", nhưng Sunrise vẫn chưa nhận được file. Hãy xem các dòng [Vanilla] và [Rust] trong Nhật ký; không cần tự cài lại game ngay.");

        if (statusOutput.Contains("needs preparing:", StringComparison.OrdinalIgnoreCase))
        {
            // Horizon validates its own pinned manifest, not Mojang's ordinary
            // versions/26.3/26.3.json. Download the exact package it names in its
            // preparation error before invoking prepare.
            await EnsureHorizonManifestAsync(statusOutput, log, status, ct).ConfigureAwait(false);
            status?.Invoke("Đang chuẩn bị tài nguyên Horizon từ Minecraft 26.3...");
            await RunCliAsync(new[] { "prepare" }, log, ct).ConfigureAwait(false);
            statusOutput = await RunCliAsync(new[] { "status" }, log, ct).ConfigureAwait(false);
        }

        if (statusOutput.Contains("none installed", StringComparison.OrdinalIgnoreCase) ||
            statusOutput.Contains("missing: no versions/26.3/26.3", StringComparison.OrdinalIgnoreCase) ||
            statusOutput.Contains("missing: no Java runtime found", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(statusOutput, @"(?im)^\s*old Java\b") ||
            statusOutput.Contains("needs preparing:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Horizon vẫn chưa sẵn sàng. Kiểm tra Nhật ký; cần engine đã cài, Minecraft Java 26.3 và Java 25 JDK để hoàn tất chuẩn bị.");

        status?.Invoke("Engine Rust đã sẵn sàng.");
        return latestTag ?? instance.SunriseBuildTag ?? "Horizon";
    }

    /// <summary>
    /// Tải Vanilla client theo version_manifest_v2 của Mojang, kiểm tra SHA-1 và cài
    /// đúng hai tệp mà Horizon yêu cầu: versions/26.3/26.3.json và 26.3.jar.
    /// Không phân phối lại client; mỗi máy tự tải trực tiếp từ máy chủ Mojang.
    /// </summary>
    private async Task EnsureVanillaClientAsync(
        Action<string>? log,
        Action<string>? status,
        CancellationToken ct)
    {
        const string versionId = "26.3";
        const string manifestUrl = "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";

        status?.Invoke("Đang lấy metadata Minecraft Vanilla 26.3 từ Mojang...");
        using var manifestResponse = await VanillaHttp.GetAsync(
            manifestUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        manifestResponse.EnsureSuccessStatusCode();
        var manifestJson = await manifestResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        string? versionUrl = null;
        string? expectedMetadataSha1 = null;
        using (var manifest = JsonDocument.Parse(manifestJson))
        {
            foreach (var item in manifest.RootElement.GetProperty("versions").EnumerateArray())
            {
                if (!string.Equals(item.GetProperty("id").GetString(), versionId, StringComparison.Ordinal))
                    continue;
                versionUrl = item.GetProperty("url").GetString();
                expectedMetadataSha1 = item.TryGetProperty("sha1", out var sha) ? sha.GetString() : null;
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(versionUrl) ||
            !Uri.TryCreate(versionUrl, UriKind.Absolute, out var metadataUri) ||
            metadataUri.Scheme != Uri.UriSchemeHttps ||
            !(metadataUri.Host.Equals("mojang.com", StringComparison.OrdinalIgnoreCase) ||
              metadataUri.Host.EndsWith(".mojang.com", StringComparison.OrdinalIgnoreCase)) ||
            !Regex.IsMatch(expectedMetadataSha1 ?? "", "^[A-Fa-f0-9]{40}$"))
            throw new InvalidOperationException(
                "Mojang không cung cấp metadata HTTPS hợp lệ cho Minecraft 26.3.");

        status?.Invoke("Đang đọc metadata và kiểm tra tệp Vanilla 26.3...");
        using var metadataResponse = await VanillaHttp.GetAsync(
            metadataUri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        metadataResponse.EnsureSuccessStatusCode();
        var metadataJson = await metadataResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var metadataHash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(metadataJson)));
        if (!string.Equals(metadataHash, expectedMetadataSha1, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("SHA-1 metadata Minecraft 26.3 không khớp manifest Mojang.");

        string clientUrl;
        string expectedSha1;
        long expectedSize;
        using (var metadata = JsonDocument.Parse(metadataJson))
        {
            var root = metadata.RootElement;
            var actualId = root.GetProperty("id").GetString();
            if (!string.Equals(actualId, versionId, StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"Metadata Mojang trả về phiên bản {actualId ?? "(trống)"}, không phải {versionId}.");

            var client = root.GetProperty("downloads").GetProperty("client");
            clientUrl = client.GetProperty("url").GetString() ?? "";
            expectedSha1 = client.GetProperty("sha1").GetString() ?? "";
            expectedSize = client.GetProperty("size").GetInt64();
        }

        if (!Uri.TryCreate(clientUrl, UriKind.Absolute, out var clientUri) ||
            clientUri.Scheme != Uri.UriSchemeHttps ||
            !(clientUri.Host.Equals("mojang.com", StringComparison.OrdinalIgnoreCase) ||
              clientUri.Host.EndsWith(".mojang.com", StringComparison.OrdinalIgnoreCase)) ||
            !Regex.IsMatch(expectedSha1, "^[A-Fa-f0-9]{40}$") ||
            expectedSize <= 0)
            throw new InvalidDataException("Metadata Vanilla 26.3 có URL, SHA-1 hoặc kích thước client không hợp lệ.");

        var versionDir = Path.Combine(MinecraftDirectory, "versions", versionId);
        Directory.CreateDirectory(versionDir);
        var jsonPath = Path.Combine(versionDir, versionId + ".json");
        var jarPath = Path.Combine(versionDir, versionId + ".jar");

        var jarIsValid = false;
        if (File.Exists(jarPath))
        {
            try
            {
                var info = new FileInfo(jarPath);
                if (info.Length == expectedSize)
                {
                    await using var existing = File.OpenRead(jarPath);
                    var existingHash = Convert.ToHexString(
                        await SHA1.HashDataAsync(existing, ct).ConfigureAwait(false));
                    jarIsValid = string.Equals(existingHash, expectedSha1, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (IOException ex) { log?.Invoke("[Vanilla] Không đọc được client hiện có, sẽ tải lại: " + ex.Message); }
        }

        if (!jarIsValid)
        {
            status?.Invoke("Đang tải Minecraft Vanilla 26.3 trực tiếp từ Mojang...");
            log?.Invoke("[Vanilla] Download: " + clientUri.Host + " · expected " + expectedSize + " bytes");
            var tempJar = jarPath + "." + Guid.NewGuid().ToString("N") + ".download";
            try
            {
                using var response = await VanillaHttp.GetAsync(
                    clientUri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var destination = new FileStream(
                    tempJar, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    await source.CopyToAsync(destination, ct).ConfigureAwait(false);
                    await destination.FlushAsync(ct).ConfigureAwait(false);
                }

                var downloadedInfo = new FileInfo(tempJar);
                if (downloadedInfo.Length != expectedSize)
                    throw new InvalidDataException(
                        $"Minecraft 26.3 tải chưa đủ: {downloadedInfo.Length}/{expectedSize} bytes.");

                // Đóng stream trước khi đổi tên file. Trên Windows, File.OpenRead giữ
                // handle không cho phép xóa/đổi tên; gọi File.Move trong cùng scope sẽ
                // gây IOException "file is being used by another process".
                string downloadedHash;
                await using (var downloaded = File.OpenRead(tempJar))
                {
                    downloadedHash = Convert.ToHexString(
                        await SHA1.HashDataAsync(downloaded, ct).ConfigureAwait(false));
                }

                if (!string.Equals(downloadedHash, expectedSha1, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("SHA-1 của Minecraft 26.3 không khớp metadata Mojang.");

                File.Move(tempJar, jarPath, overwrite: true);
                log?.Invoke("[Vanilla] Đã tải và xác minh SHA-1 Minecraft 26.3.");
            }
            finally
            {
                try { if (File.Exists(tempJar)) File.Delete(tempJar); } catch { }
            }
        }
        else
        {
            log?.Invoke("[Vanilla] Minecraft 26.3 client đã có và SHA-1 hợp lệ; bỏ qua tải lại.");
        }

        var tempJson = jsonPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tempJson, metadataJson, new UTF8Encoding(false), ct)
                .ConfigureAwait(false);
            File.Move(tempJson, jsonPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempJson)) File.Delete(tempJson); } catch { }
        }

        log?.Invoke("[Vanilla] Đã đặt version JSON và client JAR tại " + versionDir);

        // Horizon cần cả thư viện và asset của bản Minecraft, không chỉ client JAR.
        // Dùng CmlLib.Core đã có sẵn trong KittyDy0 (cùng engine tải của Minecraft Java
        // thông thường) để cài đầy đủ theo metadata Mojang và chỉ tải các tệp còn thiếu.
        status?.Invoke("Đang kiểm tra và tải libraries/assets Minecraft 26.3...");
        var minecraftLauncher = new MinecraftLauncher(new MinecraftPath(MinecraftDirectory));
        minecraftLauncher.FileProgressChanged += (_, e) =>
        {
            var total = Math.Max(0, e.TotalTasks);
            var done = Math.Max(0, e.ProgressedTasks);
            status?.Invoke($"Đang tải thành phần Minecraft 26.3: {e.Name} ({done}/{total})");
            log?.Invoke($"[Vanilla] {e.Name} ({done}/{total})");
        };

        await minecraftLauncher.InstallAsync(versionId, ct).ConfigureAwait(false);

        var librariesDir = Path.Combine(MinecraftDirectory, "libraries");
        var assetsDir = Path.Combine(MinecraftDirectory, "assets");
        if (!Directory.Exists(librariesDir) || !Directory.Exists(assetsDir))
            throw new DirectoryNotFoundException(
                "CmlLib chưa tạo đủ thư mục libraries/assets cho Minecraft 26.3. Xem các dòng [Vanilla] phía trên.");

        log?.Invoke("[Vanilla] CmlLib đã hoàn tất cài đặt libraries/assets Minecraft 26.3.");
        status?.Invoke("Minecraft Vanilla 26.3 cùng libraries/assets đã sẵn sàng trong .minecraft.");
    }


    private async Task EnsureHorizonManifestAsync(
        string statusOutput,
        Action<string>? log,
        Action<string>? status,
        CancellationToken ct)
    {
        // Status lists the active build with a leading '*'.
        var match = Regex.Match(statusOutput,
            @"(?m)^\s*\*\s*(?<tag>[A-Za-z0-9._-]+)\s+Minecraft\s+26\.3\b");
        if (!match.Success)
            throw new InvalidOperationException("Không xác định được build Horizon đang chọn để đặt manifest 26.3.");

        var buildTag = match.Groups["tag"].Value;
        var manifestPath = Path.Combine(
            DataRoot, "builds", buildTag, ".local", "minecraft", "26.3", "manifest.json");
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);

        status?.Invoke("Đang tải manifest Minecraft 26.3 chính thức mà Horizon yêu cầu...");
        using var response = await VanillaHttp.GetAsync(
            HorizonManifestUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        var actualHash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(json)));
        if (!string.Equals(actualHash, HorizonManifestSha1, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "Manifest Horizon 26.3 tải về không khớp SHA-1 được Horizon ghim; đã từ chối cài đặt.");

        using (var document = JsonDocument.Parse(json))
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Manifest Horizon 26.3 không phải JSON object.");
        }

        var tempPath = manifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tempPath, json, new UTF8Encoding(false), ct)
                .ConfigureAwait(false);
            File.Move(tempPath, manifestPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }

        log?.Invoke("[Horizon] Đã tải và xác minh manifest 26.3 theo SHA-1 Horizon tại " + manifestPath);
    }

    private async Task<string> EnsureJdk25HomeAsync(
        Action<string>? log,
        Action<string>? status,
        CancellationToken ct)
    {
        var java = new JavaManager(message => log?.Invoke("[Java] " + message));
        string? javaExe = null;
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

        static bool IsJdk(string? exe)
        {
            if (string.IsNullOrWhiteSpace(exe)) return false;
            var bin = Path.GetDirectoryName(exe);
            return bin != null && File.Exists(Path.Combine(bin, "javac.exe"));
        }

        if (!IsJdk(javaExe))
        {
            status?.Invoke("Đang tải Microsoft OpenJDK 25 (JDK)...");
            javaExe = await java.EnsureMicrosoftJdkAsync(
                25,
                (percent, message) => status?.Invoke(message),
                ct).ConfigureAwait(false);
        }

        if (!IsJdk(javaExe))
            throw new InvalidOperationException("Không tìm thấy javac.exe trong JDK 25. Hãy cài Microsoft JDK 25 rồi thử lại.");

        var javaBin = Path.GetDirectoryName(javaExe)!;
        var javaHome = Directory.GetParent(javaBin)?.FullName
            ?? throw new InvalidOperationException("Không xác định được thư mục gốc của JDK 25.");

        // Ghi rõ runtime được chọn để người dùng có thể kiểm tra trong Nhật ký.
        log?.Invoke($"Đã chọn JDK 25 (có javac): {javaExe}");
        return javaHome;
    }

    public Process StartGame(
        Instance instance,
        string offlineName,
        MSession? microsoftSession,
        Action<string>? log)
    {
        if (!IsAvailable)
            throw new FileNotFoundException("Không tìm thấy sunrise-cli.exe.", CliPath);

        var args = new List<string>
        {
            "--data-dir", DataRoot,
            "--instance", SafeInstanceId(instance.Id)
        };
        string? sessionFile = null;

        if (microsoftSession != null)
        {
            sessionFile = WriteTemporarySession(microsoftSession);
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

    private void WriteConfig(Instance instance, string playerName, bool microsoft, string? javaHome)
    {
        var id = SafeInstanceId(instance.Id);
        var config = new
        {
            settings = new
            {
                minecraft_dir = MinecraftDirectory,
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
                    extra_args = "",
                    connect = (string?)null,
                    last_played = (ulong?)null,
                    play_seconds = 0UL
                }
            },
            selected_instance = id
        };

        Directory.CreateDirectory(DataRoot);
        File.WriteAllText(
            Path.Combine(DataRoot, "sunrise.json"),
            JsonSerializer.Serialize(config, JsonOptions),
            new UTF8Encoding(false));
    }

    private string WriteTemporarySession(MSession session)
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

        Directory.CreateDirectory(SessionsRoot);
        var path = Path.Combine(SessionsRoot, "session-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(payload), new UTF8Encoding(false));
        return path;
    }

    private async Task<string> RunCliAsync(
        IReadOnlyList<string> arguments,
        Action<string>? log,
        CancellationToken ct)
    {
        var info = CreateStartInfo(new[] { "--data-dir", DataRoot }.Concat(arguments));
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
            throw new InvalidOperationException(
                $"Sunrise CLI kết thúc với mã {process.ExitCode}." +
                (detail.Length == 0 ? "" : Environment.NewLine + detail));
        }
        return output;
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

    private void CleanupOldSessionFiles()
    {
        try
        {
            foreach (var file in Directory.GetFiles(SessionsRoot, "session-*.json"))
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
