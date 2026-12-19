using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace KittyDy0Launcher;

/// <summary>Kết quả xuất modpack từ một instance.</summary>
public sealed record ModpackExportResult(int FileCount, long TotalBytes);

/// <summary>
/// Xuất instance Minecraft thành gói tự chứa:
/// - .mrpack dùng modrinth.index.json và thư mục overrides.
/// - .zip CurseForge dùng manifest.json và thư mục overrides.
/// Các file mod được đóng gói trong overrides/mods để gói có thể chuyển máy mà không cần API key.
/// </summary>
public static class ModpackExporter
{
    private static readonly string[] IncludedDirectories =
    {
        "mods", "config", "defaultconfigs", "kubejs", "scripts",
        "resourcepacks", "shaderpacks", "datapacks", "global_packs"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private sealed record PackFile(string SourcePath, string RelativePath, long Length);

    public static ModpackExportResult Export(
        Instance instance,
        string outputPath,
        bool mrpack,
        Action<double, string> report,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (!instance.IsJava)
            throw new InvalidOperationException("Chỉ có thể xuất instance Minecraft Java.");
        if (string.IsNullOrWhiteSpace(instance.VersionId) ||
            !instance.VersionId.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-' or '+'))
            throw new InvalidOperationException("Phiên bản Minecraft của instance không hợp lệ.");
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("Đường dẫn xuất không hợp lệ.", nameof(outputPath));

        var gameDir = Path.GetFullPath(instance.GameDir);
        if (!Directory.Exists(gameDir))
            throw new DirectoryNotFoundException("Chưa tìm thấy thư mục Minecraft của instance: " + gameDir);

        var files = CollectFiles(gameDir, cancellationToken);
        var totalBytes = files.Sum(f => f.Length);
        var output = Path.GetFullPath(outputPath);
        var outputDirectory = Path.GetDirectoryName(output);
        if (string.IsNullOrEmpty(outputDirectory))
            throw new InvalidOperationException("Không xác định được thư mục lưu modpack.");
        Directory.CreateDirectory(outputDirectory);

        var temp = output + ".tmp-" + Guid.NewGuid().ToString("N");
        var packName = string.IsNullOrWhiteSpace(instance.Name) ? "KittyDy0 Modpack" : instance.Name.Trim();

        try
        {
            report(0, "Đang tạo thông tin modpack...");
            using (var archive = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                if (mrpack)
                    AddJsonEntry(archive, "modrinth.index.json", BuildMrpackIndex(instance, packName));
                else
                    AddJsonEntry(archive, "manifest.json", BuildCurseManifest(instance, packName));

                var completed = 0;
                foreach (var file in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entryPath = "overrides/" + file.RelativePath.Replace('\\', '/');
                    archive.CreateEntryFromFile(file.SourcePath, entryPath, CompressionLevel.Optimal);
                    completed++;
                    var percent = files.Count == 0 ? 100 : 5 + 95d * completed / files.Count;
                    report(percent, $"Đang đóng gói {completed:N0}/{files.Count:N0}: {Path.GetFileName(file.SourcePath)}");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temp, output, true);
            report(100, "Đã tạo xong modpack.");
            return new ModpackExportResult(files.Count, totalBytes);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    private static List<PackFile> CollectFiles(string gameDir, CancellationToken cancellationToken)
    {
        var result = new List<PackFile>();

        foreach (var folder in IncludedDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = Path.Combine(gameDir, folder);
            if (Directory.Exists(root))
                CollectDirectory(gameDir, root, result, cancellationToken);
        }

        // Giữ tùy chỉnh đồ họa/điều khiển cơ bản; không đưa servers.dat hay thế giới cá nhân vào gói.
        var options = Path.Combine(gameDir, "options.txt");
        if (File.Exists(options))
            result.Add(new PackFile(options, "options.txt", new FileInfo(options).Length));

        return result.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void CollectDirectory(
        string gameDir,
        string root,
        List<PackFile> result,
        CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = pending.Pop();

            foreach (var path in Directory.EnumerateFileSystemEntries(current)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(path);

                // Không theo symlink/junction để gói không thể đọc dữ liệu ngoài instance.
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push(path);
                    continue;
                }

                var extension = Path.GetExtension(path);
                if (extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".log", StringComparison.OrdinalIgnoreCase))
                    continue;

                var relative = Path.GetRelativePath(gameDir, path);
                if (Path.IsPathRooted(relative) ||
                    relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p == ".."))
                    throw new InvalidDataException("Đường dẫn file trong instance không an toàn: " + path);

                result.Add(new PackFile(path, relative, new FileInfo(path).Length));
            }
        }
    }

    private static object BuildMrpackIndex(Instance instance, string name)
    {
        var dependencies = new Dictionary<string, string>
        {
            ["minecraft"] = instance.VersionId
        };

        if (instance.HasLoader)
        {
            if (string.IsNullOrWhiteSpace(instance.LoaderVersion))
                throw new InvalidOperationException("Instance có mod loader nhưng chưa lưu phiên bản loader.");
            var key = instance.LoaderType.ToLowerInvariant() switch
            {
                "fabric" => "fabric-loader",
                "quilt" => "quilt-loader",
                "forge" => "forge",
                "neoforge" => "neoforge",
                _ => throw new InvalidOperationException("Mod loader không được hỗ trợ khi xuất: " + instance.LoaderType)
            };
            dependencies[key] = instance.LoaderVersion;
        }

        return new
        {
            formatVersion = 1,
            game = "minecraft",
            versionId = Guid.NewGuid().ToString("N"),
            name,
            summary = "Được xuất bằng KittyDy0 Launcher.",
            files = Array.Empty<object>(),
            dependencies
        };
    }

    private static object BuildCurseManifest(Instance instance, string name)
    {
        var modLoaders = Array.Empty<object>();
        if (instance.HasLoader)
        {
            if (string.IsNullOrWhiteSpace(instance.LoaderVersion))
                throw new InvalidOperationException("Instance có mod loader nhưng chưa lưu phiên bản loader.");
            var loader = instance.LoaderType.ToLowerInvariant();
            if (loader is not ("fabric" or "quilt" or "forge" or "neoforge"))
                throw new InvalidOperationException("Mod loader không được hỗ trợ khi xuất: " + instance.LoaderType);
            modLoaders = new object[]
            {
                new { id = loader + "-" + instance.LoaderVersion, primary = true }
            };
        }

        return new
        {
            manifestType = "minecraftModpack",
            manifestVersion = 1,
            name,
            version = "1.0.0",
            author = "KittyDy0 Launcher",
            files = Array.Empty<object>(),
            minecraft = new
            {
                version = instance.VersionId,
                modLoaders
            },
            overrides = "overrides"
        };
    }

    private static void AddJsonEntry(ZipArchive archive, string name, object payload)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(JsonSerializer.Serialize(payload, JsonOptions));
    }
}
