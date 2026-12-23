using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace AhsAnnotate.Controls;

/// <summary>Large-button in-app confirmation dialog. Replaces the
/// small native MessageBox on classroom-critical paths so a teacher
/// at board distance can read and tap safely, including fullscreen.
/// Button order/labels mirror MessageBox (Yes / No / Cancel).</summary>
public static class InAppDialog
{
    public static MessageBoxResult ShowYesNoCancel(
        Window owner, string message, string title)
    {
        var result = MessageBoxResult.Cancel;
        var dialog = new Window
        {
            Owner = owner,
            Title = title,
            Width = 520,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Background = Brush("#111E36"),
            Foreground = Brushes.White,
            FontFamily = new FontFamily(
                "Segoe UI, Nirmala UI, Hind Siliguri, Noto Sans Bengali, sans-serif"),
        };
        AutomationProperties.SetName(dialog, title);

        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 20,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 0, 12),
        });
        panel.Children.Add(new TextBlock
        {
            Text = message,
            FontSize = 16,
            LineHeight = 24,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush("#D7E3F4"),
            Margin = new Thickness(0, 0, 0, 22),
        });

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        row.Children.Add(MakeButton("Yes", "#4F46E5", () =>
        {
            result = MessageBoxResult.Yes;
            dialog.Close();
        }, isDefault: false));
        row.Children.Add(MakeButton("No", "#1B2B4A", () =>
        {
            result = MessageBoxResult.No;
            dialog.Close();
        }, isDefault: true));
        row.Children.Add(MakeButton("Cancel", "#1B2B4A", () =>
        {
            result = MessageBoxResult.Cancel;
            dialog.Close();
        }, isDefault: false, isCancel: true));
        panel.Children.Add(row);

        dialog.Content = new Border
        {
            Background = Brush("#111E36"),
            BorderBrush = Brush("#5B7296"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Child = panel,
        };
        dialog.ShowDialog();
        return result;
    }

    private static Button MakeButton(string label, string background,
                                     Action onClick, bool isDefault,
                                     bool isCancel = false)
    {
        var button = new Button
        {
            Content = label,
            MinWidth = 118,
            MinHeight = 54,
            Margin = new Thickness(10, 0, 0, 0),
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            Background = Brush(background),
            BorderBrush = Brush("#5B7296"),
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand,
            IsDefault = isDefault,
            IsCancel = isCancel,
        };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => onClick();
        return button;
    }

    private static SolidColorBrush Brush(string hex) =>
        new((Color)ColorConverter.ConvertFromString(hex));
}
