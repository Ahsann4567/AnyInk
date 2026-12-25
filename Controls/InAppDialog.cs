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
            Background = Brush("#FFFFFF"),
            Foreground = Brush("#111318"),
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
            Foreground = Brush("#111318"),
            Margin = new Thickness(0, 0, 0, 12),
        });
        panel.Children.Add(new TextBlock
        {
            Text = message,
            FontSize = 16,
            LineHeight = 24,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush("#4F5663"),
            Margin = new Thickness(0, 0, 0, 22),
        });

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        row.Children.Add(MakeButton("Yes", "#1A56DB", () =>
        {
            result = MessageBoxResult.Yes;
            dialog.Close();
        }, isDefault: false));
        row.Children.Add(MakeButton("No", "#EEF1F5", () =>
        {
            result = MessageBoxResult.No;
            dialog.Close();
        }, isDefault: true));
        row.Children.Add(MakeButton("Cancel", "#EEF1F5", () =>
        {
            result = MessageBoxResult.Cancel;
            dialog.Close();
        }, isDefault: false, isCancel: true));
        panel.Children.Add(row);

        dialog.Content = new Border
        {
            Background = Brush("#FFFFFF"),
            BorderBrush = Brush("#CFD4DC"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Child = panel,
        };
        dialog.ShowDialog();
        return result;
    }


    public enum TextEditResult { Save, Delete, Cancel }

    /// <summary>Text annotation editor (Gemini trial): large
    /// touch-friendly box + size slider. Save/Delete/Cancel;
    /// Delete only for an existing annotation.</summary>
    public static (TextEditResult Result, string Text, double Size)
        ShowTextEditor(Window owner, string initial, double size,
                       bool existing)
    {
        var result = TextEditResult.Cancel;
        string text = initial;
        double chosenSize = Models.TextAnnotationModule.ClampSize(size);
        var dialog = new Window
        {
            Owner = owner,
            Title = existing ? "Edit text" : "Add text",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Background = Brush("#FFFFFF"),
            Foreground = Brush("#111318"),
            FontFamily = new FontFamily(
                "Segoe UI, Nirmala UI, Hind Siliguri, Noto Sans Bengali, sans-serif"),
        };
        AutomationProperties.SetName(dialog, dialog.Title);
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock
        {
            Text = dialog.Title,
            FontSize = 20, FontWeight = FontWeights.Bold,
            Foreground = Brush("#111318"),
            Margin = new Thickness(0, 0, 0, 12),
        });
        var box = new TextBox
        {
            Text = initial,
            FontSize = 20,
            MinHeight = 110,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Brush("#FFFFFF"),
            Foreground = Brush("#111318"),
            BorderBrush = Brush("#CFD4DC"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12),
        };
        AutomationProperties.SetName(box, "Annotation text");
        panel.Children.Add(box);
        var sizeLabel = new TextBlock
        {
            Text = $"Text size {chosenSize:0}",
            FontSize = 14, Foreground = Brush("#4F5663"),
            Margin = new Thickness(0, 14, 0, 4),
        };
        panel.Children.Add(sizeLabel);
        var slider = new Slider
        {
            Minimum = Models.TextAnnotationModule.MinSize,
            Maximum = 64, Value = chosenSize,
            TickFrequency = 2, IsSnapToTickEnabled = true,
            MinHeight = 40,
        };
        AutomationProperties.SetName(slider, "Text size");
        slider.ValueChanged += (_, e) =>
        {
            chosenSize = e.NewValue;
            sizeLabel.Text = $"Text size {chosenSize:0}";
            box.FontSize = Math.Clamp(chosenSize, 14, 40);
        };
        panel.Children.Add(slider);
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        if (existing)
            row.Children.Add(MakeButton("Delete", "#EEF1F5", () =>
            {
                result = TextEditResult.Delete;
                dialog.Close();
            }, isDefault: false));
        row.Children.Add(MakeButton("Cancel", "#EEF1F5", () =>
        {
            result = TextEditResult.Cancel;
            dialog.Close();
        }, isDefault: false, isCancel: true));
        row.Children.Add(MakeButton("Save", "#1A56DB", () =>
        {
            result = TextEditResult.Save;
            text = box.Text;
            dialog.Close();
        }, isDefault: false)); // Enter = new line in the box
        panel.Children.Add(row);
        dialog.Content = new Border
        {
            Background = Brush("#FFFFFF"),
            BorderBrush = Brush("#CFD4DC"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Child = panel,
        };
        dialog.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
        dialog.ShowDialog();
        return (result, text, chosenSize);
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
            Foreground = background == "#1A56DB"
                ? Brushes.White : Brush("#111318"),
            Background = Brush(background),
            BorderBrush = Brush("#CFD4DC"),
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
