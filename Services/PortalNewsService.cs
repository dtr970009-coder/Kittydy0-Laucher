using System.Globalization;
using System.Net.Http;
using System.Text.Json;

namespace KittyDy0Launcher;

/// <summary>Một mục tin công khai lấy từ API KittyDy0.</summary>
public sealed class PortalNewsItem
{
    public string Title { get; init; } = "";
    public string Body { get; init; } = "";
    public string DateLabel { get; init; } = "";
    public string Reward { get; init; } = "";
    public bool Featured { get; init; }
}

/// <summary>Kết quả tải hai luồng nội dung công khai của website.</summary>
public sealed class PortalNewsFeed
{
    public IReadOnlyList<PortalNewsItem> Events { get; init; } = Array.Empty<PortalNewsItem>();
    public IReadOnlyList<PortalNewsItem> Updates { get; init; } = Array.Empty<PortalNewsItem>();
    public string StatusMessage { get; init; } = "";
}

/// <summary>
/// Chỉ đọc hai API công khai. Launcher không gọi API đăng/xóa nội dung của website.
/// Các bài chỉ dành cho rank riêng bị loại vì launcher không xác thực phiên KittyDy0 Portal.
/// </summary>
public sealed class PortalNewsService
{
    private static readonly HttpClient Http = new()
    {
        BaseAddress = new Uri("https://kittydy0.online/"),
        Timeout = TimeSpan.FromSeconds(15)
    };

    public async Task<PortalNewsFeed> LoadAsync(CancellationToken cancellationToken = default)
    {
        var eventsTask = FetchSafelyAsync("api/events", "events", isEvent: true, cancellationToken);
        var updatesTask = FetchSafelyAsync("api/updates", "updates", isEvent: false, cancellationToken);
        await Task.WhenAll(eventsTask, updatesTask).ConfigureAwait(false);

        var events = await eventsTask.ConfigureAwait(false);
        var updates = await updatesTask.ConfigureAwait(false);
        var failures = new[] { events.Error, updates.Error }.Where(x => !string.IsNullOrWhiteSpace(x));
        return new PortalNewsFeed
        {
            Events = events.Items,
            Updates = updates.Items,
            StatusMessage = string.Join(" · ", failures)
        };
    }

    private static async Task<(IReadOnlyList<PortalNewsItem> Items, string? Error)> FetchSafelyAsync(
        string endpoint, string arrayName, bool isEvent, CancellationToken cancellationToken)
    {
        try
        {
            return (await FetchItemsAsync(endpoint, arrayName, isEvent, cancellationToken).ConfigureAwait(false), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException or JsonException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var label = isEvent ? "Sự kiện" : "Cập nhật";
            return (Array.Empty<PortalNewsItem>(), label + ": " + ex.Message);
        }
    }

    private static async Task<IReadOnlyList<PortalNewsItem>> FetchItemsAsync(
        string endpoint, string arrayName, bool isEvent, CancellationToken cancellationToken)
    {
        using var response = await Http.GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;

        if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
            throw new InvalidDataException($"API {endpoint} trả về ok=false.");

        if (!root.TryGetProperty(arrayName, out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"API {endpoint} không có mảng {arrayName}.");

        var items = new List<PortalNewsItem>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !IsPublic(row) || !TryGetString(row, "title", out var title))
                continue;

            var body = isEvent
                ? JoinText(TryGetString(row, "summary"), TryGetString(row, "details"))
                : TryGetString(row, "content");
            var start = TryGetString(row, "start");
            var created = TryGetInt64(row, "created");
            var dateLabel = FormatDate(start) ?? FormatTimestamp(created);

            items.Add(new PortalNewsItem
            {
                Title = title,
                Body = body,
                Reward = isEvent ? TryGetString(row, "reward") : "",
                DateLabel = dateLabel,
                Featured = isEvent && TryGetBool(row, "featured")
            });
        }

        return items;
    }

    private static bool IsPublic(JsonElement row)
    {
        if (!row.TryGetProperty("audience", out var audience)) return true;
        if (audience.ValueKind != JsonValueKind.Array) return false;
        return audience.EnumerateArray().Any(x =>
            x.ValueKind == JsonValueKind.String &&
            string.Equals(x.GetString(), "all", StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryGetString(JsonElement row, string name, out string value)
    {
        value = "";
        if (!row.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
            return false;
        value = property.GetString()?.Trim() ?? "";
        return value.Length > 0;
    }

    private static string TryGetString(JsonElement row, string name) =>
        TryGetString(row, name, out var value) ? value : "";

    private static long TryGetInt64(JsonElement row, string name) =>
        row.TryGetProperty(name, out var property) && property.TryGetInt64(out var value) ? value : 0;

    private static bool TryGetBool(JsonElement row, string name) =>
        row.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.True;

    private static string JoinText(string first, string second)
    {
        if (string.IsNullOrWhiteSpace(first)) return second;
        if (string.IsNullOrWhiteSpace(second)) return first;
        if (first.Contains(second, StringComparison.OrdinalIgnoreCase)) return first;
        return first + Environment.NewLine + Environment.NewLine + second;
    }

    private static string? FormatDate(string value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date))
            return null;
        return date.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.GetCultureInfo("vi-VN"));
    }

    private static string FormatTimestamp(long value)
    {
        if (value <= 0) return "";
        try
        {
            // API trả epoch milliseconds; vẫn chấp nhận seconds để tương thích dữ liệu cũ.
            var timestamp = value >= 100_000_000_000L
                ? DateTimeOffset.FromUnixTimeMilliseconds(value)
                : DateTimeOffset.FromUnixTimeSeconds(value);
            return timestamp.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.GetCultureInfo("vi-VN"));
        }
        catch (ArgumentOutOfRangeException)
        {
            return "";
        }
    }
}
