using System.Net.Http;
using CmlLib.Core;
using CmlLib.Core.VersionLoader;
using CmlLib.Core.VersionMetadata;

namespace KittyDy0Launcher;

/// <summary>
/// Tải version manifest qua các hostname metadata chính thức của Mojang.
/// Giữ nguyên xác minh TLS; chỉ retry/fallback khi lỗi mạng tạm thời.
/// </summary>
internal sealed class MojangVersionLoaderWithFallback : IVersionLoader
{
    private const string PistonManifest =
        "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json";
    private const string LauncherManifest =
        "https://launchermeta.mojang.com/mc/game/version_manifest_v2.json";

    private readonly IVersionLoader[] _remoteLoaders;
    private readonly MojangJsonVersionLoaderV2 _cachedLoader;
    private readonly Action<string> _log;

    public MojangVersionLoaderWithFallback(MinecraftPath path, HttpClient httpClient, Action<string> log)
    {
        _log = log;
        _remoteLoaders =
        [
            new MojangJsonVersionLoaderV2(path, httpClient, PistonManifest),
            new MojangJsonVersionLoaderV2(path, httpClient, LauncherManifest)
        ];

        // Nếu cả hai hostname đều lỗi, CmlLib sẽ đọc manifest đã lưu lần trước (nếu có).
        _cachedLoader = new MojangJsonVersionLoaderV2(path, httpClient, LauncherManifest)
        {
            UseLocalManifestWhenError = true
        };
    }

    public async ValueTask<VersionMetadataCollection> GetVersionMetadatasAsync(
        CancellationToken cancellationToken = default)
    {
        var errors = new List<Exception>();

        for (var sourceIndex = 0; sourceIndex < _remoteLoaders.Length; sourceIndex++)
        {
            var sourceName = sourceIndex == 0 ? "piston-meta.mojang.com" : "launchermeta.mojang.com";
            var loader = _remoteLoaders[sourceIndex];

            // Hai lần thử cho EOF/reset ngắn hạn trước khi chuyển sang hostname metadata còn lại.
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var result = await loader.GetVersionMetadatasAsync(cancellationToken);
                    _log($"Đã tải Minecraft version manifest từ {sourceName}.");
                    return result;
                }
                catch (Exception ex) when (
                    !cancellationToken.IsCancellationRequested &&
                    ex is HttpRequestException or IOException or TaskCanceledException)
                {
                    errors.Add(ex);
                    _log($"Không tải được version manifest từ {sourceName} (lần {attempt}/2): {ex.Message}");
                    if (attempt < 2)
                        await Task.Delay(TimeSpan.FromMilliseconds(800 * attempt), cancellationToken);
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var result = await _cachedLoader.GetVersionMetadatasAsync(cancellationToken);
            _log("Không kết nối được metadata Mojang; đang dùng version manifest đã lưu cục bộ.");
            return result;
        }
        catch (Exception ex) when (
            !cancellationToken.IsCancellationRequested &&
            ex is HttpRequestException or IOException or TaskCanceledException or UnauthorizedAccessException)
        {
            errors.Add(ex);
        }

        throw new HttpRequestException(
            "Không thể kết nối tới máy chủ metadata Minecraft của Mojang qua cả hai địa chỉ chính thức, và không có manifest cục bộ dùng được. " +
            "Hãy kiểm tra kết nối Internet, VPN/proxy hoặc phần mềm bảo mật đang lọc HTTPS rồi thử lại.",
            new AggregateException(errors));
    }
}
