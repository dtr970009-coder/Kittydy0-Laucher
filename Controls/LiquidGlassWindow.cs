using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace KittyDy0Launcher.Controls;

/// <summary>
/// Cửa sổ nền cho launcher: không viền, trong suốt (để tự vẽ bo góc), hỗ trợ kéo cạnh để đổi kích thước
/// và phóng to đúng vùng làm việc của màn hình (không che thanh taskbar).
/// </summary>
public class LiquidGlassWindow : Window
{
    private const int WmNcHitTest = 0x0084;
    private const int WmGetMinMaxInfo = 0x0024;

    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTop = 12;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;

    private const uint MonitorDefaultToNearest = 2;
    private HwndSource? _hwndSource;

    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.Register(
        nameof(CornerRadius), typeof(CornerRadius), typeof(LiquidGlassWindow), new PropertyMetadata(new CornerRadius(20)));

    /// <summary>Bo góc của cửa sổ (tự vẽ, mặc định 20px).</summary>
    public CornerRadius CornerRadius
    {
        get => (CornerRadius)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public LiquidGlassWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;

        Loaded += (_, _) => FitToWorkArea();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var handle = new WindowInteropHelper(this).Handle;
        _hwndSource = HwndSource.FromHwnd(handle);
        _hwndSource?.AddHook(WindowProc);
    }

    protected override void OnClosed(EventArgs e)
    {
        _hwndSource?.RemoveHook(WindowProc);
        _hwndSource = null;
        base.OnClosed(e);
    }

    private IntPtr WindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmGetMinMaxInfo)
        {
            ApplyMaximizeBounds(hwnd, lParam);
            handled = true;
            return IntPtr.Zero;
        }

        if (message != WmNcHitTest ||
            (ResizeMode != ResizeMode.CanResize && ResizeMode != ResizeMode.CanResizeWithGrip) ||
            WindowState != WindowState.Normal)
            return IntPtr.Zero;

        // LPARAM chứa tọa độ màn hình dạng signed 16-bit.
        var packed = lParam.ToInt64();
        var screenX = unchecked((short)(packed & 0xFFFF));
        var screenY = unchecked((short)((packed >> 16) & 0xFFFF));

        if (!GetWindowRect(hwnd, out var bounds))
            return IntPtr.Zero;

        // Dùng pixel vật lý để vùng kéo cạnh vẫn đúng khi Windows đổi DPI.
        var dpi = GetDpiScale(hwnd);
        var edge = Math.Max(7, (int)Math.Round(8 * dpi));

        var left = screenX >= bounds.Left && screenX < bounds.Left + edge;
        var right = screenX < bounds.Right && screenX >= bounds.Right - edge;
        var top = screenY >= bounds.Top && screenY < bounds.Top + edge;
        var bottom = screenY < bounds.Bottom && screenY >= bounds.Bottom - edge;

        var hit = top
            ? left ? HtTopLeft : right ? HtTopRight : HtTop
            : bottom
                ? left ? HtBottomLeft : right ? HtBottomRight : HtBottom
                : left ? HtLeft : right ? HtRight : 0;

        if (hit == 0) return IntPtr.Zero;

        handled = true;
        return new IntPtr(hit);
    }

    /// <summary>Đặt giới hạn phóng to theo vùng làm việc của màn hình đang chứa cửa sổ.</summary>
    private void ApplyMaximizeBounds(IntPtr hwnd, IntPtr lParam)
    {
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero) return;

        var monitorInfo = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref monitorInfo)) return;

        var info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        info.MaxPosition.X = monitorInfo.Work.Left - monitorInfo.Monitor.Left;
        info.MaxPosition.Y = monitorInfo.Work.Top - monitorInfo.Monitor.Top;
        info.MaxSize.X = monitorInfo.Work.Right - monitorInfo.Work.Left;
        info.MaxSize.Y = monitorInfo.Work.Bottom - monitorInfo.Work.Top;

        var scale = GetDpiScale(hwnd);
        info.MinTrackSize.X = Math.Max(1, (int)Math.Ceiling(MinWidth * scale));
        info.MinTrackSize.Y = Math.Max(1, (int)Math.Ceiling(MinHeight * scale));

        Marshal.StructureToPtr(info, lParam, false);
    }

    private static double GetDpiScale(IntPtr hwnd)
    {
        try
        {
            var dpi = GetDpiForWindow(hwnd);
            return dpi > 0 ? dpi / 96d : 1d;
        }
        catch (EntryPointNotFoundException)
        {
            return 1d;
        }
    }

    /// <summary>Thu cửa sổ lại nếu lớn hơn vùng làm việc (màn hình nhỏ hoặc DPI cao).</summary>
    private void FitToWorkArea()
    {
        var wa = SystemParameters.WorkArea;
        if (Width > wa.Width) Width = wa.Width;
        if (Height > wa.Height) Height = wa.Height;
        if (Left < wa.Left || Top < wa.Top || Left + Width > wa.Right || Top + Height > wa.Bottom)
        {
            Left = wa.Left + (wa.Width - Width) / 2;
            Top = wa.Top + (wa.Height - Height) / 2;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
