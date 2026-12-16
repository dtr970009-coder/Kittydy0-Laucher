namespace KittyDy0Launcher;

/// <summary>Hợp đồng chung để giao diện không phụ thuộc API của từng nền tảng.</summary>
public interface IModSource
{
    Task<ModSearchResult> SearchAsync(ModKind kind, string query, int page, string? mc, string? loader, CancellationToken ct);
    Task<List<ModVersionInfo>> GetVersionsAsync(ModHit hit, CancellationToken ct);
    Task<ModDetail> GetDetailAsync(ModHit hit, string? mc, string? loader, CancellationToken ct);
    Task<ModInstallResult> InstallAsync(ModHit hit, string mc, string loader, string gameDir,
        Action<double, string> report, CancellationToken ct, string? versionId = null);
    Task<string> DownloadModpackAsync(ModHit hit, string cacheDir, Action<double, string> report,
        CancellationToken ct, string? versionId = null);
}

/// <summary>Adapter chung cho các nguồn dùng chung model và cơ chế cài đặt hiện có.</summary>
internal abstract class ModSourceAdapter : IModSource
{
    private readonly string _source;
    private readonly ModBrowser _browser;

    protected ModSourceAdapter(string source, Action<string> log, string? key = null)
    {
        _source = source;
        _browser = new ModBrowser(log, key);
    }

    public Task<ModSearchResult> SearchAsync(ModKind kind, string query, int page, string? mc, string? loader, CancellationToken ct) =>
        _browser.SearchAsync(_source, kind, query, page, mc, loader, ct);

    public Task<List<ModVersionInfo>> GetVersionsAsync(ModHit hit, CancellationToken ct) =>
        _browser.GetVersionsAsync(EnsureSource(hit), ct);

    public Task<ModDetail> GetDetailAsync(ModHit hit, string? mc, string? loader, CancellationToken ct) =>
        _browser.GetDetailAsync(EnsureSource(hit), mc, loader, ct);

    public Task<ModInstallResult> InstallAsync(ModHit hit, string mc, string loader, string gameDir,
        Action<double, string> report, CancellationToken ct, string? versionId = null) =>
        _browser.InstallAsync(EnsureSource(hit), mc, loader, gameDir, report, ct, versionId);

    public Task<string> DownloadModpackAsync(ModHit hit, string cacheDir, Action<double, string> report,
        CancellationToken ct, string? versionId = null) =>
        _browser.DownloadModpackAsync(EnsureSource(hit), cacheDir, report, ct, versionId);

    protected virtual ModHit EnsureSource(ModHit hit) =>
        hit.Source == _source ? hit : throw new ModException("Mục tải không thuộc nguồn đang chọn.");
}

/// <summary>Nguồn Modrinth, không cần API key.</summary>
public sealed class ModrinthService : ModSourceAdapter
{
    public ModrinthService(Action<string> log) : base("Modrinth", log) { }
}

/// <summary>Nguồn CurseForge, dùng API key được phân giải từ Cài đặt hoặc biến môi trường.</summary>
public sealed class CurseForgeService : ModSourceAdapter
{
    private readonly string _key;

    public CurseForgeService(Action<string> log, string? key) : base("CurseForge", log, key) => _key = key ?? "";

    public Task<bool> ValidateApiKeyAsync(CancellationToken ct) =>
        new ModBrowser(_ => { }, _key).ValidateCurseForgeKeyAsync(ct);
}
