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
        WriteConfig(instance, playerName, microsoft);

        status?.Invoke("Đang kiểm tra engine Minecraft Rust đã cài...");
        // Kiểm tra cục bộ trước. Nếu đã có build, không gọi GitHub mỗi lần Play;
        // điều này cũng cho phép mở game đã cài khi GitHub tạm lỗi.
        var statusOutput = await RunCliAsync(new[] { "status" }, log, ct).ConfigureAwait(false);
        var noBuild = statusOutput.Contains("none installed", StringComparison.OrdinalIgnoreCase);
        string? latestTag = null;

        if (noBuild)
        {
            status?.Invoke("Chưa có engine Rust. Đang tìm build mới trên GitHub...");
            string buildsOutput;
            try
            {
                buildsOutput = await RunCliAsync(new[] { "builds" }, log, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (
                ex.Message.Contains("GitHub answered 404", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "GitHub trả về 404 khi tìm bản Minecraft Rust. Nguồn phát hành Horizon mà Sunrise CLI đang sử dụng hiện không truy cập được; đây không phải lỗi tài khoản Microsoft/Offline. Cần cập nhật nguồn engine trước khi tải lần đầu. Chi tiết: " + ex.Message,
                    ex);
            }

            var latest = BuildRow.Match(buildsOutput);
            latestTag = latest.Success ? latest.Groups["tag"].Value : null;
            var tag = latestTag ?? "latest";
            status?.Invoke($"Đang tải build Rust {tag}...");
            await RunCliAsync(new[] { "install", tag }, log, ct).ConfigureAwait(false);
            statusOutput = await RunCliAsync(new[] { "status" }, log, ct).ConfigureAwait(false);
        }

        if (statusOutput.Contains("needs preparing:", StringComparison.OrdinalIgnoreCase))
        {
            status?.Invoke("Đang chuẩn bị Minecraft 26.3 từ thư mục game chính thức...");
            await RunCliAsync(new[] { "prepare" }, log, ct).ConfigureAwait(false);
            statusOutput = await RunCliAsync(new[] { "status" }, log, ct).ConfigureAwait(false);
        }

        if (statusOutput.Contains("none installed", StringComparison.OrdinalIgnoreCase) ||
            statusOutput.Contains("needs preparing:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Minecraft Rust chưa sẵn sàng. Kiểm tra Nhật ký; Horizon cần bản Minecraft Java 26.3 đã cài và Java 25 để chuẩn bị tài nguyên.");

        status?.Invoke("Engine Rust đã sẵn sàng.");
        return latestTag ?? instance.SunriseBuildTag ?? "Horizon";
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

    private void WriteConfig(Instance instance, string playerName, bool microsoft)
    {
        var id = SafeInstanceId(instance.Id);
        var config = new
        {
            settings = new
            {
                minecraft_dir = (string?)null,
                java_home = (string?)null,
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
