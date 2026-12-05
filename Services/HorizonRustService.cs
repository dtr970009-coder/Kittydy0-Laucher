using CmlLib.Core.Auth;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace KittyDy0Launcher;

/// <summary>
/// Adapter for the headless Sunrise/Horizon launcher. It keeps the account choice in KittyDy0:
/// Microsoft sessions are passed through a short-lived session file; Offline passes only a name.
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

    /// <summary>Checks for a current Horizon build, installs it when absent, and prepares its files.</summary>
    public async Task<string> EnsureReadyAsync(
        Instance instance,
        string playerName,
        string javaHome,
        Action<string>? log,
        Action<string>? status,
        CancellationToken ct)
    {
        if (!IsAvailable)
            throw new FileNotFoundException(
                "Thiếu sunrise-cli.exe đi kèm KittyDy0. Hãy tải bản cài KittyDy0 mới nhất.", CliPath);

        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(SessionsRoot);
        CleanupOldSessionFiles();
        WriteConfig(instance, playerName, javaHome);

        status?.Invoke("Đang kiểm tra bản Minecraft Rust...");
        string buildOutput = "";
        try
        {
            // The upstream CLI caches release metadata for ten minutes.
            buildOutput = await RunCliAsync(new[] { "builds" }, log, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke("[Rust] Không lấy được danh sách build mới: " + ex.Message);
        }

        var statusOutput = await RunCliAsync(new[] { "status" }, log, ct).ConfigureAwait(false);
        var latestTag = BuildRow.Match(buildOutput) is { Success: true } match
            ? match.Groups["tag"].Value
            : null;

        var noBuildInstalled = statusOutput.Contains("none installed", StringComparison.OrdinalIgnoreCase);
        var latestIsInstalled = latestTag != null &&
            statusOutput.Contains(latestTag, StringComparison.OrdinalIgnoreCase);

        if (noBuildInstalled || (latestTag != null && !latestIsInstalled))
        {
            var tagToInstall = latestTag ?? "latest";
            status?.Invoke($"Đang tải build Horizon {tagToInstall}...");
            await RunCliAsync(new[] { "install", tagToInstall }, log, ct).ConfigureAwait(false);
            statusOutput = await RunCliAsync(new[] { "status" }, log, ct).ConfigureAwait(false);
        }

        if (statusOutput.Contains("needs preparing:", StringComparison.OrdinalIgnoreCase) ||
            statusOutput.Contains("no build installed", StringComparison.OrdinalIgnoreCase))
        {
            status?.Invoke("Đang chuẩn bị tài nguyên Minecraft 26.3...");
            await RunCliAsync(new[] { "prepare" }, log, ct).ConfigureAwait(false);
            statusOutput = await RunCliAsync(new[] { "status" }, log, ct).ConfigureAwait(false);
        }

        var readyTag = latestTag ?? instance.SunriseBuildTag;
        if (string.IsNullOrWhiteSpace(readyTag))
        {
            var gameFiles = Regex.Match(statusOutput, @"(?im)^Game files for\s+(?<tag>\S+)");
            if (gameFiles.Success) readyTag = gameFiles.Groups["tag"].Value;
        }

        if (statusOutput.Contains("needs preparing:", StringComparison.OrdinalIgnoreCase) ||
            statusOutput.Contains("none installed", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Horizon chưa sẵn sàng. Kiểm tra Nhật ký để xem lỗi tải build hoặc chuẩn bị tài nguyên.");

        status?.Invoke("Engine Rust đã sẵn sàng" +
            (string.IsNullOrWhiteSpace(readyTag) ? "." : $" · {readyTag}."));
        return readyTag ?? "";
    }

    /// <summary>
    /// Starts the game using the account selected in KittyDy0. Access tokens are never added to
    /// process arguments or logs; the CLI reads the temporary JSON session file.
    /// </summary>
    public Process StartGame(
        Instance instance,
        string offlineName,
        MSession? microsoftSession,
        Action<string>? log)
    {
        if (!IsAvailable)
            throw new FileNotFoundException("Không tìm thấy sunrise-cli.exe.", CliPath);

        var args = new List<string> { "play", "--instance", SafeInstanceId(instance.Id) };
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

        var startInfo = CreateStartInfo(args);
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (sessionFile != null)
        {
            var fileToDelete = sessionFile;
            process.Exited += (_, _) => TryDelete(fileToDelete);
        }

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

    private void WriteConfig(Instance instance, string playerName, string javaHome)
    {
        var id = SafeInstanceId(instance.Id);
        var config = new
        {
            settings = new
            {
                minecraft_dir = (string?)null, // Sunrise tự dò thư mục .minecraft mặc định.
                java_home = javaHome,
                copy_sounds = true,
                player_name = playerName,
                account = "offline",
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
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private string WriteTemporarySession(MSession session)
    {
        if (string.IsNullOrWhiteSpace(session.Username) ||
            string.IsNullOrWhiteSpace(session.UUID) ||
            string.IsNullOrWhiteSpace(session.AccessToken))
            throw new InvalidOperationException("Phiên Microsoft trong KittyDy0 chưa đầy đủ. Hãy đăng nhập lại.");

        // CmlLib versions expose Xuid on MSession; reflection keeps compatibility with versions
        // where the optional property is absent. Horizon accepts xuid as an optional field.
        var xuid = typeof(MSession).GetProperty("Xuid")?.GetValue(session)?.ToString();
        var payload = new
        {
            name = session.Username,
            uuid = session.UUID,
            access_token = session.AccessToken,
            user_type = "msa",
            xuid = string.IsNullOrWhiteSpace(xuid) ? null : xuid
        };

        Directory.CreateDirectory(SessionsRoot);
        var path = Path.Combine(SessionsRoot, "session-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(
            path,
            JsonSerializer.Serialize(payload),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    private async Task<string> RunCliAsync(
        IReadOnlyList<string> commandArguments,
        Action<string>? log,
        CancellationToken ct)
    {
        var info = CreateStartInfo(commandArguments);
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
            process.WaitForExit(); // Wait for asynchronous stdout/stderr events to drain.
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

    private ProcessStartInfo CreateStartInfo(IEnumerable<string> commandArguments)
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
        info.ArgumentList.Add("--data-dir");
        info.ArgumentList.Add(DataRoot);
        foreach (var argument in commandArguments)
            info.ArgumentList.Add(argument);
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
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-1))
                        File.Delete(file);
                }
                catch { /* Best-effort cleanup of stale temporary tokens. */ }
            }
        }
        catch { /* The session directory is created on demand. */ }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
