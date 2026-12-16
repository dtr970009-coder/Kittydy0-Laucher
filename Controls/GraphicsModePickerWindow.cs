using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace KittyDy0Launcher;

/// <summary>
/// Asks which graphics backend to use for this launch only.
/// The saved RustGraphicsSettings.Mode remains the default for the next launch.
/// </summary>
public sealed class GraphicsModePickerWindow : Window
{
    public GraphicsMode? SelectedMode { get; private set; }

    private GraphicsModePickerWindow(GraphicsMode currentMode)
    {
        Title = "Chọn API đồ họa trước khi vào game";
        Width = 500;
        SizeToContent = SizeToContent.Height;
        MinHeight = 360;
        MaxHeight = 620;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.ToolWindow;
        ShowInTaskbar = false;
        Background = new SolidColorBrush(Color.FromRgb(27, 20, 25));
        Foreground = Brushes.White;
        FontFamily = new FontFamily("Segoe UI");

        var root = new StackPanel { Margin = new Thickness(22) };
        root.Children.Add(new TextBlock
        {
            Text = "Chọn API đồ họa",
            FontSize = 23,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 0, 6)
        });
        root.Children.Add(new TextBlock
        {
            Text = "Chọn cách khởi chạy cho lần chơi này. Bạn có thể đổi lại ở lần mở tiếp theo.",
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(205, 190, 198)),
            Margin = new Thickness(0, 0, 0, 16)
        });

        AddModeButton(root, GraphicsMode.Auto, "Tự động (khuyên dùng)",
            "Tự dò Vulkan; nếu không dùng được sẽ thử Alternative đã cấu hình, rồi Minecraft thường.",
            currentMode);
        AddModeButton(root, GraphicsMode.Vulkan, "Vulkan",
            "Thử khởi chạy Rust bằng Vulkan, kể cả khi bước kiểm tra Vulkan không thành công.",
            currentMode);
        AddModeButton(root, GraphicsMode.Alternative, "Alternative",
            "Dùng chế độ thay thế cùng AlternativeArgs / AlternativeEnv đã cấu hình.",
            currentMode);
        AddModeButton(root, GraphicsMode.Vanilla, "Minecraft thường 26.3",
            "Bỏ qua engine Rust/Horizon và vào thẳng Minecraft Java 26.3.",
            currentMode);

        var cancel = new Button
        {
            Content = "Hủy",
            MinHeight = 36,
            MinWidth = 92,
            Padding = new Thickness(16, 7, 16, 7),
            Margin = new Thickness(0, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            IsCancel = true
        };
        root.Children.Add(cancel);
        Content = root;
    }

    private void AddModeButton(
        Panel parent,
        GraphicsMode mode,
        string title,
        string description,
        GraphicsMode currentMode)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = title + (mode == currentMode ? "  ·  Mặc định đã lưu" : ""),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White
        });
        panel.Children.Add(new TextBlock
        {
            Text = description,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(215, 202, 209)),
            Margin = new Thickness(0, 4, 0, 0)
        });

        var button = new Button
        {
            Content = panel,
            Tag = mode,
            Padding = new Thickness(13, 10, 13, 10),
            Margin = new Thickness(0, 0, 0, 9),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = mode == currentMode
                ? new SolidColorBrush(Color.FromRgb(104, 49, 72))
                : new SolidColorBrush(Color.FromRgb(51, 38, 46)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(125, 85, 104)),
            BorderThickness = new Thickness(1)
        };
        button.Click += (_, _) =>
        {
            SelectedMode = mode;
            DialogResult = true;
        };
        parent.Children.Add(button);
    }

    public static GraphicsMode? Choose(Window? owner, GraphicsMode currentMode)
    {
        var dialog = new GraphicsModePickerWindow(currentMode);
        if (owner != null && owner != dialog)
            dialog.Owner = owner;

        return dialog.ShowDialog() == true ? dialog.SelectedMode : null;
    }
}
