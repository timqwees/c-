using System;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using TileMapAvalonia.Map;

namespace TileMapAvalonia.Dialogs;

public partial class CacheSettingsWindow : Window
{
    private readonly TileCache _cache;

    public CacheSettingsWindow(TileCache cache)
    {
        InitializeComponent();
        _cache = cache;

        CacheOptions options = cache.Options;
        EnabledBox.IsChecked = options.Enabled;
        TtlBox.Text = options.TtlDays.ToString(CultureInfo.InvariantCulture);
        MaxSizeBox.Text = options.MaxSizeMb.ToString(CultureInfo.InvariantCulture);
        MinZoomBox.Text = options.MinZoom.ToString(CultureInfo.InvariantCulture);
        MaxZoomBox.Text = options.MaxZoom.ToString(CultureInfo.InvariantCulture);
        ParallelBox.Text = options.MaxParallelDownloads.ToString(CultureInfo.InvariantCulture);
        RevalidateBox.IsChecked = options.RevalidateExpired;
        PathText.Text = "Папка кеша: " + cache.Root;

        Opened += async (_, _) => await UpdateStatsAsync();
    }

    private async Task UpdateStatsAsync()
    {
        CacheStats stats = await _cache.ComputeStatsAsync();
        StatsText.Text = $"Сейчас в кеше: {stats.Tiles} тайлов, {stats.HumanSize}.";
    }

    private async void Refresh_Click(object? sender, RoutedEventArgs e)
    {
        await UpdateStatsAsync();
    }

    private async void Clear_Click(object? sender, RoutedEventArgs e)
    {
        bool confirmed = await MessageDialog.ShowConfirmAsync(this, "Очистка кеша",
            "Удалить все скачанные тайлы? Карта продолжит работать, но тайлы будут загружены заново.");

        if (!confirmed)
        {
            return;
        }

        ClearButton.IsEnabled = false;
        try
        {
            await _cache.ClearAsync();
            await UpdateStatsAsync();
            StatsText.Text += "  Кеш очищен.";
        }
        finally
        {
            ClearButton.IsEnabled = true;
        }
    }

    private async void Ok_Click(object? sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TtlBox.Text?.Trim(), out int ttl) || ttl < 0 || ttl > 3650)
        {
            await ShowErrorAsync("Срок жизни должен быть целым числом от 0 до 3650 дней.");
            return;
        }

        if (!long.TryParse(MaxSizeBox.Text?.Trim(), out long maxSize) || maxSize < 0 || maxSize > 1_000_000)
        {
            await ShowErrorAsync("Максимальный размер должен быть целым числом от 0 до 1 000 000 МБ.");
            return;
        }

        if (!int.TryParse(MinZoomBox.Text?.Trim(), out int minZoom) || minZoom < 0 || minZoom > 24)
        {
            await ShowErrorAsync("Минимальный зум должен быть от 0 до 24.");
            return;
        }

        if (!int.TryParse(MaxZoomBox.Text?.Trim(), out int maxZoom) || maxZoom < 0 || maxZoom > 24)
        {
            await ShowErrorAsync("Максимальный зум должен быть от 0 до 24.");
            return;
        }

        if (minZoom > maxZoom)
        {
            await ShowErrorAsync("Минимальный зум не может быть больше максимального.");
            return;
        }

        if (!int.TryParse(ParallelBox.Text?.Trim(), out int parallel) || parallel < 1 || parallel > 16)
        {
            await ShowErrorAsync("Число параллельных загрузок должно быть от 1 до 16.");
            return;
        }

        CacheOptions options = _cache.Options;
        options.Enabled = EnabledBox.IsChecked == true;
        options.TtlDays = ttl;
        options.MaxSizeMb = maxSize;
        options.MinZoom = minZoom;
        options.MaxZoom = maxZoom;
        options.MaxParallelDownloads = parallel;
        options.RevalidateExpired = RevalidateBox.IsChecked == true;

        _ = _cache.EnforceLimitAsync();
        Close(true);
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);

    private Task ShowErrorAsync(string message) =>
        MessageDialog.ShowInfoAsync(this, "Проверьте настройки", message);
}
