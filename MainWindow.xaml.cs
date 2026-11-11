using System.Diagnostics;
using KittyDy0Launcher.Controls;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace KittyDy0Launcher;

public partial class MainWindow : LiquidGlassWindow
{
    private readonly MainViewModel _vm = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;

        // Có launcher thứ hai được mở: đưa cửa sổ này lên trước, hoặc nhập file .mrpack được gửi tới
        // Đổi ảnh nền thì chụp lại nền để thấu kính khúc xạ đúng ảnh mới (chờ giao diện vẽ xong rồi mới chụp)
        _vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.BackgroundImage))
                Dispatcher.InvokeAsync(GlassBackdrop.Invalidate, System.Windows.Threading.DispatcherPriority.Render);
        };

        SingleInstance.ActivateRequested += BringToFront;
        SingleInstance.FileRequested += OnFileRequested;
        Closed += (_, _) =>
        {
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
            GlassBackdrop.SetSource(BackdropArt);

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

    // Kéo cửa sổ bằng thanh tiêu đề tự vẽ
    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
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

    private void GlassInfo_Click(object sender, RoutedEventArgs e) => GlassInfoPopup.IsOpen = true;

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not RadioButton rb) return;
        MoveIndicator(rb, animate: true);
        ShowPage(rb.Tag as string ?? "home");
    }

    /// <summary>
    /// Chuyển giọt kính vàng tới mục menu được chọn. Khi chuyển, giọt kéo dãn ra phủ cả mục cũ lẫn mới
    /// (như chất lỏng bị kéo), bẹp nhẹ theo chiều dọc rồi co lại và nảy vào đúng mục (~460ms).
    /// Tắt chuyển động (Windows hoặc cài đặt) thì nhảy thẳng tới đích.
    /// </summary>
    private void MoveIndicator(FrameworkElement target, bool animate)
    {
        var p = target.TranslatePoint(new Point(0, 0), NavHost);
        var x1 = p.X;
        var w1 = target.ActualWidth;
        NavIndicator.Height = target.ActualHeight;
        NavIndicator.Opacity = 1;

        var x0 = NavMove.X;
        var w0 = NavIndicator.ActualWidth;

        if (!animate || !ThemeManager.MotionEnabled || w0 < 1)
        {
            NavMove.BeginAnimation(TranslateTransform.XProperty, null);
            NavIndicator.BeginAnimation(WidthProperty, null);
            NavScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            NavMove.X = x1;
            NavIndicator.Width = w1;
            NavScale.ScaleY = 1;
            return;
        }

        // Vùng kéo dãn: phủ từ mép trái nhất tới mép phải nhất của mục cũ và mục mới
        var left = Math.Min(x0, x1);
        var span = Math.Max(x0 + w0, x1 + w1) - left;
        var total = TimeSpan.FromMilliseconds(460);
        var stretchEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        var settleEase = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.3 };

        var ax = new DoubleAnimationUsingKeyFrames { Duration = total };
        ax.KeyFrames.Add(new EasingDoubleKeyFrame(x0, KeyTime.FromPercent(0)));
        ax.KeyFrames.Add(new EasingDoubleKeyFrame(left, KeyTime.FromPercent(0.38), stretchEase));
        ax.KeyFrames.Add(new EasingDoubleKeyFrame(x1, KeyTime.FromPercent(1), settleEase));

        var aw = new DoubleAnimationUsingKeyFrames { Duration = total };
        aw.KeyFrames.Add(new EasingDoubleKeyFrame(w0, KeyTime.FromPercent(0)));
        aw.KeyFrames.Add(new EasingDoubleKeyFrame(span, KeyTime.FromPercent(0.38), stretchEase));
        aw.KeyFrames.Add(new EasingDoubleKeyFrame(w1, KeyTime.FromPercent(1), settleEase));

        // Bẹp khi đang kéo dãn, phình nhẹ khi co lại, rồi về 1
        var ay = new DoubleAnimationUsingKeyFrames { Duration = total };
        ay.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromPercent(0)));
        ay.KeyFrames.Add(new EasingDoubleKeyFrame(0.86, KeyTime.FromPercent(0.38), stretchEase));
        ay.KeyFrames.Add(new EasingDoubleKeyFrame(1.06, KeyTime.FromPercent(0.75), stretchEase));
        ay.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromPercent(1), stretchEase));

        NavMove.BeginAnimation(TranslateTransform.XProperty, ax);
        NavIndicator.BeginAnimation(WidthProperty, aw);
        NavScale.BeginAnimation(ScaleTransform.ScaleYProperty, ay);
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
