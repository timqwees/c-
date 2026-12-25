using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace TileMapAvalonia.Map;

/// <summary>Описание поставщика растровых тайлов.</summary>
public sealed class TileProvider
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    /// <summary>Шаблон URL: {z}, {x}, {y}, {-y} (TMS), {s} (поддомен).</summary>
    public required string UrlTemplate { get; init; }

    public required string Attribution { get; init; }

    public IProjection Projection { get; init; } = WebMercatorProjection.Instance;

    public int MinZoom { get; init; } = 3;

    public int MaxZoom { get; init; } = 19;

    public int TileSize { get; init; } = 256;

    public string[] Subdomains { get; init; } = Array.Empty<string>();

    public Dictionary<string, string> Headers { get; init; } = new();

    public string BuildUrl(int z, int x, int y)
    {
        string url = UrlTemplate
            .Replace("{z}", z.ToString(CultureInfo.InvariantCulture))
            .Replace("{x}", x.ToString(CultureInfo.InvariantCulture))
            .Replace("{y}", y.ToString(CultureInfo.InvariantCulture))
            .Replace("{-y}", ((1 << z) - 1 - y).ToString(CultureInfo.InvariantCulture));

        if (Subdomains.Length > 0 && url.Contains("{s}", StringComparison.Ordinal))
        {
            string subdomain = Subdomains[(uint)(x + y) % Subdomains.Length];
            url = url.Replace("{s}", subdomain, StringComparison.Ordinal);
        }

        return url;
    }

    public override string ToString() => Name;
}

/// <summary>Встроенный список слоёв. Порядок = порядок в выпадающем списке.</summary>
public static class TileProviders
{
    public static IReadOnlyList<TileProvider> All { get; } = new List<TileProvider>
    {
        new()
        {
            Id = "osm",
            Name = "OpenStreetMap (схема)",
            UrlTemplate = "https://tile.openstreetmap.org/{z}/{x}/{y}.png",
            Attribution = "© OpenStreetMap contributors",
            MaxZoom = 19
        },
        new()
        {
            Id = "osm-hot",
            Name = "OSM Humanitarian",
            UrlTemplate = "https://{s}.tile.openstreetmap.fr/hot/{z}/{x}/{y}.png",
            Attribution = "© OpenStreetMap contributors, HOT",
            Subdomains = new[] { "a", "b", "c" },
            MaxZoom = 19
        },
        new()
        {
            Id = "osm-de",
            Name = "OpenStreetMap Germany",
            UrlTemplate = "https://tile.openstreetmap.de/{z}/{x}/{y}.png",
            Attribution = "© OpenStreetMap contributors",
            MaxZoom = 18
        },
        new()
        {
            Id = "2gis",
            Name = "2GIS (схема)",
            UrlTemplate = "https://tile2.maps.2gis.com/tiles?x={x}&y={y}&z={z}&v=1",
            Attribution = "© 2GIS",
            MaxZoom = 18,
            Headers = new Dictionary<string, string>
            {
                ["Referer"] = "https://2gis.ru/"
            }
        },
        new()
        {
            Id = "yandex-map",
            Name = "Яндекс.Карты (схема)",
            UrlTemplate = "https://core-renderer-tiles.maps.yandex.net/tiles?l=map&v=21.06.20&x={x}&y={y}&z={z}&scale=1&lang=ru_RU",
            Attribution = "© Яндекс",
            Projection = YandexProjection.Instance,
            MaxZoom = 19,
            Headers = new Dictionary<string, string>
            {
                ["Referer"] = "https://yandex.ru/maps/"
            }
        },
        new()
        {
            Id = "yandex-sat",
            Name = "Яндекс.Карты (спутник)",
            UrlTemplate = "https://core-sat.maps.yandex.net/tiles?l=sat&v=3.675.0&x={x}&y={y}&z={z}&scale=1&lang=ru_RU",
            Attribution = "© Яндекс",
            Projection = YandexProjection.Instance,
            MaxZoom = 19,
            Headers = new Dictionary<string, string>
            {
                ["Referer"] = "https://yandex.ru/maps/"
            }
        },
        new()
        {
            Id = "opentopo",
            Name = "OpenTopoMap (рельеф)",
            UrlTemplate = "https://{s}.tile.opentopomap.org/{z}/{x}/{y}.png",
            Attribution = "© OpenStreetMap contributors, SRTM, OpenTopoMap (CC-BY-SA)",
            Subdomains = new[] { "a", "b", "c" },
            MaxZoom = 17
        },
        new()
        {
            Id = "carto-dark",
            Name = "Carto Dark (тёмная)",
            UrlTemplate = "https://{s}.basemaps.cartocdn.com/dark_all/{z}/{x}/{y}.png",
            Attribution = "© OpenStreetMap contributors, © CARTO",
            Subdomains = new[] { "a", "b", "c", "d" },
            MaxZoom = 19
        },
        new()
        {
            Id = "esri-sat",
            Name = "Esri World Imagery (спутник)",
            UrlTemplate = "https://server.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer/tile/{z}/{y}/{x}",
            Attribution = "© Esri, Maxar, Earthstar Geographics",
            MaxZoom = 19,
            Headers = new Dictionary<string, string>
            {
                ["Referer"] = "https://www.arcgis.com/"
            }
        }
    };

    public static TileProvider GetOrDefault(string? id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? All[0];
}
