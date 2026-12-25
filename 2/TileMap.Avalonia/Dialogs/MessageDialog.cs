using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace TileMapAvalonia.Dialogs;

/// <summary>Простые модальные сообщения (в Avalonia нет встроенного MessageBox).</summary>
public static class MessageDialog
{
    public static async Task ShowInfoAsync(Window owner, string title, string message)
    {
        Window dialog = Create(title, message, out StackPanel buttons);
        var ok = new Button
        {
            Content = "OK",
            MinWidth = 90,
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = new SolidColorBrush(Color.Parse("#2563EB"))
        };
        ok.Click += (_, _) => dialog.Close();
        buttons.Children.Add(ok);
        await dialog.ShowDialog(owner);
    }

    public static async Task<bool> ShowConfirmAsync(Window owner, string title, string message)
    {
        Window dialog = Create(title, message, out StackPanel buttons);

        var no = new Button { Content = "Нет", MinWidth = 90 };
        no.Click += (_, _) => dialog.Close(false);

        var yes = new Button
        {
            Content = "Да",
            MinWidth = 90,
            Background = new SolidColorBrush(Color.Parse("#2563EB"))
        };
        yes.Click += (_, _) => dialog.Close(true);

        buttons.Children.Add(no);
        buttons.Children.Add(yes);

        return await dialog.ShowDialog<bool>(owner);
    }

    private static Window Create(string title, string message, out StackPanel buttons)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 480,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.Parse("#0F172A"))
        };

        var text = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.Parse("#E5E7EB")),
            FontSize = 13,
            Margin = new Thickness(20, 20, 20, 14)
        };

        buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(20, 0, 20, 18)
        };

        var root = new StackPanel();
        root.Children.Add(text);
        root.Children.Add(buttons);
        dialog.Content = root;

        return dialog;
    }
}
