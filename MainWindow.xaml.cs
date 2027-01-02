using System.Diagnostics;
using KittyDy0Launcher.Controls;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace KittyDy0Launcher;

public partial class MainWindow : LiquidGlassWindow
{
    private readonly MainViewModel _vm = new();
    private ScrollViewer? _modResultsScrollViewer;
    private DispatcherTimer? _modResultsScrollTimer;
    private double _modResultsScrollTarget;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        ApplyDesktopTransparency(_vm.DesktopTransparent);
        _vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(MainViewModel.DesktopTransparent) or nameof(MainViewModel.LiquidGlassOn))
                Dispatcher.Invoke(() => ApplyDesktopTransparency(_vm.DesktopTransparent));
        };
        Window_StateChanged(this, EventArgs.Empty);

        // Có launcher thứ hai được mở: đưa cửa sổ này lên trước, hoặc nhập file .mrpack được gửi tới
        // Đổi ảnh nền thì chụp lại nền để thấu kính khúc xạ đúng ảnh mới (chờ giao diện vẽ xong rồi mới chụp)
        _vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.BackgroundImage))
                Dispatcher.InvokeAsync(() =>
                {
                    GlassBackdrop.Invalidate();
                    ApplyAdaptiveTextContrast();
                }, DispatcherPriority.Render);
        };

        ThemeManager.Changed += ThemeChanged; // đổi vị trí menu và độ tương phản chữ thì áp dụng ngay
        SystemEvents.UserPreferenceChanged += SystemUserPreferenceChanged;

        SingleInstance.ActivateRequested += BringToFront;
        SingleInstance.FileRequested += OnFileRequested;
        Closed += (_, _) =>
        {
            ThemeManager.Changed -= ThemeChanged;
            SystemEvents.UserPreferenceChanged -= SystemUserPreferenceChanged;
            SingleInstance.ActivateRequested -= BringToFront;
            SingleInstance.FileRequested -= OnFileRequested;
        };

        // Ẩn launcher khi game chạy, hiện lại khi game thoát
        _vm.GameStateChanged += running =>
        {
            if (!_vm.HideOnPlay) return;
            if (running)
            {
                WindowState = WindowState.Minimized;
            }
            else
            {
                WindowState = WindowState.Normal;
                Activate();
            }
        };

        Loaded += (_, _) =>
        {
            // Ảnh nền làm nguồn khúc xạ cho mọi thấu kính kính-lỏng
            GlassBackdrop.SetSource(_vm.DesktopTransparent ? null : BackdropArt);
            ApplyAdaptiveTextContrast();

            // Vị trí thanh menu theo cá nhân hóa (đặt trước khi định vị chỉ báo)
            ApplyNavDock();

            MoveIndicator(NavHome, animate: false);
            ShowPage("home");

            if (ThemeManager.RefractionNotice is { } note)
                MessageBox.Show(note, "KittyDy0 Launcher", MessageBoxButton.OK, MessageBoxImage.Information);

            // Windows mở launcher bằng file .mrpack (bấm đúp): nhập modpack đó
            if (App.StartupFile != null) OnFileRequested(App.StartupFile);
        };
    }

    /// <summary>Đưa cửa sổ lên trước kể cả khi đang thu nhỏ.</summary>
    private void BringToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Show();
        Activate();
        Topmost = true;   // mẹo để Windows chịu đưa cửa sổ lên trước
        Topmost = false;
        Focus();
    }

    /// <summary>Nhập file modpack được mở từ bên ngoài (đã có hỏi xác nhận trong ViewModel).</summary>
    private async void OnFileRequested(string path)
    {
        BringToFront();
        NavInstances.IsChecked = true; // chuyển sang tab Instance để thấy instance mới
        try
        {
            await _vm.ImportModpackFileAsync(path, confirm: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Không nhập được modpack: " + ex.Message, "KittyDy0 Launcher",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>Bấm vào nền mờ phía ngoài thẻ chi tiết thì đóng (bấm vào trong thẻ thì không).</summary>
    private void ModDetailBackdrop_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender)) _vm.CloseModDetailCommand.Execute(null);
    }

    /// <summary>Gắn bộ cuộn pixel mượt cho riêng danh sách kết quả tải về.</summary>
    private void ModResultsList_Loaded(object sender, RoutedEventArgs e)
    {
        _modResultsScrollViewer = FindVisualChild<ScrollViewer>(ModResultsList);
        if (_modResultsScrollViewer == null) return;

        _modResultsScrollViewer.ScrollChanged -= ModResultsScrollViewer_ScrollChanged;
        _modResultsScrollViewer.ScrollChanged += ModResultsScrollViewer_ScrollChanged;
        _modResultsScrollTarget = _modResultsScrollViewer.VerticalOffset;

        if (_modResultsScrollTimer == null)
        {
            _modResultsScrollTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };
            _modResultsScrollTimer.Tick += ModResultsScrollTimer_Tick;
        }
    }

    /// <summary>Chặn cuộn mặc định theo từng mục và nội suy offset để danh sách trượt êm.</summary>
    private void ModResultsList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var viewer = _modResultsScrollViewer ?? FindVisualChild<ScrollViewer>(ModResultsList);
        if (viewer == null || e.Delta == 0) return;

        if (_modResultsScrollTimer == null)
        {
            _modResultsScrollTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };
            _modResultsScrollTimer.Tick += ModResultsScrollTimer_Tick;
        }

        var start = _modResultsScrollTimer.IsEnabled ? _modResultsScrollTarget : viewer.VerticalOffset;
        var next = Math.Clamp(start - e.Delta * 0.72, 0, viewer.ScrollableHeight);
        _modResultsScrollTarget = next;
        e.Handled = true;

        if (!_modResultsScrollTimer.IsEnabled && Math.Abs(next - viewer.VerticalOffset) > 0.5)
            _modResultsScrollTimer.Start();
    }

    private void ModResultsScrollTimer_Tick(object? sender, EventArgs e)
    {
        var viewer = _modResultsScrollViewer;
        if (viewer == null || !viewer.IsLoaded)
        {
            _modResultsScrollTimer?.Stop();
            return;
        }

        var difference = _modResultsScrollTarget - viewer.VerticalOffset;
        if (Math.Abs(difference) < 0.65)
        {
            viewer.ScrollToVerticalOffset(_modResultsScrollTarget);
            _modResultsScrollTimer?.Stop();
            return;
        }

        // Ease-out: tăng giảm tốc theo khoảng cách còn lại, tránh nhảy nguyên từng card.
        viewer.ScrollToVerticalOffset(viewer.VerticalOffset + difference * 0.24);
    }

    private void ModResultsScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_modResultsScrollTimer == null || !_modResultsScrollTimer.IsEnabled)
            _modResultsScrollTarget = e.VerticalOffset;
        else
            _modResultsScrollTarget = Math.Clamp(
                _modResultsScrollTarget, 0, Math.Max(0, e.ExtentHeight - e.ViewportHeight));
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            var nested = FindVisualChild<T>(child);
            if (nested != null) return nested;
        }

        return null;
    }

    private void DefaultApps_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true });
        }
        catch
        {
            MessageBox.Show("Không mở được Cài đặt Windows. Hãy chuột phải vào file .mrpack, chọn \"Mở bằng\" rồi \"Chọn ứng dụng khác\".",
                "KittyDy0 Launcher", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private Point? _dragStartScreen;
    private Point _dragStartWindow;
    private bool _windowDragging;

    // Di chuyển cửa sổ trong lúc giữ chuột để WPF tiếp tục vẽ các lớp kính.
    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ButtonState != MouseButtonState.Pressed) return;
        if (IsTitleBarControl(e.OriginalSource as DependencyObject)) return;
        if (e.ClickCount == 2)
        {
            ToggleMaximizeRestore();
            e.Handled = true;
            return;
        }
        if (WindowState != WindowState.Normal) return;

        _dragStartScreen = PointToScreen(e.GetPosition(this));
        _dragStartWindow = new Point(Left, Top);
        _windowDragging = false;
        Mouse.Capture(TitleBarGrid, CaptureMode.Element);
        e.Handled = true;
    }

    private bool IsTitleBarControl(DependencyObject? source)
    {
        while (source != null && source != TitleBarGrid)
        {
            if (source is System.Windows.Controls.Primitives.ButtonBase or
                System.Windows.Controls.Primitives.Selector or
                System.Windows.Controls.TextBox or System.Windows.Controls.ComboBox)
                return true;
            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private void TitleBar_MouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStartScreen is not Point start || e.LeftButton != MouseButtonState.Pressed) return;
        var screen = PointToScreen(e.GetPosition(this));
        var delta = screen - start;
        var transform = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var dip = transform.Transform(delta);
        if (!_windowDragging && Math.Abs(dip.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(dip.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _windowDragging = true;
        SetCurrentValue(LeftProperty, _dragStartWindow.X + dip.X);
        SetCurrentValue(TopProperty, _dragStartWindow.Y + dip.Y);
    }

    private void TitleBar_MouseUp(object sender, MouseButtonEventArgs e) => EndTitleBarDrag();

    private void TitleBar_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, TitleBarGrid)) EndTitleBarDrag();
    }

    private void EndTitleBarDrag()
    {
        _dragStartScreen = null;
        _windowDragging = false;
        if (Mouse.Captured == TitleBarGrid) Mouse.Capture(null);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeRestore_Click(object sender, RoutedEventArgs e) => ToggleMaximizeRestore();

    private void ToggleMaximizeRestore()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    /// <summary>Ẩn lớp artwork và làm nền cửa sổ trong suốt để thấy desktop phía sau.</summary>
    private void ApplyDesktopTransparency(bool enabled)
    {
        if (WindowFrame == null || BackdropArt == null) return;
        WindowFrame.Background = enabled ? Brushes.Transparent : (Brush)FindResource("WindowBg");
        BackdropArt.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        if (enabled && _vm.LiquidGlassOn)
        {
            // Kính sáng trên wallpaper sáng, kính tối trên wallpaper tối. Lớp phủ nhẹ hơn
            // để desktop vẫn nhìn xuyên qua, trong khi viền, gloss và bóng Liquid Glass còn nguyên.
            var lightBackground = TryGetVisibleBackgroundLuminance(out var luminance) && luminance >= 0.179;
            var tint = new LinearGradientBrush(
                lightBackground
                    ? Color.FromArgb(0x78, 0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(0x78, 0x29, 0x1A, 0x24),
                lightBackground
                    ? Color.FromArgb(0x62, 0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(0x62, 0x16, 0x0D, 0x18), 90);
            tint.Freeze();
            Resources["LgDesktopTint"] = tint;
        }
        else Resources.Remove("LgDesktopTint");
        if (IsLoaded) GlassBackdrop.SetSource(enabled ? null : BackdropArt);
        WindowFrame.BorderBrush = enabled
            ? new SolidColorBrush(Color.FromArgb(0x55, 0xFF, 0xE5, 0x7F))
            : new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xE5, 0x7F));
        ApplyAdaptiveTextContrast();
    }

    private void ThemeChanged()
    {
        ApplyNavDock();
        ApplyAdaptiveTextContrast();
    }

    private void SystemUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.Desktop or UserPreferenceCategory.General) || !_vm.DesktopTransparent)
            return;

        Dispatcher.BeginInvoke(new Action(() => ApplyDesktopTransparency(true)), DispatcherPriority.Background);
    }

    /// <summary>Trong chế độ nhìn xuyên, chọn chữ đen/trắng theo độ sáng wallpaper hiện tại.</summary>
    private void ApplyAdaptiveTextContrast()
    {
        var prefs = ThemeManager.Prefs.Clone();
        if (_vm.DesktopTransparent && _vm.LiquidGlassOn && TryGetVisibleBackgroundLuminance(out var luminance))
            prefs.TextColor = luminance >= 0.179 ? "#111111" : "#FFFFFF";

        // Dùng bản sao để màu tự động không ghi đè màu chữ người dùng đã lưu trong Cài đặt.
        ThemePersonalizer.Apply(prefs, _vm.LiquidGlassOn);
    }

    private bool TryGetVisibleBackgroundLuminance(out double luminance)
    {
        if (_vm.DesktopTransparent && TryGetDesktopWallpaperLuminance(out luminance)) return true;
        if (_vm.BackgroundImage is BitmapSource image && TryGetAverageLuminance(image, out luminance)) return true;
        luminance = 0;
        return false;
    }

    private static bool TryGetDesktopWallpaperLuminance(out double luminance)
    {
        luminance = 0;
        try
        {
            var path = Registry.GetValue(
                @"HKEY_CURRENT_USER\Control Panel\Desktop", "WallPaper", null) as string;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                luminance = ColorLuminance(SystemColors.DesktopColor);
                return true;
            }

            using var stream = File.OpenRead(path);
            var decoder = BitmapDecoder.Create(
                stream, BitmapCreateOptions.IgnoreImageCache, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames.FirstOrDefault();
            return frame != null && TryGetAverageLuminance(frame, out luminance);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetAverageLuminance(BitmapSource source, out double luminance)
    {
        luminance = 0;
        if (source.PixelWidth < 1 || source.PixelHeight < 1) return false;

        try
        {
            BitmapSource small = source;
            var longestSide = Math.Max(source.PixelWidth, source.PixelHeight);
            if (longestSide > 32)
            {
                var scale = 32.0 / longestSide;
                small = new TransformedBitmap(source, new ScaleTransform(scale, scale));
            }

            if (small.Format != PixelFormats.Bgra32)
                small = new FormatConvertedBitmap(small, PixelFormats.Bgra32, null, 0);

            var stride = small.PixelWidth * 4;
            var pixels = new byte[stride * small.PixelHeight];
            small.CopyPixels(pixels, stride, 0);

            double total = 0;
            var count = 0;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                var alpha = pixels[i + 3] / 255.0;
                var red = pixels[i + 2] * alpha + SystemColors.DesktopColor.R * (1 - alpha);
                var green = pixels[i + 1] * alpha + SystemColors.DesktopColor.G * (1 - alpha);
                var blue = pixels[i] * alpha + SystemColors.DesktopColor.B * (1 - alpha);
                total += 0.2126 * LinearChannel(red) + 0.7152 * LinearChannel(green) + 0.0722 * LinearChannel(blue);
                count++;
            }

            if (count == 0) return false;
            luminance = total / count;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static double ColorLuminance(Color color) =>
        0.2126 * LinearChannel(color.R) + 0.7152 * LinearChannel(color.G) + 0.0722 * LinearChannel(color.B);

    private static double LinearChannel(double channel)
    {
        var value = channel / 255.0;
        return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowFrame == null || MaxRestoreButton == null) return;

        var maximized = WindowState == WindowState.Maximized;
        MaxRestoreButton.Content = maximized ? "❐" : "□";
        MaxRestoreButton.ToolTip = maximized ? "Khôi phục" : "Phóng to";
        WindowFrame.CornerRadius = maximized ? new CornerRadius(0) : new CornerRadius(20);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void CopyIp_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(GameRunner.ServerHost); }
        catch { /* clipboard có thể đang bị app khác giữ */ }
    }

    // Nhật ký tự cuộn xuống dòng mới nhất
    private void LogBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox tb) tb.ScrollToEnd();
    }

    // PasswordBox không binding được: chuyển mật khẩu sang ViewModel đúng lúc bấm nút rồi xóa ô nhập
    private void ElyLogin_Click(object sender, RoutedEventArgs e)
    {
        _vm.ElyPassword = ElyPassBox.Password;
        if (_vm.ElyLoginCommand.CanExecute(null)) _vm.ElyLoginCommand.Execute(null);
        ElyPassBox.Clear();
    }

    private void CurseForgeSettings_Click(object sender, RoutedEventArgs e)
    {
        NavSettings.IsChecked = true;
    }

    private void GlassInfo_Click(object sender, RoutedEventArgs e) => GlassInfoPopup.IsOpen = true;

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton rb) return;
        MoveIndicator(rb, animate: true);
        ShowPage(rb.Tag as string ?? "home");
    }

    private NavDock? _dock;
    private bool _navVertical;

    private RadioButton? CheckedNavItem() => NavItems.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true);

    /// <summary>
    /// Đặt thanh menu ở phía người dùng chọn (trên, dưới, trái, phải). Trái/phải thì xếp mục theo chiều dọc.
    /// Chỉ làm việc khi vị trí thật sự đổi.
    /// </summary>
    private void ApplyNavDock()
    {
        try
        {
            var dock = ThemeManager.Prefs.MenuDock;
            if (_dock == dock) return;
            _dock = dock;

            // Tháo thanh menu khỏi chỗ cũ
            switch (NavBar.Parent)
            {
                case Panel p: p.Children.Remove(NavBar); break;
                case Border bd: bd.Child = null; break;
            }

            _navVertical = dock is NavDock.Left or NavDock.Right;
            NavItems.Orientation = _navVertical ? Orientation.Vertical : Orientation.Horizontal;

            switch (dock)
            {
                case NavDock.Left:
                    NavSlotLeft.Child = NavBar;
                    break;
                case NavDock.Right:
                    NavSlotRight.Child = NavBar;
                    break;
                case NavDock.Bottom:
                    NavSlotBottom.Child = NavBar;
                    break;
                default:
                    TitleBarGrid.Children.Add(NavBar);
                    Grid.SetColumn(NavBar, 1);
                    NavBar.HorizontalAlignment = HorizontalAlignment.Center;
                    break;
            }

            UpdateLayout(); // đo lại để đặt chỉ báo đúng chỗ ngay
            if (CheckedNavItem() is { } cur) MoveIndicator(cur, animate: false);
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex, "NavDock");
        }
    }

    /// <summary>
    /// Chuyển chỉ báo tới mục menu được chọn, theo chiều ngang hoặc dọc tùy vị trí menu.
    /// Mặc định trượt gọn ~220ms; bật "Hiệu ứng tương tác" thì kéo dãn phủ cả mục cũ lẫn mới rồi nảy vào (~460ms).
    /// Tắt chuyển động (Windows hoặc cài đặt) thì nhảy thẳng tới đích.
    /// </summary>
    private void MoveIndicator(FrameworkElement target, bool animate)
    {
        var p = target.TranslatePoint(new Point(0, 0), NavHost);
        var vert = _navVertical;
        var pos1 = vert ? p.Y : p.X;
        var len1 = vert ? target.ActualHeight : target.ActualWidth;
        NavIndicator.Opacity = 1;

        var moveProp = vert ? TranslateTransform.YProperty : TranslateTransform.XProperty;
        var otherMove = vert ? TranslateTransform.XProperty : TranslateTransform.YProperty;
        var sizeProp = vert ? HeightProperty : WidthProperty;
        var squashProp = vert ? ScaleTransform.ScaleXProperty : ScaleTransform.ScaleYProperty;

        var pos0 = vert ? NavMove.Y : NavMove.X;
        var len0 = vert ? NavIndicator.ActualHeight : NavIndicator.ActualWidth;

        // Trục còn lại luôn khớp kích thước mục
        if (vert) NavIndicator.Width = target.ActualWidth; else NavIndicator.Height = target.ActualHeight;
        NavMove.BeginAnimation(otherMove, null);
        if (vert) NavMove.X = 0; else NavMove.Y = 0;

        if (!animate || !ThemeManager.MotionEnabled || len0 < 1)
        {
            NavMove.BeginAnimation(moveProp, null);
            NavIndicator.BeginAnimation(WidthProperty, null);
            NavIndicator.BeginAnimation(HeightProperty, null);
            NavScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            NavScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            NavScale.ScaleX = 1;
            NavScale.ScaleY = 1;
            if (vert) { NavMove.Y = pos1; NavIndicator.Height = len1; NavIndicator.Width = target.ActualWidth; }
            else { NavMove.X = pos1; NavIndicator.Width = len1; NavIndicator.Height = target.ActualHeight; }
            return;
        }

        if (!ThemeManager.FancyEffects)
        {
            // Trượt đơn giản, không kéo dãn hay nảy
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var dur = TimeSpan.FromMilliseconds(220);
            NavMove.BeginAnimation(moveProp, new DoubleAnimation(pos1, dur) { EasingFunction = ease });
            NavIndicator.BeginAnimation(sizeProp, new DoubleAnimation(len1, dur) { EasingFunction = ease });
            return;
        }

        // Kéo dãn: phủ từ mép đầu tới mép cuối của mục cũ và mục mới
        var start = Math.Min(pos0, pos1);
        var span = Math.Max(pos0 + len0, pos1 + len1) - start;
        var total = TimeSpan.FromMilliseconds(460);
        var stretchEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        var settleEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.3 };

        var am = new DoubleAnimationUsingKeyFrames { Duration = total };
        am.KeyFrames.Add(new EasingDoubleKeyFrame(pos0, KeyTime.FromPercent(0)));
        am.KeyFrames.Add(new EasingDoubleKeyFrame(start, KeyTime.FromPercent(0.38), stretchEase));
        am.KeyFrames.Add(new EasingDoubleKeyFrame(pos1, KeyTime.FromPercent(1), settleEase));

        var al = new DoubleAnimationUsingKeyFrames { Duration = total };
        al.KeyFrames.Add(new EasingDoubleKeyFrame(len0, KeyTime.FromPercent(0)));
        al.KeyFrames.Add(new EasingDoubleKeyFrame(span, KeyTime.FromPercent(0.38), stretchEase));
        al.KeyFrames.Add(new EasingDoubleKeyFrame(len1, KeyTime.FromPercent(1), settleEase));

        var sq = new DoubleAnimationUsingKeyFrames { Duration = total };
        sq.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromPercent(0)));
        sq.KeyFrames.Add(new EasingDoubleKeyFrame(0.86, KeyTime.FromPercent(0.38), stretchEase));
        sq.KeyFrames.Add(new EasingDoubleKeyFrame(1.06, KeyTime.FromPercent(0.75), stretchEase));
        sq.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromPercent(1), stretchEase));

        NavMove.BeginAnimation(moveProp, am);
        NavIndicator.BeginAnimation(sizeProp, al);
        NavScale.BeginAnimation(squashProp, sq);
    }

    private void ShowPage(string tag)
    {
        PageHome.Visibility = tag == "home" ? Visibility.Visible : Visibility.Collapsed;
        PageInstances.Visibility = tag == "instances" ? Visibility.Visible : Visibility.Collapsed;
        PageMods.Visibility = tag == "mods" ? Visibility.Visible : Visibility.Collapsed;
        PageAccounts.Visibility = tag == "accounts" ? Visibility.Visible : Visibility.Collapsed;
        PageLog.Visibility = tag == "log" ? Visibility.Visible : Visibility.Collapsed;
        PageNews.Visibility = tag == "news" ? Visibility.Visible : Visibility.Collapsed;
        PageSettings.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;

        // Mở tab Mods lần đầu thì hiện luôn danh sách mod phổ biến cho instance đang chọn
        if (tag == "mods" && _vm.ModResults.Count == 0 && _vm.SearchModsCommand.CanExecute(null))
            _vm.SearchModsCommand.Execute(null);
    }
}
