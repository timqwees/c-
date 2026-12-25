using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TileMapAvalonia.Map;

public sealed class CacheOptions
{
    /// <summary>Кешировать ли тайлы на диск.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Срок жизни тайла в днях. 0 — проверять актуальность при каждом обращении.</summary>
    public int TtlDays { get; set; } = 14;

    /// <summary>Максимальный размер кеша в мегабайтах (0 — без ограничения).</summary>
    public long MaxSizeMb { get; set; } = 512;

    /// <summary>Минимальный зум, который попадает в кеш.</summary>
    public int MinZoom { get; set; } = 0;

    /// <summary>Максимальный зум, который попадает в кеш.</summary>
    public int MaxZoom { get; set; } = 19;

    /// <summary>Перепроверять устаревшие тайлы через ETag/Last-Modified.</summary>
    public bool RevalidateExpired { get; set; } = true;

    /// <summary>Сколько тайлов качать одновременно при предзагрузке.</summary>
    public int MaxParallelDownloads { get; set; } = 6;
}

public sealed class CacheStats
{
    public long Tiles { get; init; }
    public long Bytes { get; init; }

    public string HumanSize => FormatSize(Bytes);

    public static string FormatSize(long bytes)
    {
        string[] units = { "Б", "КБ", "МБ", "ГБ" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:0.#} {1}", value, units[unit]);
    }
}

internal sealed class TileMeta
{
    public DateTime FetchedUtc { get; set; }
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    public long Size { get; set; }
}

/// <summary>
/// Файловый кеш тайлов:
/// %LocalAppData%\TileMapCSharp\cache\{provider}\{z}\{x}\{y}.img (+ .meta с ETag и датой).
/// </summary>
public sealed class TileCache
{
    private static readonly JsonSerializerOptions MetaJson = new() { WriteIndented = false };

    private readonly SemaphoreSlim _ioGate = new(4);
    private readonly SemaphoreSlim _evictGate = new(1, 1);
    private int _writes;
    private DateTime _lastEnforce;

    public TileCache(string root, CacheOptions options)
    {
        Root = root;
        Options = options;
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public CacheOptions Options { get; }

    public long Hits;
    public long Misses;
    public long Downloads;
    public long Errors;
    public long RevalidateFailures;
    public long BytesStored;

    public string PathFor(string providerId, int z, int x, int y) =>
        Path.Combine(Root, providerId, z.ToString(), x.ToString(), y + ".img");

    public bool IsCached(string providerId, int z, int x, int y) =>
        File.Exists(PathFor(providerId, z, x, y));

    /// <summary>
    /// Возвращает байты тайла: из кеша либо из сети. При ошибке сети отдаёт устаревшую копию (offline-режим).
    /// </summary>
    public async Task<byte[]?> GetAsync(
        TileProvider provider, int z, int x, int y,
        HttpClient http, bool forceRefresh, CancellationToken cancellationToken)
    {
        bool store = Options.Enabled && z >= Options.MinZoom && z <= Options.MaxZoom;

        if (!store)
        {
            var direct = await DownloadAsync(provider, z, x, y, http, null, null, cancellationToken).ConfigureAwait(false);
            return direct.Bytes;
        }

        string path = PathFor(provider.Id, z, x, y);
        byte[]? cached = null;
        TileMeta? meta = null;

        if (File.Exists(path))
        {
            try
            {
                cached = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                meta = await ReadMetaAsync(path, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                cached = null;
                meta = null;
            }
        }

        bool fresh = cached is { Length: > 0 }
                     && meta != null
                     && DateTime.UtcNow - meta.FetchedUtc < TimeSpan.FromDays(Math.Max(0, Options.TtlDays));

        if (cached is { Length: > 0 } && fresh && !forceRefresh)
        {
            Interlocked.Increment(ref Hits);
            return cached;
        }

        Interlocked.Increment(ref Misses);

        bool conditional = cached is { Length: > 0 } && meta != null && Options.RevalidateExpired;
        try
        {
            var result = await DownloadAsync(
                provider, z, x, y, http,
                conditional ? meta!.ETag : null,
                conditional ? meta!.LastModified : null,
                cancellationToken).ConfigureAwait(false);

            if (result.Bytes != null)
            {
                await SaveAsync(path, result.Bytes, result.ETag, result.LastModified, cancellationToken).ConfigureAwait(false);
                return result.Bytes;
            }

            // 304 Not Modified — кеш актуален, просто продлеваем срок жизни.
            if (cached is { Length: > 0 })
            {
                Interlocked.Increment(ref Hits);
                meta ??= new TileMeta { Size = cached.Length };
                meta.FetchedUtc = DateTime.UtcNow;
                meta.ETag = result.ETag ?? meta.ETag;
                meta.LastModified = result.LastModified ?? meta.LastModified;
                await WriteMetaAsync(path, meta, cancellationToken).ConfigureAwait(false);
                return cached;
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            Interlocked.Increment(ref Errors);
            if (cached is { Length: > 0 })
            {
                // Сеть недоступна — работаем с локальной копией.
                Interlocked.Increment(ref RevalidateFailures);
                return cached;
            }

            throw;
        }
    }

    private async Task<(byte[]? Bytes, string? ETag, string? LastModified)> DownloadAsync(
        TileProvider provider, int z, int x, int y, HttpClient http,
        string? etag, string? lastModified, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, provider.BuildUrl(z, x, y));
        foreach (var header in provider.Headers)
        {
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        if (!string.IsNullOrEmpty(etag))
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        }

        if (!string.IsNullOrEmpty(lastModified))
        {
            request.Headers.TryAddWithoutValidation("If-Modified-Since", lastModified);
        }

        using var response = await http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        string? newEtag = response.Headers.ETag?.ToString();
        string? newLastModified = response.Content.Headers.LastModified?.ToString("R");

        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            return (null, newEtag ?? etag, newLastModified ?? lastModified);
        }

        response.EnsureSuccessStatusCode();

        byte[] bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (bytes.Length == 0)
        {
            throw new HttpRequestException("Сервер вернул пустой тайл.");
        }

        Interlocked.Increment(ref Downloads);
        return (bytes, newEtag, newLastModified);
    }

    private async Task SaveAsync(
        string path, byte[] bytes, string? etag, string? lastModified, CancellationToken cancellationToken)
    {
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            string temp = path + ".tmp";
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(temp, path, true);

            var meta = new TileMeta
            {
                FetchedUtc = DateTime.UtcNow,
                ETag = etag,
                LastModified = lastModified,
                Size = bytes.Length
            };
            await File.WriteAllTextAsync(path + ".meta", JsonSerializer.Serialize(meta, MetaJson), cancellationToken)
                .ConfigureAwait(false);

            Interlocked.Add(ref BytesStored, bytes.Length);
        }
        finally
        {
            _ioGate.Release();
        }

        if (Interlocked.Increment(ref _writes) % 150 == 0 &&
            DateTime.UtcNow - _lastEnforce > TimeSpan.FromMinutes(2))
        {
            // Полный обход всех файлов кеша дорогой — не чаще раза в 2 минуты.
            _lastEnforce = DateTime.UtcNow;
            _ = Task.Run(EnforceLimitAsync);
        }
    }

