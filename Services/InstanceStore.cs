using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace KittyDy0Launcher;

/// <summary>Đọc/ghi và quản lý thư mục instance. ID vẫn là khóa chính; FolderName chỉ xác định vị trí lưu.</summary>
public static class InstanceStore
{
    private const int MaxFolderLength = 60;
    private static readonly string[] GameProcessNames = { "java", "javaw", "sunrise-cli", "horizon" };

    /// <summary>Đường dẫn duy nhất tới thư mục dữ liệu của instance.</summary>
    public static string GetInstanceDir(Instance inst)
    {
        var folder = string.IsNullOrWhiteSpace(inst.FolderName) ? inst.Id : inst.FolderName;
        return Path.Combine(AppPaths.Instances, folder);
    }

    /// <summary>Tạo tên thư mục dễ đọc nhưng vẫn duy nhất theo 4 ký tự đầu của ID.</summary>
    public static string BuildFolderName(Instance inst)
    {
        var suffix = string.IsNullOrWhiteSpace(inst.Id) ? Guid.NewGuid().ToString("N")[..4] : inst.Id[..Math.Min(4, inst.Id.Length)];
        var name = SanitizeSegment(inst.Name);
        if (string.IsNullOrWhiteSpace(name)) name = "instance";
        var version = SanitizeSegment(inst.VersionId);
        if (string.IsNullOrWhiteSpace(version)) version = "unknown";
        if (version.Length > 18) version = version[..18].TrimEnd(' ', '.');
        var tail = $"-{version}-{suffix}";
        var maxNameLength = Math.Max(1, MaxFolderLength - tail.Length);
        if (name.Length > maxNameLength) name = name[..maxNameLength].TrimEnd(' ', '.');
        if (string.IsNullOrWhiteSpace(name)) name = "instance";
        var result = name + tail;
        return result.Length > MaxFolderLength ? result[..MaxFolderLength].TrimEnd(' ', '.') : result;
    }

