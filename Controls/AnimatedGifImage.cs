using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace KittyDy0Launcher.Controls;

/// <summary>
/// Hiển thị ảnh icon mod/resource pack, gồm cả GIF động.
/// Hoạt ảnh chỉ chạy khi control đang được hiển thị trong giao diện.
/// </summary>
public sealed class AnimatedGifImage : Image
{
    public static readonly DependencyProperty SourceUrlProperty = DependencyProperty.Register(
        nameof(SourceUrl), typeof(string), typeof(AnimatedGifImage),
        new PropertyMetadata(null, OnSourceUrlChanged));

    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cdn.modrinth.com",
        "media.forgecdn.net",
        "media.curseforge.com",
        "cdn.curseforge.com",
        "edge.forgecdn.net",
        "mediafilez.forgecdn.net"
    };
    private static readonly ConcurrentDictionary<string, Task<ImageAsset?>> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly DispatcherTimer _timer;
    private ImageAsset? _asset;
    private int _frameIndex;
    private int _loadVersion;

    public AnimatedGifImage()
    {
        Stretch = Stretch.UniformToFill;
        SnapsToDevicePixels = true;
        _timer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(100)
        };
        _timer.Tick += OnAnimationTick;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public string? SourceUrl
    {
        get => (string?)GetValue(SourceUrlProperty);
        set => SetValue(SourceUrlProperty, value);
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(18) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("KittyDy0Launcher/5.2 (mod image preview)");
        return client;
    }

    private static void OnSourceUrlChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var control = (AnimatedGifImage)sender;
        control._loadVersion++;
        control.StopAnimation();
        control._asset = null;
        control.Source = null;
        if (control.IsLoaded) _ = control.LoadSourceAsync(control._loadVersion);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_asset != null) StartAnimation();
        else _ = LoadSourceAsync(_loadVersion);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => StopAnimation();

    private async Task LoadSourceAsync(int version)
    {
        var url = SourceUrl;
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !AllowedHosts.Contains(uri.Host))
            return;

        try
        {
            var asset = await Cache.GetOrAdd(uri.AbsoluteUri, static key => DownloadAssetAsync(key));
            if (version != _loadVersion || !IsLoaded || asset == null) return;

            _asset = asset;
            _frameIndex = 0;
            Source = asset.Frames[0];
            StartAnimation();
        }
        catch
        {
            // Giữ ô ảnh thay thế bên dưới nếu URL hỏng hoặc máy chủ ảnh không truy cập được.
        }
    }

    private static async Task<ImageAsset?> DownloadAssetAsync(string url)
    {
        try
        {
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            var finalUri = response.RequestMessage?.RequestUri;
            if (finalUri == null || finalUri.Scheme != Uri.UriSchemeHttps ||
                !AllowedHosts.Contains(finalUri.Host))
                return null;

            if (response.Content.Headers.ContentLength is > 4_000_000) return null;
            var bytes = await response.Content.ReadAsByteArrayAsync();
            if (bytes.Length is 0 or > 4_000_000) return null;

            using var stream = new MemoryStream(bytes);
            if (IsGif(bytes))
            {
                var decoder = new GifBitmapDecoder(
                    stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var frames = decoder.Frames.Take(120).Select(ScaleFrame).ToArray();
                if (frames.Length == 0) return null;
                var delays = decoder.Frames.Take(frames.Length).Select(ReadFrameDelay).ToArray();
                return new ImageAsset(frames, delays);
            }

            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 128;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return new ImageAsset(new BitmapSource[] { bitmap }, new[] { TimeSpan.FromMilliseconds(100) });
        }
        catch
        {
            return null;
        }
    }

    private static bool IsGif(byte[] bytes) =>
        bytes.Length >= 6 &&
        (bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' &&
         bytes[3] == (byte)'8' && (bytes[4] == (byte)'7' || bytes[4] == (byte)'9') &&
         bytes[5] == (byte)'a');

    private static BitmapSource ScaleFrame(BitmapSource frame)
    {
        var scale = Math.Min(128d / frame.PixelWidth, 128d / frame.PixelHeight);
        if (scale >= 1)
        {
            if (frame.CanFreeze && !frame.IsFrozen) frame.Freeze();
            return frame;
        }

        var scaled = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
        if (scaled.CanFreeze) scaled.Freeze();
        return scaled;
    }

    private static TimeSpan ReadFrameDelay(BitmapFrame frame)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata metadata &&
                metadata.ContainsQuery("/grctlext/Delay"))
            {
                var raw = metadata.GetQuery("/grctlext/Delay");
                var hundredths = raw switch
                {
                    ushort value => (int)value,
                    short value => (int)value,
                    byte value => (int)value,
                    int value => value,
                    _ => 10
                };
                return TimeSpan.FromMilliseconds(Math.Clamp(hundredths * 10, 60, 2_000));
            }
        }
        catch
        {
            // Một số GIF bỏ metadata thời gian; dùng nhịp mặc định.
        }

        return TimeSpan.FromMilliseconds(100);
    }

    private void StartAnimation()
    {
        if (!IsLoaded || _asset is not { Frames.Length: > 1 }) return;
        _frameIndex = 0;
        Source = _asset.Frames[0];
        _timer.Interval = _asset.Delays[0];
        _timer.Start();
    }

    private void StopAnimation()
    {
        if (_timer.IsEnabled) _timer.Stop();
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        if (_asset is not { Frames.Length: > 1 }) { StopAnimation(); return; }
        _frameIndex = (_frameIndex + 1) % _asset.Frames.Length;
        Source = _asset.Frames[_frameIndex];
        _timer.Interval = _asset.Delays[_frameIndex];
    }

    private sealed record ImageAsset(BitmapSource[] Frames, TimeSpan[] Delays);
}
