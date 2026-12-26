using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace TileMapAvalonia.Map;

public readonly record struct LatLon(double Lat, double Lon);

public sealed class MapPoint
{
    public double Lat { get; set; }
    public double Lon { get; set; }
    public string Name { get; set; } = string.Empty;
}

public sealed class MapLine
{
    public string Name { get; set; } = string.Empty;
    public List<LatLon> Points { get; set; } = new();
}

public sealed class MapArea
{
    public string Name { get; set; } = string.Empty;
    public List<LatLon> Points { get; set; } = new();
}

public sealed class GeoPhoto
{
    public double Lat { get; set; }
    public double Lon { get; set; }
    public string Path { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    /// <summary>Превью для всплывающей подсказки/маркера (загружается лениво).</summary>
    [JsonIgnore]
    public bool ThumbnailTried { get; set; }
}

public sealed class MapDocument
{
    public string Format { get; set; } = "tilemap/1";

    public List<MapPoint> Points { get; set; } = new();

    public List<MapLine> Lines { get; set; } = new();

    public List<MapArea> Areas { get; set; } = new();

    public List<GeoPhoto> Photos { get; set; } = new();

    public MapViewDto? View { get; set; }

    public int PointCount => Points.Count;

    public int PhotoCount => Photos.Count;
}

public sealed class MapViewDto
{
    public double Lat { get; set; }
    public double Lon { get; set; }
    public int Zoom { get; set; }
    public string ProviderId { get; set; } = "osm";
}

/// <summary>Настройки приложения, сохраняются в %LocalAppData%\TileMapCSharp\settings.json.</summary>
public sealed class AppSettings
{
    public string LastProviderId { get; set; } = "osm";
    public double CenterLat { get; set; } = 55.752826;
    public double CenterLon { get; set; } = 37.622337;
    public int Zoom { get; set; } = 12;
    public CacheOptions Cache { get; set; } = new();

    public static AppSettings Load(string path)
    {
        try
        {
            if (System.IO.File.Exists(path))
            {
                var loaded = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(System.IO.File.ReadAllText(path));
                if (loaded != null)
                {
                    loaded.Cache ??= new CacheOptions();
                    return loaded;
                }
            }
        }
        catch
        {
            // повреждённый файл настроек — просто начинаем с значений по умолчанию
        }

        return new AppSettings();
    }

    public void Save(string path)
    {
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            var json = System.Text.Json.JsonSerializer.Serialize(this, new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true
            });
            System.IO.File.WriteAllText(path, json);
        }
        catch
        {
            // не критично для работы карты
        }
    }
}

public static class AppPaths
{
    public static string DataDir { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TileMapCSharp");

    public static string CacheDir { get; } = System.IO.Path.Combine(DataDir, "cache");

    public static string SettingsFile { get; } = System.IO.Path.Combine(DataDir, "settings.json");
    public static string AutoDocumentFile { get; } = System.IO.Path.Combine(DataDir, "autosave-map.json");
}

public static class DocumentJson
{
    private static readonly System.Text.Json.JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string Serialize(MapDocument document) =>
        System.Text.Json.JsonSerializer.Serialize(document, Options);

    public static MapDocument Deserialize(string json) =>
        System.Text.Json.JsonSerializer.Deserialize<MapDocument>(json, Options)
        ?? throw new InvalidOperationException("Не удалось прочитать файл карты.");
}
