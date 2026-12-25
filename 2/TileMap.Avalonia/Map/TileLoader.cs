using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace TileMapAvalonia.Map;

public readonly record struct TileKey(string ProviderId, int Z, int X, int Y);

/// <summary>
/// Загружает тайлы: память (LRU) -> дисковый кеш -> сеть.
/// Одинаковые запросы схлопываются, ошибки временно не повторяются.
/// </summary>
public sealed class TileLoader : IDisposable
{
    // Один тайл 256×256 занимает в памяти ~256 КБ, поэтому 256 штук ≈ 64 МБ.
    private const int MemoryCapacity = 256;
    private static readonly TimeSpan ErrorBackoff = TimeSpan.FromSeconds(20);

    private readonly TileCache _cache;
    private readonly HttpClient _http;

    private readonly ConcurrentDictionary<TileKey, Task<Bitmap?>> _jobs = new();
    private readonly ConcurrentDictionary<TileKey, DateTime> _failed = new();
    private readonly ConcurrentDictionary<TileKey, byte> _refresh = new();

    private readonly Dictionary<TileKey, Bitmap> _memory = new();
    private readonly LinkedList<TileKey> _lru = new();
    private readonly object _memoryLock = new();

    private readonly SemaphoreSlim _networkGate;

    public TileLoader(TileCache cache, HttpClient http, int maxParallelDownloads = 6)
    {
        _cache = cache;
        _http = http;
        _networkGate = new SemaphoreSlim(Math.Clamp(maxParallelDownloads, 1, 16));
    }

    public event EventHandler? TileLoaded;

    public TileCache Cache => _cache;

    public HttpClient Http => _http;

    public int MemoryCount
    {
        get
        {
            lock (_memoryLock)
            {
                return _memory.Count;
            }
        }
    }

    /// <summary>Вернуть тайл из памяти или запустить загрузку (не блокирует UI).</summary>
    public Bitmap? TryGet(TileProvider provider, int z, int x, int y)
    {
        var key = new TileKey(provider.Id, z, x, y);

        lock (_memoryLock)
        {
            if (_memory.TryGetValue(key, out var bitmap))
            {
                _lru.Remove(key);
                _lru.AddLast(key);
                _jobs.TryRemove(key, out _);
                return bitmap;
            }
        }

        if (_failed.TryGetValue(key, out DateTime failedAt) && DateTime.UtcNow - failedAt < ErrorBackoff)
        {
            return null;
        }

        // Уже качается — второй запрос не нужен.
        if (_jobs.TryGetValue(key, out Task<Bitmap?>? job))
        {
            if (!job.IsCompleted)
            {
                return null;
            }

            _jobs.TryRemove(key, out _);
        }

        bool force = _refresh.TryRemove(key, out _);
        _jobs[key] = LoadAsync(provider, key, z, x, y, force);
        return null;
    }

    private async Task<Bitmap?> LoadAsync(TileProvider provider, TileKey key, int z, int x, int y, bool force)
    {
        try
        {
            byte[]? bytes;
            await _networkGate.WaitAsync().ConfigureAwait(false);
            try
            {
                bytes = await _cache
                    .GetAsync(provider, z, x, y, _http, force, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            finally
            {
                _networkGate.Release();
            }

            if (bytes == null || bytes.Length == 0)
            {
                return null;
            }

            Bitmap bitmap = Decode(bytes);
            lock (_memoryLock)
            {
                AddToMemory(key, bitmap);
            }

            return bitmap;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[tile] {z}/{x}/{y} {provider.Id}: {ex.Message}");
            _failed[key] = DateTime.UtcNow;
            return null;
        }
        finally
        {
            _jobs.TryRemove(key, out _);
            NotifyTileLoaded();
        }
    }

    private void AddToMemory(TileKey key, Bitmap bitmap)
    {
        if (_memory.ContainsKey(key))
        {
            _lru.Remove(key);
        }

        _memory[key] = bitmap;
        _lru.AddLast(key);

        while (_memory.Count > MemoryCapacity && _lru.First != null)
        {
            TileKey oldest = _lru.First.Value;
            _lru.RemoveFirst();
            _memory.Remove(oldest);
        }
    }

    private static Bitmap Decode(byte[] data)
    {
        using var stream = new MemoryStream(data, writable: false);
        return new Bitmap(stream);
    }

    public void MarkForRefresh(IEnumerable<TileKey> keys)
    {
        foreach (TileKey key in keys)
        {
            _refresh[key] = 1;
            lock (_memoryLock)
            {
                if (_memory.Remove(key))
                {
                    _lru.Remove(key);
                }
            }
        }
    }

    public void PurgeMemory()
    {
        lock (_memoryLock)
        {
            _memory.Clear();
            _lru.Clear();
        }
    }

    public void ClearErrors() => _failed.Clear();

    private void NotifyTileLoaded()
    {
        try
        {
            Dispatcher.UIThread.Post(
                () => TileLoaded?.Invoke(this, EventArgs.Empty),
                DispatcherPriority.Background);
        }
        catch
        {
            // приложение закрывается
        }
    }

    public static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            UseCookies = false,
            MaxConnectionsPerServer = 8
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(40)
        };

        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "TileMapCSharp/1.0 (WPF educational tile map)");
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "Accept-Language",
            "ru-RU,ru;q=0.9,en;q=0.8");
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "Accept",
            "image/png,image/jpeg,image/*;q=0.8");

        return client;
    }

    public void Dispose()
    {
        PurgeMemory();
        _failed.Clear();
        _refresh.Clear();
    }
}
