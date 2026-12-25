using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace TileMapAvalonia.Map;

/// <summary>Ограниченный кеш радара. Тайлы z7 масштабируются для крупных масштабов.</summary>
public sealed class WeatherTileLayer : IDisposable
{
    private readonly HttpClient _http;
    private readonly Action _redraw;
    private readonly SemaphoreSlim _gate = new(4);
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<(int, int, int), Bitmap> _tiles = new();
    private readonly HashSet<(int, int, int)> _pending = new();
    private readonly Dictionary<(int, int, int), DateTime> _retry = new();
    private string _host = "";
    private string _path = "";
    private int _generation;
    private bool _disposed;

    public WeatherTileLayer(HttpClient http, Action redraw)
    {
        _http = http;
        _redraw = redraw;
    }

    public void SetFrame(LiveLayers.WeatherRadar frame)
    {
        if (frame.Path == _path && frame.Host == _host) return;
        // Не позволяем ответу API направить запросы на произвольный узел.
        if (!Uri.TryCreate(frame.Host, UriKind.Absolute, out Uri? host) ||
            host.Scheme != "https" || host.Host != "tilecache.rainviewer.com" ||
            !frame.Path.StartsWith("/v2/radar/", StringComparison.Ordinal))
            throw new InvalidDataException("Неожиданный адрес погодного радара.");
        _generation++;
        _host = frame.Host.TrimEnd('/');
        _path = frame.Path;
        ClearTiles();
    }

    public Bitmap? TryGet(int zoom, int x, int y)
    {
        if (_disposed || _path.Length == 0) return null;
        var key = (zoom, x, y);
        if (_tiles.TryGetValue(key, out Bitmap? image)) return image;
        if (_pending.Count >= 48 || _pending.Contains(key) ||
            (_retry.TryGetValue(key, out DateTime retry) && retry > DateTime.UtcNow))
            return null;
        _pending.Add(key);
        _ = LoadAsync(zoom, x, y, _generation, _host + _path);
        return null;
    }

    private async Task LoadAsync(int zoom, int x, int y, int generation, string prefix)
    {
        var key = (zoom, x, y);
        Bitmap? image = null;
        try
        {
            await _gate.WaitAsync(_stop.Token);
            try
            {
                int sourceZoom = Math.Min(zoom, 7);
                int factor = 1 << (zoom - sourceZoom);
                string url = $"{prefix}/256/{sourceZoom}/{x / factor}/{y / factor}/2/1_1.png";
                byte[] bytes = await _http.GetByteArrayAsync(url, _stop.Token);
                using var stream = new MemoryStream(bytes);
                image = new Bitmap(stream);
                if (factor > 1)
                {
                    using Bitmap source = image;
                    var expanded = new RenderTargetBitmap(new PixelSize(256, 256), new Vector(96, 96));
                    using (DrawingContext context = expanded.CreateDrawingContext())
                    {
                        double size = source.Size.Width / factor;
                        var crop = new Rect((x % factor) * size, (y % factor) * size, size, size);
                        context.DrawImage(source, crop, new Rect(0, 0, 256, 256));
                    }
                    image = expanded;
                }
            }
            finally { _gate.Release(); }
            if (_disposed || generation != _generation) return;
            if (_tiles.Count >= 192)
            {
                foreach (var first in _tiles)
                {
                    first.Value.Dispose();
                    _tiles.Remove(first.Key);
                    break;
                }
            }
            _tiles[key] = image;
            image = null;
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!_disposed && generation == _generation)
                _retry[key] = DateTime.UtcNow.AddSeconds(30);
        }
        finally
        {
            image?.Dispose();
            _pending.Remove(key);
            if (!_disposed) Dispatcher.UIThread.Post(_redraw);
        }
    }

    private void ClearTiles()
    {
        foreach (Bitmap tile in _tiles.Values) tile.Dispose();
        _tiles.Clear();
        _retry.Clear();
    }

    public void Dispose()
    {
        _disposed = true;
        _stop.Cancel();
        ClearTiles();
    }
}
