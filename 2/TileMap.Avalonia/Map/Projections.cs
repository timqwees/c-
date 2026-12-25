using System;
using Avalonia;

namespace TileMapAvalonia.Map;

/// <summary>
/// Проекция координат на плоскость тайловой сетки.
/// OSM/2GIS/Carto/Esri используют Web Mercator (EPSG:3857),
/// Яндекс — эллиптический Меркатор (EPSG:3395), поэтому сетка тайлов у него другая.
/// </summary>
public interface IProjection
{
    string Id { get; }

    double MaxLatitude { get; }

    /// <summary>Широта/долгота -> пиксель мировой карты на заданном зуме.</summary>
    Point Project(double latitude, double longitude, int zoom, int tileSize = 256);

    /// <summary>Пиксель мировой карты -> широта/долгота.</summary>
    (double Latitude, double Longitude) Unproject(Point pixel, int zoom, int tileSize = 256);
}

/// <summary>Сферический Меркатор (Google/OSM/2GIS/Bing).</summary>
public sealed class WebMercatorProjection : IProjection
{
    public static readonly WebMercatorProjection Instance = new();

    private WebMercatorProjection() { }

    public string Id => "web-mercator";

    public double MaxLatitude => 85.05112878;

    public Point Project(double latitude, double longitude, int zoom, int tileSize = 256)
    {
        double world = (double)tileSize * (1L << zoom);
        double lat = Math.Clamp(latitude, -MaxLatitude, MaxLatitude);
        double latRad = lat * Math.PI / 180.0;

        double x = (longitude + 180.0) / 360.0 * world;
        double y = (1.0 - Math.Asinh(Math.Tan(latRad)) / Math.PI) / 2.0 * world;
        return new Point(x, y);
    }

    public (double Latitude, double Longitude) Unproject(Point pixel, int zoom, int tileSize = 256)
    {
        double world = (double)tileSize * (1L << zoom);
        double lon = pixel.X / world * 360.0 - 180.0;
        double n = Math.PI - 2.0 * Math.PI * pixel.Y / world;
        double lat = Math.Atan(Math.Sinh(n)) * 180.0 / Math.PI;
        return (lat, lon);
    }
}

/// <summary>
/// Эллиптический Меркатор Яндекса. Отличие от Web Mercator — учёт сжатия Земли (эксцентриситет),
/// из-за чего тайлы OSM и Яндекса на одном зуме не совпадают по Y.
/// </summary>
public sealed class YandexProjection : IProjection
{
    public static readonly YandexProjection Instance = new();

    private const double Eccentricity = 0.0818191908426;

    private YandexProjection() { }

    public string Id => "yandex-mercator";

    public double MaxLatitude => 85.05112878;

    public Point Project(double latitude, double longitude, int zoom, int tileSize = 256)
    {
        double world = (double)tileSize * (1L << zoom);
        double lat = Math.Clamp(latitude, -MaxLatitude, MaxLatitude);
        double phi = lat * Math.PI / 180.0;
        double sin = Math.Sin(phi);

        double mercator = Math.Log(
            Math.Tan(Math.PI / 4.0 + phi / 2.0) *
            Math.Pow((1.0 - Eccentricity * sin) / (1.0 + Eccentricity * sin), Eccentricity / 2.0));

        double x = (longitude + 180.0) / 360.0 * world;
        double y = (0.5 - mercator / (2.0 * Math.PI)) * world;
        return new Point(x, y);
    }

    public (double Latitude, double Longitude) Unproject(Point pixel, int zoom, int tileSize = 256)
    {
        double world = (double)tileSize * (1L << zoom);
        double lon = pixel.X / world * 360.0 - 180.0;

        double n = Math.PI * (1.0 - 2.0 * pixel.Y / world);
        double phi = Math.Atan(Math.Sinh(n));

        // Итеративно уточняем широту для эллипсоида.
        for (int i = 0; i < 6; i++)
        {
            double es = Eccentricity * Math.Sin(phi);
            double value = Math.Tanh(n + Eccentricity / 2.0 * Math.Log((1.0 + es) / (1.0 - es)));
            phi = Math.Asin(Math.Clamp(value, -1.0, 1.0));
        }

        return (phi * 180.0 / Math.PI, lon);
    }
}

/// <summary>Вспомогательные расчёты по тайловой сетке.</summary>
public static class TileMath
{
    public static int TileCount(int zoom) => 1 << zoom;

    /// <summary>Диапазон индексов тайлов, покрывающих прямоугольник.</summary>
    public static (int MinX, int MinY, int MaxX, int MaxY) RangeForBounds(
        IProjection projection, int zoom,
        double minLat, double minLon, double maxLat, double maxLon,
        int tileSize = 256)
    {
        double south = Math.Min(minLat, maxLat);
        double north = Math.Max(minLat, maxLat);
        double west = Math.Min(minLon, maxLon);
        double east = Math.Max(minLon, maxLon);

        Point topLeft = projection.Project(north, west, zoom, tileSize);
        Point bottomRight = projection.Project(south, east, zoom, tileSize);

        int count = TileCount(zoom);
        int minX = (int)Math.Floor(Math.Min(topLeft.X, bottomRight.X) / tileSize);
        int maxX = (int)Math.Floor(Math.Max(topLeft.X, bottomRight.X) / tileSize);
        int minY = (int)Math.Floor(Math.Min(topLeft.Y, bottomRight.Y) / tileSize);
        int maxY = (int)Math.Floor(Math.Max(topLeft.Y, bottomRight.Y) / tileSize);

        minX = Math.Clamp(minX, 0, count - 1);
        maxX = Math.Clamp(maxX, 0, count - 1);
        minY = Math.Clamp(minY, 0, count - 1);
        maxY = Math.Clamp(maxY, 0, count - 1);

        return (minX, minY, maxX, maxY);
    }
}
