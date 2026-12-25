using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using TileMapAvalonia.Map;

namespace TileMapAvalonia.Dialogs;

public partial class PreloadWindow : Window
{
    private readonly TileCache _cache;
    private readonly HttpClient _http;
    private readonly TileProvider _provider;

    private CancellationTokenSource? _cts;
    private bool _running;
    private bool _initialized;
    private bool _forceClose;

    public PreloadWindow(
        TileCache cache,
        HttpClient http,
        TileProvider provider,
        (double MinLat, double MinLon, double MaxLat, double MaxLon) bounds)
    {
        InitializeComponent();

        _cache = cache;
        _http = http;
        _provider = provider;

        ProviderText.Text = $"{provider.Name} · {provider.Attribution} · зум {provider.MinZoom}–{provider.MaxZoom}";
        MinLatBox.Text = bounds.MinLat.ToString("0.000000", CultureInfo.InvariantCulture);
        MinLonBox.Text = bounds.MinLon.ToString("0.000000", CultureInfo.InvariantCulture);
        MaxLatBox.Text = bounds.MaxLat.ToString("0.000000", CultureInfo.InvariantCulture);
        MaxLonBox.Text = bounds.MaxLon.ToString("0.000000", CultureInfo.InvariantCulture);
        FromZoomBox.Text = Math.Max(provider.MinZoom, 10).ToString(CultureInfo.InvariantCulture);
        ToZoomBox.Text = provider.MaxZoom.ToString(CultureInfo.InvariantCulture);
        ParallelBox.Text = Math.Max(1, Math.Min(16, cache.Options.MaxParallelDownloads))
            .ToString(CultureInfo.InvariantCulture);

        _initialized = true;

        if (!_cache.Options.Enabled)
        {
            StatusText.Text = "Кеш выключен — предзагрузка недоступна.";
            StartButton.IsEnabled = false;
        }

        UpdateEstimate();
    }

    private void Inputs_Changed(object? sender, TextChangedEventArgs e)
    {
        if (_initialized)
        {
            UpdateEstimate();
        }
    }

    private bool TryReadInputs(
        out (double MinLat, double MinLon, double MaxLat, double MaxLon) bounds,
        out int fromZoom,
        out int toZoom,
        out int parallel,
        bool showError)
    {
        bounds = default;
        fromZoom = 0;
        toZoom = 0;
        parallel = 6;

        bool ok = TryParseDouble(MinLatBox.Text, out double minLat);
        ok &= TryParseDouble(MinLonBox.Text, out double minLon);
        ok &= TryParseDouble(MaxLatBox.Text, out double maxLat);
        ok &= TryParseDouble(MaxLonBox.Text, out double maxLon);
        ok &= int.TryParse(FromZoomBox.Text?.Trim(), out fromZoom);
        ok &= int.TryParse(ToZoomBox.Text?.Trim(), out toZoom);
        ok &= int.TryParse(ParallelBox.Text?.Trim(), out parallel);

        if (!ok)
        {
            if (showError)
            {
                _ = MessageDialog.ShowInfoAsync(this, "Предзагрузка",
                    "Проверьте числа: широта/долгота — через точку или запятую, зумы — целые.");
            }

            return false;
        }

        if (minLat is < -85 or > 85 || maxLat is < -85 or > 85 ||
            minLon is < -180 or > 180 || maxLon is < -180 or > 180)
        {
            if (showError)
            {
                _ = MessageDialog.ShowInfoAsync(this, "Предзагрузка",
                    "Широта должна быть в диапазоне −85…85, долгота −180…180.");
            }

            return false;
        }

        if (minLat > maxLat || minLon > maxLon)
        {
            if (showError)
            {
                _ = MessageDialog.ShowInfoAsync(this, "Предзагрузка",
                    "Юго-западная точка должна быть меньше северо-восточной по обеим координатам.");
            }

            return false;
        }

        if (fromZoom < _provider.MinZoom || toZoom > _provider.MaxZoom || fromZoom > toZoom)
        {
            if (showError)
            {
                _ = MessageDialog.ShowInfoAsync(this, "Предзагрузка",
                    $"Для этого слоя доступны зумы {_provider.MinZoom}…{_provider.MaxZoom}, причём «зум с» не больше «зум по».");
            }

            return false;
        }

        if (parallel is < 1 or > 16)
        {
            if (showError)
            {
                _ = MessageDialog.ShowInfoAsync(this, "Предзагрузка", "Число параллельных загрузок: от 1 до 16.");
            }

            return false;
        }

        bounds = (minLat, minLon, maxLat, maxLon);
        return true;
    }

