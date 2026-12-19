using System.Collections.Concurrent;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SkiaSharp;
using Svg.Skia;

namespace KittyDy0Launcher.Controls;

/// <summary>
/// Hiển thị ảnh icon mod/resource pack, gồm GIF động và nhiều định dạng ảnh tĩnh.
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
        "cdn-raw.modrinth.com",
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

    private static bool IsAllowedHost(string host) =>
        AllowedHosts.Contains(host) ||
        host.EndsWith(".modrinth.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".forgecdn.net", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".curseforge.com", StringComparison.OrdinalIgnoreCase);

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
            !IsAllowedHost(uri.Host))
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
            // Giữ ô ảnh thay thế nếu URL hỏng hoặc máy chủ ảnh không truy cập được.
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
                !IsAllowedHost(finalUri.Host))
                return null;

            if (response.Content.Headers.ContentLength is > 4_000_000) return null;
            var bytes = await response.Content.ReadAsByteArrayAsync();
            if (bytes.Length is 0 or > 4_000_000) return null;

            if (IsGif(bytes))
            {
                using var stream = new MemoryStream(bytes);
                var decoder = new GifBitmapDecoder(
                    stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                var frames = decoder.Frames.Take(120).Select(ScaleFrame).ToArray();
                if (frames.Length == 0) return null;
                var delays = decoder.Frames.Take(frames.Length).Select(ReadFrameDelay).ToArray();
                return new ImageAsset(frames, delays);
            }

            // SVG cần được raster hóa; WebP và các raster khác được thử qua Skia trước.
            BitmapSource? frame = LooksLikeSvg(bytes)
                ? DecodeSvg(bytes)
                : DecodeWithSkia(bytes);

            // Dự phòng cho các định dạng WIC của Windows như BMP, JPEG, PNG và TIFF.
            frame ??= DecodeWithWpf(bytes);
            if (frame == null) return null;

            return new ImageAsset(
                new BitmapSource[] { frame },
                new[] { TimeSpan.FromMilliseconds(100) });
        }
        catch
        {
            return null;
        }
    }

    private static bool IsGif(byte[] bytes) =>
        bytes.Length >= 6 &&
        bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' &&
        bytes[3] == (byte)'8' && (bytes[4] == (byte)'7' || bytes[4] == (byte)'9') &&
        bytes[5] == (byte)'a';

    private static bool LooksLikeSvg(byte[] bytes)
    {
        if (bytes.Length == 0) return false;
        var length = Math.Min(bytes.Length, 4096);
        var header = Encoding.UTF8.GetString(bytes, 0, length)
            .TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        return header.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) ||
               (header.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) &&
                header.Contains("<svg", StringComparison.OrdinalIgnoreCase));
    }

    private static BitmapSource? DecodeSvg(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var svg = new SKSvg();
            var picture = svg.Load(stream);
            if (picture == null) return null;

            var bounds = picture.CullRect;
            if (!float.IsFinite(bounds.Width) || !float.IsFinite(bounds.Height) ||
                bounds.Width <= 0 || bounds.Height <= 0)
                return null;

            const float maxSide = 128;
            var scale = Math.Min(maxSide / bounds.Width, maxSide / bounds.Height);
            var width = Math.Clamp((int)Math.Ceiling(bounds.Width * scale), 1, (int)maxSide);
            var height = Math.Clamp((int)Math.Ceiling(bounds.Height * scale), 1, (int)maxSide);

            using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
            using (var canvas = new SKCanvas(bitmap))
            {
                canvas.Clear(SKColors.Transparent);
                canvas.Translate(-bounds.Left * scale, -bounds.Top * scale);
                canvas.Scale(scale);
                canvas.DrawPicture(picture);
                canvas.Flush();
            }

            using var image = SKImage.FromBitmap(bitmap);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            return DecodeWithWpf(encoded.ToArray());
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? DecodeWithSkia(byte[] bytes)
    {
        try
        {
            using var bitmap = SKBitmap.Decode(bytes);
            if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0 ||
                (long)bitmap.Width * bitmap.Height > 16_000_000)
                return null;

            using var image = SKImage.FromBitmap(bitmap);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            return DecodeWithWpf(encoded.ToArray());
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? DecodeWithWpf(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 128;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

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