    private static async Task<TileMeta?> ReadMetaAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            string metaPath = path + ".meta";
            if (!File.Exists(metaPath))
            {
                return null;
            }

            string json = await File.ReadAllTextAsync(metaPath, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<TileMeta>(json);
        }
        catch
        {
            return null;
        }
    }

    private static async Task WriteMetaAsync(string path, TileMeta meta, CancellationToken cancellationToken)
    {
        try
        {
            await File.WriteAllTextAsync(path + ".meta", JsonSerializer.Serialize(meta, MetaJson), cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // метаданные не критичны
        }
    }

    /// <summary>Удаляет самые старые тайлы, пока кеш не влезет в лимит.</summary>
    public async Task EnforceLimitAsync()
    {
        long limit = Options.MaxSizeMb * 1024L * 1024L;
        if (limit <= 0)
        {
            return;
        }

        await _evictGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var files = new List<FileInfo>();
            try
            {
                foreach (string file in Directory.EnumerateFiles(Root, "*.img", SearchOption.AllDirectories))
                {
                    try
                    {
                        files.Add(new FileInfo(file));
                    }
                    catch
                    {
                        // файл исчез между перечислением и чтением
                    }
                }
            }
            catch
            {
                return;
            }

            long total = files.Sum(f => f.Length);
            if (total <= limit)
            {
                return;
            }

            foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc))
            {
                try
                {
                    long length = file.Length;
                    file.Delete();
                    string meta = file.FullName + ".meta";
                    if (File.Exists(meta))
                    {
                        File.Delete(meta);
                    }

                    total -= length;
                }
                catch
                {
                    // пропускаем занятый файл
                }

                if (total <= limit)
                {
                    break;
                }
            }
        }
        finally
        {
            _evictGate.Release();
        }
    }

    public Task<CacheStats> ComputeStatsAsync() => Task.Run(() =>
    {
        long tiles = 0;
        long bytes = 0;
        try
        {
            foreach (string file in Directory.EnumerateFiles(Root, "*.img", SearchOption.AllDirectories))
            {
                try
                {
                    bytes += new FileInfo(file).Length;
                    tiles++;
                }
                catch
                {
                    // ignore
                }
            }
        }
        catch
        {
            // кеша ещё нет
        }

        return new CacheStats { Tiles = tiles, Bytes = bytes };
    });

    public Task ClearAsync() => Task.Run(() =>
    {
        try
        {
            if (!Directory.Exists(Root))
            {
                Directory.CreateDirectory(Root);
                return;
            }

            foreach (string dir in Directory.EnumerateDirectories(Root))
            {
                try
                {
                    Directory.Delete(dir, true);
                }
                catch
                {
                    // ignore
                }
            }

            foreach (string file in Directory.EnumerateFiles(Root))
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                    // ignore
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    });

    public string GetStatsLine() =>
        $"кеш: попаданий {Interlocked.Read(ref Hits)}, загрузок {Interlocked.Read(ref Downloads)}, " +
        $"ошибок {Interlocked.Read(ref Errors)}, записано {CacheStats.FormatSize(Interlocked.Read(ref BytesStored))}";
}