    private static string SanitizeSegment(string? value)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }).ToHashSet();
        var cleaned = new string((value ?? "").Where(ch => !invalid.Contains(ch) && !char.IsControl(ch)).ToArray()).Trim().TrimEnd('.');
        if (cleaned.Length == 0) return "";
        var stem = cleaned.Split('.')[0].TrimEnd(' ', '.');
        string[] reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
        if (reserved.Contains(stem, StringComparer.OrdinalIgnoreCase)) cleaned = "_" + cleaned;
        return cleaned;
    }

    public static List<Instance> LoadAll()
    {
        var list = new List<Instance>();
        if (!Directory.Exists(AppPaths.Instances)) return list;
        foreach (var dir in Directory.GetDirectories(AppPaths.Instances))
        {
            var file = Path.Combine(dir, "instance.json");
            try
            {
                if (!File.Exists(file)) continue;
                var inst = JsonSerializer.Deserialize<Instance>(File.ReadAllText(file), AppConfig.JsonOptions);
                if (inst == null) continue;
                // ID trong JSON là khóa chính, tuyệt đối không lấy tên thư mục thay cho ID.
                inst.FolderName = Path.GetFileName(dir);
                list.Add(inst);
            }
            catch { /* bỏ qua instance hỏng */ }
        }
        return list.OrderBy(i => i.Created).ToList();
    }

    public static void Save(Instance inst)
    {
        if (string.IsNullOrWhiteSpace(inst.FolderName)) inst.FolderName = BuildFolderName(inst);
        var dir = GetInstanceDir(inst);
        Directory.CreateDirectory(Path.Combine(dir, "minecraft"));
        File.WriteAllText(Path.Combine(dir, "instance.json"), JsonSerializer.Serialize(inst, AppConfig.JsonOptions));
    }

    public static void Delete(Instance inst)
    {
        var dir = GetInstanceDir(inst);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }

    /// <summary>Di chuyển instance cũ có thư mục mang ID sang tên dễ đọc. Không đụng tới ID.</summary>
    public static void MigrateLegacyFolders(IEnumerable<Instance> instances, Action<string> log, AppConfig? config = null)
    {
        var pending = instances.Where(i => string.IsNullOrWhiteSpace(i.FolderName) ||
            string.Equals(i.FolderName, i.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        if (pending.Count == 0) return;
        if (!CanMoveFolders(out var reason))
        {
            log("Bỏ qua đổi tên thư mục instance lúc khởi động: " + reason);
            return;
        }
        foreach (var inst in pending) RenameFolderCore(inst, log, config, out _);
    }

    /// <summary>Đổi tên thư mục thủ công; tên hiển thị và phiên bản không tự làm đổi thư mục.</summary>
    public static bool RenameFolder(Instance inst, Action<string> log, AppConfig? config, out string message)
    {
        if (!CanMoveFolders(out var reason))
        {
            message = reason;
            log("Không thể đổi tên thư mục instance: " + reason);
            return false;
        }
        return RenameFolderCore(inst, log, config, out message);
    }

    private static bool RenameFolderCore(Instance inst, Action<string> log, AppConfig? config, out string message)
    {
        var oldFolderName = string.IsNullOrWhiteSpace(inst.FolderName) ? inst.Id : inst.FolderName;
        var oldDir = Path.Combine(AppPaths.Instances, oldFolderName);
        var newFolderName = BuildFolderName(inst);
        var newDir = Path.Combine(AppPaths.Instances, newFolderName);
        if (string.Equals(oldDir, newDir, StringComparison.OrdinalIgnoreCase))
        {
            message = "Thư mục instance đã đúng tên.";
            return true;
        }
        if (!Directory.Exists(oldDir))
        {
            message = "Không tìm thấy thư mục instance cũ: " + oldDir;
            log(message);
            return false;
        }
        if (Directory.Exists(newDir) || File.Exists(newDir))
        {
            message = "Tên thư mục đích đã tồn tại, không di chuyển để tránh ghi đè: " + newFolderName;
            log(message);
            return false;
        }

        var configFile = Path.Combine(oldDir, "instance.json");
        var backupFile = configFile + ".bak";
        var oldJavaPath = inst.JavaPath;
        var oldSunrisePath = inst.SunriseLauncherPath;
        var oldBackgroundImage = config?.BackgroundImage ?? "";
        var appConfigBackup = AppPaths.ConfigFile + ".bak";
        var horizonConfigPath = inst.RustDataIsolated
            ? Path.Combine(newDir, "rust", "sunrise.json")
            : Path.Combine(AppPaths.Root, "horizon-rust", "sunrise.json");
        var appConfigBackupCreated = false;
        var horizonConfigBackupCreated = false;
        try
        {
            if (File.Exists(configFile)) File.Copy(configFile, backupFile, true);
            Directory.Move(oldDir, newDir);

            inst.FolderName = newFolderName;
            inst.JavaPath = RewriteMovedPath(oldJavaPath, oldDir, newDir);
            inst.SunriseLauncherPath = RewriteMovedPath(oldSunrisePath, oldDir, newDir);

            // Cập nhật đường dẫn ảnh nền nếu cấu hình chung trỏ vào thư mục vừa di chuyển.
            if (config != null)
            {
                var newBackgroundImage = RewriteMovedPath(oldBackgroundImage, oldDir, newDir);
                if (!string.Equals(newBackgroundImage, oldBackgroundImage, StringComparison.OrdinalIgnoreCase))
                {
                    if (File.Exists(AppPaths.ConfigFile))
                    {
                        File.Copy(AppPaths.ConfigFile, appConfigBackup, true);
                        appConfigBackupCreated = true;
                    }
                    config.BackgroundImage = newBackgroundImage;
                    File.WriteAllText(AppPaths.ConfigFile, JsonSerializer.Serialize(config, AppConfig.JsonOptions));
                }
            }

            // sunrise.json lưu game_dir riêng; sao lưu và cập nhật mọi chuỗi đường dẫn bên trong.
            if (File.Exists(horizonConfigPath))
            {
                var originalJson = JsonNode.Parse(File.ReadAllText(horizonConfigPath));
                var updatedJson = RewriteJsonPaths(originalJson, oldDir, newDir);
                if (originalJson != null && updatedJson != null &&
                    !string.Equals(originalJson.ToJsonString(), updatedJson.ToJsonString(), StringComparison.Ordinal))
                {
                    File.Copy(horizonConfigPath, horizonConfigPath + ".bak", true);
                    horizonConfigBackupCreated = true;
                    File.WriteAllText(horizonConfigPath, updatedJson.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                }
            }

            Save(inst);

            message = "Đã đổi tên thư mục instance thành: " + newFolderName;
            log(message);
            return true;
        }
        catch (Exception ex)
        {
            var rollbackSucceeded = true;
            try
            {
                if (Directory.Exists(newDir))
                {
                    var movedConfig = Path.Combine(newDir, "instance.json");
                    var movedBackup = movedConfig + ".bak";
                    if (File.Exists(movedBackup)) File.Copy(movedBackup, movedConfig, true);
                    Directory.Move(newDir, oldDir);
                }
            }
            catch (Exception rollbackEx)
            {
                rollbackSucceeded = false;
                log("CẢNH BÁO: rollback thư mục instance gặp lỗi: " + rollbackEx.Message);
            }

            if (rollbackSucceeded)
            {
                inst.FolderName = oldFolderName;
                inst.JavaPath = oldJavaPath;
                inst.SunriseLauncherPath = oldSunrisePath;
                if (config != null) config.BackgroundImage = oldBackgroundImage;
                try
                {
                    if (appConfigBackupCreated && File.Exists(appConfigBackup))
                        File.Copy(appConfigBackup, AppPaths.ConfigFile, true);
                    var rollbackHorizonConfigPath = inst.RustDataIsolated
                        ? Path.Combine(oldDir, "rust", "sunrise.json")
                        : horizonConfigPath;
                    if (horizonConfigBackupCreated && File.Exists(rollbackHorizonConfigPath + ".bak"))
                        File.Copy(rollbackHorizonConfigPath + ".bak", rollbackHorizonConfigPath, true);
                }
                catch (Exception configRollbackEx)
                {
                    log("CẢNH BÁO: không khôi phục được toàn bộ cấu hình phụ: " + configRollbackEx.Message);
                }
                message = "Không đổi được thư mục instance; đã giữ/khôi phục tên cũ. " + ex.Message;
            }
            else
            {
                // Nếu Windows không cho đưa thư mục về vị trí cũ, giữ đường dẫn mới để không làm mất instance.
                inst.FolderName = newFolderName;
                inst.JavaPath = RewriteMovedPath(oldJavaPath, oldDir, newDir);
                inst.SunriseLauncherPath = RewriteMovedPath(oldSunrisePath, oldDir, newDir);
                if (config != null) config.BackgroundImage = RewriteMovedPath(oldBackgroundImage, oldDir, newDir);
                try { Save(inst); } catch (Exception saveEx) { log("CẢNH BÁO: không lưu được cấu hình tại thư mục mới: " + saveEx.Message); }
                message = "Thư mục đã được di chuyển nhưng Windows không cho rollback; launcher giữ đường dẫn mới để bảo toàn dữ liệu. " + ex.Message;
            }
            log(message);
            return false;
        }
    }

    private static JsonNode? RewriteJsonPaths(JsonNode? node, string oldRoot, string newRoot)
    {
        if (node is JsonObject obj)
        {
            var rewritten = new JsonObject();
            foreach (var pair in obj) rewritten[pair.Key] = RewriteJsonPaths(pair.Value, oldRoot, newRoot);
            return rewritten;
        }
        if (node is JsonArray array)
        {
            var rewritten = new JsonArray();
            foreach (var item in array) rewritten.Add(RewriteJsonPaths(item, oldRoot, newRoot));
            return rewritten;
        }
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
            return JsonValue.Create(RewriteMovedPath(text ?? "", oldRoot, newRoot));
        return node?.DeepClone();
    }
    private static string RewriteMovedPath(string path, string oldRoot, string newRoot)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        try
        {
            var fullPath = Path.GetFullPath(path);
            var fullOld = Path.GetFullPath(oldRoot);
            var relative = Path.GetRelativePath(fullOld, fullPath);
            if (relative == ".") return newRoot;
            if (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative))
                return Path.Combine(newRoot, relative);
        }
        catch { /* giữ nguyên đường dẫn không hợp lệ */ }
        return path;
    }

    private static bool CanMoveFolders(out string reason)
    {
        foreach (var processName in GameProcessNames)
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName(processName); }
            catch { continue; }
            foreach (var process in processes)
            {
                using (process)
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            reason = $"Phát hiện tiến trình {processName} đang chạy (PID {process.Id}). Hãy đóng game rồi thử lại.";
                            return false;
                        }
                    }
                    catch { /* tiến trình vừa thoát */ }
                }
            }
        }
        reason = "";
        return true;
    }

    /// <summary>Nhân bản cả cấu hình lẫn thư mục game (world, mod, cài đặt).</summary>
    public static Instance Duplicate(Instance src)
    {
        var copy = new Instance
        {
            Name = src.Name + " (bản sao)", VersionId = src.VersionId, Engine = src.Engine,
            SunriseLauncherPath = src.SunriseLauncherPath, SunriseBuildTag = src.SunriseBuildTag,
            RustDataIsolated = src.RustDataIsolated,
            RamMb = src.RamMb, JavaSource = src.JavaSource, JavaPath = src.JavaPath, JvmArgs = src.JvmArgs,
            AutoJoin = src.AutoJoin, LoaderType = src.LoaderType, LoaderVersion = src.LoaderVersion,
            LaunchId = src.LaunchId, Created = DateTime.Now
        };
        if (copy.IsSunrise) copy.SunriseProfileName = $"KittyDy0-{copy.Id}";
        Save(copy);
        if (Directory.Exists(src.GameDir)) CopyDir(src.GameDir, copy.GameDir);
        if (src.RustDataIsolated)
        {
            var sourceRustDir = Path.Combine(src.Dir, "rust");
            var copyRustDir = Path.Combine(copy.Dir, "rust");
            if (Directory.Exists(sourceRustDir)) CopyDir(sourceRustDir, copyRustDir);
        }
        return copy;
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(from)) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
    }
}

