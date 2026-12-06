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
                "Đã chuẩn bị Java 25 JDK, nhưng máy chưa có Minecraft Java Edition 26.3. Hãy mở Minecraft Launcher chính thức bằng tài khoản sở hữu Java Edition, cài phiên bản 26.3 và vào game một lần; hoặc trỏ Sunrise tới thư mục .minecraft đang chứa phiên bản đó. Sau đó quay lại KittyDy0 và bấm Tải & chơi Rust.");

        if (statusOutput.Contains("needs preparing:", StringComparison.OrdinalIgnoreCase))
        {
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
                minecraft_dir = (string?)null,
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