    private static bool TryParseDouble(string? text, out double value)
    {
        string normalized = (text ?? string.Empty).Trim().Replace(',', '.');
        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private long CountTiles(
        (double MinLat, double MinLon, double MaxLat, double MaxLon) bounds, int fromZoom, int toZoom)
    {
        long total = 0;
        for (int zoom = fromZoom; zoom <= toZoom; zoom++)
        {
            var range = TileMath.RangeForBounds(
                _provider.Projection, zoom,
                bounds.MinLat, bounds.MinLon, bounds.MaxLat, bounds.MaxLon,
                _provider.TileSize);

            long width = range.MaxX - range.MinX + 1;
            long height = range.MaxY - range.MinY + 1;
            total += width * height;
        }

        return total;
    }

    private IEnumerable<(int Z, int X, int Y)> EnumerateTiles(
        (double MinLat, double MinLon, double MaxLat, double MaxLon) bounds, int fromZoom, int toZoom)
    {
        for (int zoom = fromZoom; zoom <= toZoom; zoom++)
        {
            var range = TileMath.RangeForBounds(
                _provider.Projection, zoom,
                bounds.MinLat, bounds.MinLon, bounds.MaxLat, bounds.MaxLon,
                _provider.TileSize);

            for (int x = range.MinX; x <= range.MaxX; x++)
            {
                for (int y = range.MinY; y <= range.MaxY; y++)
                {
                    yield return (zoom, x, y);
                }
            }
        }
    }

    private void UpdateEstimate()
    {
        if (!TryReadInputs(out var bounds, out int fromZoom, out int toZoom, out _, showError: false))
        {
            InfoText.Text = "Проверьте параметры области и зумов.";
            return;
        }

        long total = CountTiles(bounds, fromZoom, toZoom);
        InfoText.Text = total > 0
            ? $"Будет тайлов: {total:N0}. Уже закешированные тайлы повторно не скачиваются (если не истёк TTL)."
            : "Область пустая — тайлов не будет.";
    }

    private async void Start_Click(object? sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        if (!_cache.Options.Enabled)
        {
            await MessageDialog.ShowInfoAsync(this, "Предзагрузка", "Кеш выключен. Включите его в настройках кеша.");
            return;
        }

        if (!TryReadInputs(out var bounds, out int fromZoom, out int toZoom, out int parallel, showError: true))
        {
            return;
        }

        long total = CountTiles(bounds, fromZoom, toZoom);
        if (total <= 0)
        {
            return;
        }

        if (total > 150_000)
        {
            bool proceed = await MessageDialog.ShowConfirmAsync(this, "Большая загрузка",
                $"Вы собираетесь скачать {total:N0} тайлов. Это может занять много времени и места на диске.\n\nПродолжить?");
            if (!proceed)
            {
                return;
            }
        }

        _cts = new CancellationTokenSource();
        _running = true;
        StartButton.IsEnabled = false;
        CancelButton.IsEnabled = true;
        Progress.Minimum = 0;
        Progress.Maximum = total;
        Progress.Value = 0;

        int done = 0;
        int errors = 0;
        var progress = new Progress<long>(value =>
        {
            Progress.Value = value;
            StatusText.Text = $"Загружено {value:N0} из {total:N0}…";
        });

        try
        {
            await Parallel.ForEachAsync(
                EnumerateTiles(bounds, fromZoom, toZoom),
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = parallel,
                    CancellationToken = _cts.Token
                },
                async (tile, token) =>
                {
                    try
                    {
                        await _cache.GetAsync(_provider, tile.Z, tile.X, tile.Y, _http, false, token);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        Interlocked.Increment(ref errors);
                    }

                    long current = Interlocked.Increment(ref done);
                    if (current % 25 == 0 || current == total)
                    {
                        ((IProgress<long>)progress).Report(current);
                    }
                });

            Progress.Value = total;
            StatusText.Text = $"Готово. Обработано тайлов: {done:N0}, ошибок: {errors:N0}.";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = $"Остановлено. Успели обработать {done:N0} из {total:N0}.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Ошибка загрузки: " + ex.Message;
        }
        finally
        {
            _running = false;
            _cts.Dispose();
            _cts = null;
            StartButton.IsEnabled = true;
            CancelButton.IsEnabled = false;
        }
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        CancelButton.IsEnabled = false;
        StatusText.Text = "Останавливаю…";
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (_running && !_forceClose)
        {
            e.Cancel = true;
            _ = ConfirmStopAndCloseAsync();
            return;
        }

        base.OnClosing(e);
    }

    private async Task ConfirmStopAndCloseAsync()
    {
        bool stop = await MessageDialog.ShowConfirmAsync(this, "Предзагрузка",
            "Загрузка ещё идёт. Прервать и закрыть окно?");

        if (!stop)
        {
            return;
        }

        _forceClose = true;
        _cts?.Cancel();
        Close();
    }
}
