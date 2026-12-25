using System;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using TileMapAvalonia.Map;

namespace TileMapAvalonia.Dialogs;

public partial class CameraWindow : Window
{
    private readonly TrafficCamera _camera;
    private readonly HttpClient _http;
    private readonly DispatcherTimer _timer;

    public CameraWindow(TrafficCamera camera)
    {
        InitializeComponent();
        _camera = camera;
        Title = camera.Name;

        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "TileMapCSharp/1.0");

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += async (_, _) => await LoadImageAsync();
        _timer.Start();

        Opened += async (_, _) => await LoadImageAsync();
    }

    private async Task LoadImageAsync()
    {
        try
        {
            byte[] bytes = await _http.GetByteArrayAsync(_camera.ImageUrl);
            using var stream = new System.IO.MemoryStream(bytes);
            var bitmap = new Bitmap(stream);
            CameraImage.Source = bitmap;
            StatusText.Text = $"Обновлено: {DateTime.Now:HH:mm:ss} · {_camera.Name}";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось загрузить кадр: " + ex.Message;
        }
    }

    private async void Refresh_Click(object? sender, RoutedEventArgs e) => await LoadImageAsync();

    private void OpenVideo_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_camera.StreamUrl))
        {
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_camera.StreamUrl)
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // потоковый URL может не открываться в браузере — это нормально
        }
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        _timer.Stop();
        _http.Dispose();
        base.OnClosing(e);
    }
}
