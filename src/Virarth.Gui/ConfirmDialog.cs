using System.Windows;
using System.Windows.Controls;

namespace Virarth.Gui;

/// <summary>OK / Cancel with a "don't show this again" box.</summary>
static class ConfirmDialog
{
    public static (bool Ok, bool DontAsk) Show(Window owner, string text, string okText)
    {
        var w = new Window
        {
            Title = "Virarth", Owner = owner, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        var panel = new StackPanel { Margin = new Thickness(20, 18, 20, 14), MaxWidth = 460 };
        panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        var dontAsk = new CheckBox { Content = "今後このダイアログを表示しない", Margin = new Thickness(0, 16, 0, 0) };
        panel.Children.Add(dontAsk);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var ok = new Button { Content = okText, MinWidth = 90, Padding = new Thickness(10, 3, 10, 3), IsDefault = true };
        var cancel = new Button { Content = "キャンセル", MinWidth = 90, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        ok.Click += (_, _) => w.DialogResult = true;
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        w.Content = panel;
        var result = w.ShowDialog() == true;
        return (result, result && dontAsk.IsChecked == true);
    }
}
