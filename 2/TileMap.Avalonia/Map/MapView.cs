using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace TileMapAvalonia.Map;

public enum MapTool
{
    Pan,
    Point,
    Line,
    Area
}

public enum SensorMode
{
    Normal,
    NightVision,
    Flir,
    Crt
}

/// <summary>Интерактивная карта: тайлы, панорама, зум, точки, линии и фотографии.</summary>
public sealed class MapView : Control
{
    private static readonly IBrush MapBackground = Brush("#0B1220");
    private static readonly IBrush TileBackground = Brush("#111827");
    private static readonly IBrush LabelBackground = Brush("#D80F172A");
    private static readonly IBrush PointFill = Brush("#3B82F6");
    private static readonly IBrush PhotoFill = Brush("#F97316");
    private static readonly IBrush PendingFill = Brush("#FACC15");

    private static readonly IPen TileBorderPen = new Pen(Brush("#1F2937"), 1);
    private static readonly IPen MarkerOutlinePen = new Pen(Brush("#EEE5E7EB"), 1.5);
    private static readonly IPen LinePen = new Pen(Brush("#22C55E"), 3);
    private static readonly IPen AreaPen = new Pen(Brush("#38BDF8"), 2.5);
    private static readonly IBrush AreaFill = Brush("#2638BDF8");
    private static readonly IPen PendingPen = new Pen(Brush("#FACC15"), 2.5, new DashStyle(new double[] { 5, 3 }, 0));
    private static readonly IPen ScalePen = new Pen(Brush("#CCE5E7EB"), 2);
    private static readonly IPen PhotoHoverPen = new Pen(Brush("#FDBA74"), 3);
    private static readonly IBrush PlaneFill = Brush("#F59E0B");
    private static readonly IPen PlanePen = new Pen(Brush("#111827"), 1);
    private static readonly IPen QuakePen = new Pen(Brush("#F87171"), 1.5);
    private static readonly IBrush QuakeFill = Brush("#33F87171");
    private static readonly IPen MePen = new Pen(Brush("#22D3EE"), 2.5);
    private static readonly IBrush MeFill = Brush("#22D3EE");
    private static readonly IBrush CameraFill = Brush("#A78BFA");
    private static readonly IPen CameraPen = new Pen(Brush("#111827"), 1);
    private static readonly IBrush EventFill = Brush("#FB7185");
    private static readonly IPen EventPen = new Pen(Brush("#FFE4E6"), 1.2);
    private static readonly IBrush FireFill = Brush("#FF6B2C");
    private static readonly IBrush SatelliteFill = Brush("#FDE047");
    private static readonly IPen SatellitePen = new Pen(Brush("#422006"), 1);
    private static readonly IPen TrailPen = new Pen(Brush("#F59E0B"), 1.5, new DashStyle(new double[] { 4, 3 }, 0));
    private static readonly IPen QuakePen2 = new Pen(Brush("#F87171"), 1.5);

    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);
    private static readonly Cursor CrossCursor = new(StandardCursorType.Cross);
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private readonly List<LatLon> _pendingLine = new();
    private readonly List<LatLon> _pendingArea = new();
    private readonly List<(Point Screen, GeoPhoto Photo)> _photoHits = new();
    private readonly List<(Point Screen, MapPoint Point)> _pointHits = new();
    private readonly List<(string Kind, object Item)> _history = new();

    private readonly List<MapPoint> _points = new();
    private readonly List<MapLine> _lines = new();
    private readonly List<MapArea> _areas = new();
    private readonly List<GeoPhoto> _photos = new();
    private readonly List<Aircraft> _aircraft = new();
    private readonly List<Quake> _quakes = new();
    private readonly List<TrafficCamera> _cameras = new();
    private readonly List<WorldEvent> _worldEvents = new();
    private readonly List<WorldEvent> _fires = new();
    private readonly List<Satellite> _satellites = new();
    private readonly List<LiveLayers.Building> _buildings = new();
    private readonly List<Aircraft> _military = new();
    private readonly List<(Point Screen, Aircraft Aircraft)> _militaryHits = new();
    private Func<int, int, int, Bitmap?>? _weatherTileProvider;
    private bool _weatherVisible;
    private readonly Dictionary<string, List<LatLon>> _aircraftTrails = new();
    private readonly List<(Point Screen, Aircraft Aircraft)> _aircraftHits = new();
    private readonly List<(Point Screen, Quake Quake)> _quakeHits = new();
    private LatLon? _myLocation;
    private readonly List<(Point Screen, TrafficCamera Camera)> _cameraHits = new();
    private readonly List<(Point Screen, WorldEvent Event)> _eventHits = new();
    private readonly List<(Point Screen, Satellite Satellite)> _satelliteHits = new();

    private TileLoader? _loader;
    private TileProvider _provider = TileProviders.All[0];
    private double _pitchDegrees;
    private Point _lastPanScreen;
    private double _centerLat = 55.752826;
    private double _centerLon = 37.622337;
    private int _zoom = 12;
    private MapTool _tool = MapTool.Pan;
    private SensorMode _sensorMode = SensorMode.Normal;
    private string? _followAircraftId;

    private bool _panning;
    private Point _panStart;
    private Point _panStartCenterPx;
    private Point _mousePosition;
    private bool _hasMouse;
    private int _hoverPhoto = -1;
    private DateTime _lastWheelZoom;
    private double _offsetX;
    private double _offsetY;

    public MapView()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = ArrowCursor;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
    }

    public event Action<double, double>? CursorMoved;

    public event Action? ViewChanged;

    public event Action? ContentChanged;

    public event Action<string>? StatusMessage;

    public event Action? ToolChanged;

    public event Action<string>? PhotoActivated;

    public event Action<MapPoint>? PointActivated;

    public event Action<Aircraft>? AircraftActivated;

    public event Action<Quake>? QuakeActivated;

    public event Action<TrafficCamera>? CameraActivated;

    public event Action<WorldEvent>? WorldEventActivated;

    public event Action<Satellite>? SatelliteActivated;

    public TileProvider Provider => _provider;

    public int Zoom => _zoom;

    public double CenterLat => _centerLat;

    public double CenterLon => _centerLon;

    public MapTool Tool => _tool;

    public SensorMode SensorMode => _sensorMode;

    public IReadOnlyList<MapPoint> Points => _points;

    public IReadOnlyList<MapLine> Lines => _lines;

    public IReadOnlyList<MapArea> Areas => _areas;

    public IReadOnlyList<GeoPhoto> Photos => _photos;

    /// <summary>Публичные данные для вспомогательного 3D-рендерера; без ключей и путей к файлам.</summary>
    public object CreateGlobeSnapshot() => new
    {
        Lat = _centerLat, Lon = _centerLon, Zoom = _zoom,
        Aircraft = _aircraft, Military = _military,
        Quakes = _quakes, Events = _worldEvents, Fires = _fires,
        Satellites = _satellites,
        Cameras = _cameras.Select(c => new
        {
            c.Name, c.Lat, c.Lon, c.ImageUrl, c.StreamUrl, c.EmbedUrl
        }).ToArray(),
        Buildings = _buildings, Points = _points, Lines = _lines, Areas = _areas,
        Trails = _aircraftTrails.Select(t => new { Icao = t.Key, Points = t.Value }).ToArray()
    };

    public void Attach(TileLoader loader)
    {
        if (_loader != null)
        {
            _loader.TileLoaded -= OnTileLoaded;
        }

        _loader = loader;
        _loader.TileLoaded += OnTileLoaded;
        InvalidateVisual();
    }

    private void OnTileLoaded(object? sender, EventArgs e) => InvalidateVisual();

    public void SetProvider(TileProvider provider)
    {
        _provider = provider;
        _zoom = Math.Clamp(_zoom, provider.MinZoom, provider.MaxZoom);
        _pendingLine.Clear();
        _pendingArea.Clear();
        InvalidateVisual();
        ViewChanged?.Invoke();
        StatusMessage?.Invoke($"Слой: {provider.Name}");
    }

    public void SetView(double latitude, double longitude, int zoom)
    {
        _centerLat = Math.Clamp(latitude, -85.0, 85.0);
        _centerLon = NormalizeLon(longitude);
        _zoom = Math.Clamp(zoom, _provider.MinZoom, _provider.MaxZoom);
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    public void ZoomBy(int delta)
    {
        ZoomAt(_zoom + delta, new Point(Bounds.Width / 2, Bounds.Height / 2));
    }

    public void ZoomAt(int newZoom, Point anchor)
    {
        newZoom = Math.Clamp(newZoom, _provider.MinZoom, _provider.MaxZoom);
        if (newZoom == _zoom)
        {
            return;
        }

        if (Bounds.Width < 1 || Bounds.Height < 1)
        {
            _zoom = newZoom;
            InvalidateVisual();
            ViewChanged?.Invoke();
            return;
        }

        LatLon underCursor = ScreenToLatLon(anchor);
        Point flatUnderCursor = ScreenToFlatRel(anchor);
        _zoom = newZoom;

        int tileSize = _provider.TileSize;
        IProjection projection = _provider.Projection;
        Point projected = projection.Project(underCursor.Lat, underCursor.Lon, _zoom, tileSize);

        var newCenterPx = new Point(
            projected.X - flatUnderCursor.X,
            projected.Y - flatUnderCursor.Y);

        Point clamped = ClampToWorld(newCenterPx, _zoom, tileSize);
        var center = projection.Unproject(clamped, _zoom, tileSize);

        _centerLat = Math.Clamp(center.Latitude, -85.0, 85.0);
        _centerLon = NormalizeLon(center.Longitude);

        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    public void SetTool(MapTool tool)
    {
        _tool = tool;
        _pendingLine.Clear();
        _pendingArea.Clear();
        Cursor = tool == MapTool.Pan ? ArrowCursor : CrossCursor;
        StatusMessage?.Invoke(tool switch
        {
            MapTool.Point => "Режим: точка. Клик по карте добавляет точку, Esc — выход.",
            MapTool.Line => "Режим: линия. Клики добавляют вершины, Enter или двойной клик — завершить, Esc — отмена.",
            MapTool.Area => "Режим: область. Клики добавляют вершины, Enter или двойной клик — завершить, Esc — отмена.",
            _ => "Режим: панорама. ЛКМ — двигать, колесо — зум, P — точка, L — линия."
        });
        InvalidateVisual();
        ToolChanged?.Invoke();
        ViewChanged?.Invoke();
    }

    /// <summary>Наклон камеры в градусах: 0 — вид сверху, 65 — максимальный 3D-наклон.</summary>
    public double PitchDegrees => _pitchDegrees;

    public bool IsTilted => _pitchDegrees > 0.5;

    public void SetPitch(double degrees)
    {
        _pitchDegrees = Math.Clamp(degrees, 0, 65);
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    public void SetSensorMode(SensorMode mode)
    {
        _sensorMode = mode;
        StatusMessage?.Invoke(mode switch
        {
            SensorMode.Normal => "Режим сенсора: RGB",
            SensorMode.NightVision => "Режим сенсора: NVG (ночное зрение)",
            SensorMode.Flir => "Режим сенсора: FLIR (тепловизор)",
            SensorMode.Crt => "Режим сенсора: CRT",
            _ => "Режим сенсора"
        });
        InvalidateVisual();
    }

    public void CancelPending()
    {
        if (_pendingLine.Count > 0 || _pendingArea.Count > 0)
        {
            _pendingLine.Clear();
            _pendingArea.Clear();
            StatusMessage?.Invoke("Построение линии отменено.");
            InvalidateVisual();
        }
    }

    public void FinishLine()
    {
        if (_pendingLine.Count >= 2)
        {
            var line = new MapLine
            {
                Name = $"LINE {_lines.Count + 1:000}",
                Points = new List<LatLon>(_pendingLine)
            };
            _lines.Add(line);
            _history.Add(("line", line));
            SetTool(MapTool.Pan);
            StatusMessage?.Invoke($"Линия добавлена: {line.Points.Count} точек. Инструмент выключен.");
            ContentChanged?.Invoke();
        }
        else if (_pendingLine.Count > 0)
        {
            StatusMessage?.Invoke("Для линии нужно минимум 2 точки.");
        }

        _pendingLine.Clear();
        InvalidateVisual();
    }

    public void FinishArea()
    {
        if (_pendingArea.Count >= 3)
        {
            var area = new MapArea
            {
                Name = $"AREA {_areas.Count + 1:000}",
                Points = new List<LatLon>(_pendingArea)
            };
            _areas.Add(area);
            _history.Add(("area", area));
            SetTool(MapTool.Pan);
            StatusMessage?.Invoke($"Область добавлена: {area.Points.Count} вершин. Инструмент выключен.");
            ContentChanged?.Invoke();
        }
        else if (_pendingArea.Count > 0)
        {
            StatusMessage?.Invoke("Для области нужно минимум 3 вершины.");
        }

        _pendingArea.Clear();
        InvalidateVisual();
    }

    public void AddPoint(double lat, double lon, string name = "")
    {
        var point = new MapPoint
        {
            Lat = lat,
            Lon = lon,
            Name = string.IsNullOrWhiteSpace(name) ? $"PIN {_points.Count + 1:000}" : name
        };
        _points.Add(point);
        _history.Add(("point", point));
        ContentChanged?.Invoke();
        InvalidateVisual();
    }

    public void AddLine(IEnumerable<LatLon> points, string name = "")
    {
        var line = new MapLine
        {
            Name = string.IsNullOrWhiteSpace(name) ? $"LINE {_lines.Count + 1:000}" : name,
            Points = points.ToList()
        };
        if (line.Points.Count < 2)
        {
            return;
        }

        _lines.Add(line);
        _history.Add(("line", line));
        ContentChanged?.Invoke();
        InvalidateVisual();
    }

    public void AddArea(IEnumerable<LatLon> points, string name = "")
    {
        var area = new MapArea
        {
            Name = string.IsNullOrWhiteSpace(name) ? $"AREA {_areas.Count + 1:000}" : name,
            Points = points.ToList()
        };
        if (area.Points.Count < 3)
        {
            return;
        }

        _areas.Add(area);
        _history.Add(("area", area));
        ContentChanged?.Invoke();
        InvalidateVisual();
    }

    public void AddPhoto(double lat, double lon, string path)
    {
        var photo = new GeoPhoto
        {
            Lat = lat,
            Lon = lon,
            Path = path,
            Name = System.IO.Path.GetFileName(path)
        };
        _photos.Add(photo);
        _history.Add(("photo", photo));
        ContentChanged?.Invoke();
        InvalidateVisual();
    }

    /// <summary>Живой слой: самолёты в воздухе.</summary>
    public void SetAircraft(IReadOnlyList<Aircraft> aircraft)
    {
        // Обновляем хвосты траекторий: добавляем текущую точку, обрезаем старые.
        var seen = new HashSet<string>();
        foreach (Aircraft a in aircraft)
        {
            seen.Add(a.Icao);
            if (!_aircraftTrails.TryGetValue(a.Icao, out List<LatLon>? trail))
            {
                trail = new List<LatLon>();
                _aircraftTrails[a.Icao] = trail;
            }

            if (trail.Count == 0 || trail[^1].Lat != a.Lat || trail[^1].Lon != a.Lon)
            {
                trail.Add(new LatLon(a.Lat, a.Lon));
                if (trail.Count > 8)
                {
                    trail.RemoveRange(0, trail.Count - 8);
                }
            }
        }

        // Удаляем хвосты для самолётов, которых больше нет в кадре.
        foreach (string key in _aircraftTrails.Keys.ToList())
        {
            if (!seen.Contains(key))
            {
                _aircraftTrails.Remove(key);
            }
        }

        _aircraft.Clear();
        _aircraft.AddRange(aircraft);
        if (_followAircraftId != null)
        {
            Aircraft? followed = _aircraft.FirstOrDefault(a =>
                string.Equals(a.Icao, _followAircraftId, StringComparison.OrdinalIgnoreCase));
            if (followed != null)
            {
                SetView(followed.Lat, followed.Lon, Math.Max(_zoom, 9));
            }
        }
        InvalidateVisual();
    }

    public Aircraft? FollowedAircraft =>
        _followAircraftId == null
            ? null
            : _aircraft.Concat(_military).FirstOrDefault(a =>
                string.Equals(a.Icao, _followAircraftId, StringComparison.OrdinalIgnoreCase));

    public void FollowAircraft(Aircraft aircraft)
    {
        _followAircraftId = aircraft.Icao;
        SetView(aircraft.Lat, aircraft.Lon, Math.Max(_zoom, 9));
        StatusMessage?.Invoke($"СОПРОВОЖДЕНИЕ: {aircraft.Callsign}. Карта следует за самолётом.");
    }

    public void StopFollowingAircraft()
    {
        _followAircraftId = null;
        StatusMessage?.Invoke("Следование за самолётом остановлено.");
    }

    /// <summary>Живой слой: землетрясения за сутки.</summary>
    public void SetQuakes(IReadOnlyList<Quake> quakes)
    {
        _quakes.Clear();
        _quakes.AddRange(quakes);
        InvalidateVisual();
    }

    /// <summary>Метка «вы здесь» (по IP).</summary>
    public void SetMyLocation(LatLon? location)
    {
        _myLocation = location;
        InvalidateVisual();
    }

    /// <summary>Живой слой: дорожные камеры.</summary>
    public void SetCameras(IReadOnlyList<TrafficCamera> cameras)
    {
        _cameras.Clear();
        _cameras.AddRange(cameras);
        InvalidateVisual();
    }

    public void SetWorldEvents(IReadOnlyList<WorldEvent> events)
    {
        _worldEvents.Clear();
        _worldEvents.AddRange(events);
        InvalidateVisual();
    }

    public void SetFires(IReadOnlyList<WorldEvent> fires)
    {
        _fires.Clear();
        _fires.AddRange(fires);
        InvalidateVisual();
    }

    public void SetSatellites(IReadOnlyList<Satellite> satellites)
    {
        _satellites.Clear();
        _satellites.AddRange(satellites);
        InvalidateVisual();
    }

    public int BuildingCount => _buildings.Count;

    /// <summary>Слой погодного радара: провайдер тайлов (zoom, x, y) → Bitmap?.</summary>
    public void SetWeatherOverlay(Func<int, int, int, Bitmap?>? provider, bool visible)
    {
        _weatherTileProvider = provider;
        _weatherVisible = visible;
        InvalidateVisual();
    }

    public void SetMilitaryAircraft(IReadOnlyList<Aircraft> aircraft)
    {
        _military.Clear();
        _military.AddRange(aircraft);
        Aircraft? followed = _military.FirstOrDefault(a => a.Icao == _followAircraftId);
        if (followed != null) SetView(followed.Lat, followed.Lon, Math.Max(_zoom, 9));
        InvalidateVisual();
    }

    /// <summary>Контуры зданий OSM для 3D-отрисовки (высота в метрах).</summary>
    public void SetBuildings(IReadOnlyList<LiveLayers.Building> buildings)
    {
        _buildings.Clear();
        _buildings.AddRange(buildings);
        InvalidateVisual();
    }

    public void Undo()
    {
        if (_history.Count == 0)
        {
            StatusMessage?.Invoke("Нечего отменять.");
            return;
        }

        var (kind, item) = _history[^1];
        _history.RemoveAt(_history.Count - 1);

        switch (kind)
        {
            case "point":
                _points.Remove((MapPoint)item);
                break;
            case "line":
                _lines.Remove((MapLine)item);
                break;
            case "area":
                _areas.Remove((MapArea)item);
                break;
            case "photo":
                _photos.Remove((GeoPhoto)item);
                break;
        }

        StatusMessage?.Invoke("Последний объект удалён.");
        ContentChanged?.Invoke();
        InvalidateVisual();
    }

    public void ClearAll()
    {
        _points.Clear();
        _lines.Clear();
        _areas.Clear();
        _photos.Clear();
        _history.Clear();
        _pendingLine.Clear();
        _pendingArea.Clear();
        _photoHits.Clear();
        _pointHits.Clear();
        ContentChanged?.Invoke();
        InvalidateVisual();
    }

    public void ClearAnnotations()
    {
        _points.Clear();
        _lines.Clear();
        _areas.Clear();
        _pendingLine.Clear();
        _pendingArea.Clear();
        _pointHits.Clear();
        ContentChanged?.Invoke();
        InvalidateVisual();
    }

    public MapDocument ExportDocument() => new()
    {
        Points = _points.Select(p => new MapPoint { Lat = p.Lat, Lon = p.Lon, Name = p.Name }).ToList(),
        Lines = _lines.Select(l => new MapLine
        {
            Name = l.Name,
            Points = l.Points.Select(p => new LatLon(p.Lat, p.Lon)).ToList()
        }).ToList(),
        Areas = _areas.Select(a => new MapArea
        {
            Name = a.Name,
            Points = a.Points.Select(p => new LatLon(p.Lat, p.Lon)).ToList()
        }).ToList(),
        Photos = _photos.Select(p => new GeoPhoto
        {
            Lat = p.Lat,
            Lon = p.Lon,
            Path = p.Path,
            Name = p.Name
        }).ToList(),
        View = new MapViewDto
        {
            Lat = _centerLat,
            Lon = _centerLon,
            Zoom = _zoom,
            ProviderId = _provider.Id
        }
    };

    public void ImportDocument(MapDocument document)
    {
        _points.Clear();
        _lines.Clear();
        _areas.Clear();
        _photos.Clear();
        _history.Clear();
        _pendingLine.Clear();
        _pendingArea.Clear();

        foreach (var point in document.Points ?? new List<MapPoint>())
        {
            _points.Add(new MapPoint { Lat = point.Lat, Lon = point.Lon, Name = point.Name ?? string.Empty });
        }

        foreach (var line in document.Lines ?? new List<MapLine>())
        {
            _lines.Add(new MapLine
            {
                Name = line.Name ?? string.Empty,
                Points = line.Points?.Select(p => new LatLon(p.Lat, p.Lon)).ToList() ?? new List<LatLon>()
            });
        }

        foreach (var area in document.Areas ?? new List<MapArea>())
        {
            _areas.Add(new MapArea
            {
                Name = area.Name ?? string.Empty,
                Points = area.Points?.Select(p => new LatLon(p.Lat, p.Lon)).ToList() ?? new List<LatLon>()
            });
        }

        foreach (var photo in document.Photos ?? new List<GeoPhoto>())
        {
            _photos.Add(new GeoPhoto
            {
                Lat = photo.Lat,
                Lon = photo.Lon,
                Path = photo.Path ?? string.Empty,
                Name = photo.Name ?? System.IO.Path.GetFileName(photo.Path ?? string.Empty)
            });
        }

        if (document.View != null)
        {
            SetView(document.View.Lat, document.View.Lon, document.View.Zoom);
        }

        ContentChanged?.Invoke();
        InvalidateVisual();
    }

    public (double MinLat, double MinLon, double MaxLat, double MaxLon) GetViewBounds()
    {
        LatLon topLeft = ScreenToLatLon(new Point(0, 0));
        LatLon bottomRight = ScreenToLatLon(new Point(Math.Max(1, Bounds.Width), Math.Max(1, Bounds.Height)));

        return (
            Math.Min(topLeft.Lat, bottomRight.Lat),
            Math.Min(topLeft.Lon, bottomRight.Lon),
            Math.Max(topLeft.Lat, bottomRight.Lat),
            Math.Max(topLeft.Lon, bottomRight.Lon));
    }

    public void RefreshVisible()
    {
        if (_loader == null)
        {
            return;
        }

        var keys = VisibleTileIndices()
            .Select(t => new TileKey(_provider.Id, _zoom, t.X, t.Y))
            .ToList();

        _loader.MarkForRefresh(keys);
        _loader.ClearErrors();
        InvalidateVisual();
        StatusMessage?.Invoke("Тайлы запрошены заново (F5).");
    }

    // ---------------------------------------------------------------- отрисовка

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.DrawRectangle(MapBackground, null, new Rect(0, 0, Bounds.Width, Bounds.Height));

        if (Bounds.Width < 1 || Bounds.Height < 1)
        {
            return;
        }

        var projection = _provider.Projection;
        int tileSize = _provider.TileSize;
        Point centerPx = projection.Project(_centerLat, _centerLon, _zoom, tileSize);
        double offsetX = Bounds.Width / 2 - centerPx.X;
        double offsetY = Bounds.Height / 2 - centerPx.Y;
        _offsetX = offsetX;
        _offsetY = offsetY;
        if (_pitchDegrees > 0.5)
        {
            DrawTilesTilted(context, centerPx, tileSize, null, 0);
        }
        else
        {
            DrawTilesFlat(context, centerPx, tileSize, offsetX, offsetY, null, 0);
        }

        if (_weatherVisible && _weatherTileProvider != null)
        {
            Func<int, int, int, Bitmap?> provider = (x, y, _) => _weatherTileProvider(_zoom, x, y);
            if (_pitchDegrees > 0.5)
            {
                DrawTilesTilted(context, centerPx, tileSize, provider, 0.62);
            }
            else
            {
                DrawTilesFlat(context, centerPx, tileSize, offsetX, offsetY, provider, 0.62);
            }
        }

        _photoHits.Clear();
        _aircraftHits.Clear();
        _militaryHits.Clear();
        _quakeHits.Clear();
        _cameraHits.Clear();
        _eventHits.Clear();
        _satelliteHits.Clear();

        DrawBuildings(context, centerPx);
        DrawLines(context);
        DrawAreas(context);
        DrawPendingLine(context);
        DrawPendingArea(context);
        DrawQuakes(context);
        DrawAircraftTrails(context);
        DrawPoints(context);
        DrawAircraft(context);
        DrawMilitaryAircraft(context);
        DrawCameras(context);
        DrawWorldEvents(context);
        DrawSatellites(context);
        DrawPhotos(context);
        DrawMyLocation(context);
        DrawScaleBar(context);
        DrawAttribution(context);
        DrawSensorOverlay(context);
    }

    private void DrawTilesFlat(DrawingContext context, Point centerPx, int tileSize, double offsetX, double offsetY,
        Func<int, int, int, Bitmap?>? provider, double opacity)
    {
        if (provider != null)
        {
            using (context.PushOpacity(opacity))
            {
                DrawTilesFlatCore(context, centerPx, tileSize, offsetX, offsetY, provider, overlayOnly: true);
            }

            return;
        }

        DrawTilesFlatCore(context, centerPx, tileSize, offsetX, offsetY, DefaultTile, overlayOnly: false);
    }

    private Bitmap? DefaultTile(int x, int y, int _) => _loader?.TryGet(_provider, _zoom, x, y);

    private void DrawTilesFlatCore(DrawingContext context, Point centerPx, int tileSize, double offsetX, double offsetY,
        Func<int, int, int, Bitmap?> tileProvider, bool overlayOnly)
    {
        int tileCount = TileMath.TileCount(_zoom);
        int firstX = (int)Math.Floor((centerPx.X - Bounds.Width / 2) / tileSize);
        int lastX = (int)Math.Floor((centerPx.X + Bounds.Width / 2) / tileSize);
        int firstY = (int)Math.Floor((centerPx.Y - Bounds.Height / 2) / tileSize);
        int lastY = (int)Math.Floor((centerPx.Y + Bounds.Height / 2) / tileSize);

        for (int tx = firstX; tx <= lastX; tx++)
        {
            if (tx < 0 || tx >= tileCount)
            {
                continue;
            }

            for (int ty = firstY; ty <= lastY; ty++)
            {
                if (ty < 0 || ty >= tileCount)
                {
                    continue;
                }

                var rect = new Rect(tx * tileSize + offsetX, ty * tileSize + offsetY, tileSize, tileSize);
                Bitmap? bitmap = tileProvider(tx, ty, 0);

                if (bitmap != null)
                {
                    context.DrawImage(bitmap, rect);
                }
                else if (overlayOnly)
                {
                    // Погодный слой: пустые клетки не рисуем.
                }
                else
                {
                    context.DrawRectangle(TileBackground, TileBorderPen, rect);
                }
            }
        }
    }

    /// <summary>
    /// 3D-наклон: плоские тайлы проецируются на экран построчно с перспективой
    /// (дальняя часть сжимается, ближняя растягивается) — как режим 3D в Яндекс.Картах.
    /// </summary>
    private void DrawTilesTilted(DrawingContext context, Point centerPx, int tileSize,
        Func<int, int, int, Bitmap?>? provider, double opacity)
    {
        IDisposable? opacityPush = opacity > 0 ? context.PushOpacity(opacity) : null;
        try
        {
            DrawTilesTiltedCore(context, centerPx, tileSize, provider ?? DefaultTile, provider != null);
        }
        finally
        {
            opacityPush?.Dispose();
        }
    }

    private void DrawTilesTiltedCore(DrawingContext context, Point centerPx, int tileSize,
        Func<int, int, int, Bitmap?> tileProvider, bool overlayOnly)
    {
        int tileCount = TileMath.TileCount(_zoom);
        double cx = Bounds.Width / 2;
        double cy = Bounds.Height / 2;
        double theta = (90 - _pitchDegrees) * Math.PI / 180.0;
        double sinT = Math.Sin(theta);
        double cosT = Math.Cos(theta);
        double d = CameraDistance();
        const int Strips = 14;

        // Видимая область в плоских координатах (относительно центра экрана).
        double uMin = double.MaxValue, uMax = double.MinValue;
        double vMin = double.MaxValue, vMax = double.MinValue;
        Span<Point> corners = stackalloc Point[]
        {
            new(0, 0), new(Bounds.Width, 0), new(0, Bounds.Height), new(Bounds.Width, Bounds.Height)
        };
        foreach (Point corner in corners)
        {
            Point flat = ScreenToFlatRel(corner);
            uMin = Math.Min(uMin, flat.X);
            uMax = Math.Max(uMax, flat.X);
            vMin = Math.Min(vMin, flat.Y);
            vMax = Math.Max(vMax, flat.Y);
        }

        double worldPx = (double)tileSize * (1L << _zoom);
        double flatLeft = Math.Max(0, centerPx.X + uMin);
        double flatRight = Math.Min(worldPx, centerPx.X + uMax);
        double flatTop = Math.Max(0, centerPx.Y + vMin);
        double flatBottom = Math.Min(worldPx, centerPx.Y + vMax);
        if (flatRight <= flatLeft || flatBottom <= flatTop)
        {
            return;
        }

        int firstX = (int)Math.Floor(flatLeft / tileSize);
        int lastX = (int)Math.Floor(flatRight / tileSize);
        int firstY = (int)Math.Floor(flatTop / tileSize);
        int lastY = (int)Math.Floor(flatBottom / tileSize);
        double stripHeight = (double)tileSize / Strips;

        for (int tx = firstX; tx <= lastX; tx++)
        {
            if (tx < 0 || tx >= tileCount)
            {
                continue;
            }

            for (int ty = firstY; ty <= lastY; ty++)
            {
                if (ty < 0 || ty >= tileCount)
                {
                    continue;
                }

                Bitmap? bitmap = tileProvider(tx, ty, 0);
                if (overlayOnly && bitmap == null)
                {
                    continue;
                }

                double u0 = tx * tileSize - centerPx.X;

                for (int strip = 0; strip < Strips; strip++)
                {
                    // Плоская полоса тайла: v0..v1 (ось Y вниз, даль — отрицательные v).
                    double v0 = ty * tileSize + strip * stripHeight - centerPx.Y;
                    double v1 = v0 + stripHeight;
                    double vMid = (v0 + v1) / 2;

                    double denom0 = d - v0 * cosT;
                    double denom1 = d - v1 * cosT;
                    double denomMid = d - vMid * cosT;
                    if (denom0 <= 8 || denom1 <= 8 || denomMid <= 8)
                    {
                        continue;
                    }

                    double sy0 = cy + v0 * sinT * d / denom0;
                    double sy1 = cy + v1 * sinT * d / denom1;
                    double scale = d / denomMid;
                    double destX = cx + u0 * scale;
                    double destW = tileSize * scale;
                    double destH = sy1 - sy0;

                    if (destX > Bounds.Width || destX + destW < 0 || sy1 < 0 || sy0 > Bounds.Height)
                    {
                        continue;
                    }

                    var dest = new Rect(destX, sy0, destW, Math.Max(destH, 0.6));
                    if (bitmap != null)
                    {
                        double bh = bitmap.PixelSize.Height;
                        double bw = bitmap.PixelSize.Width;
                        double bandTop = strip * bh / Strips;
                        double bandBottom = (strip + 1) * bh / Strips;
                        // Перекрытие в 0.5 px, чтобы между полосами не было щелей.
                        var src = new Rect(0, bandTop, bw, Math.Min(bh - bandTop, bandBottom - bandTop + 0.5));
                        context.DrawImage(bitmap, src, dest);
                    }
                    else
                    {
                        context.DrawRectangle(TileBackground, TileBorderPen, dest);
                    }
                }
            }
        }
    }

    /// <summary>Расстояние камеры до центра карты в пикселях (для перспективы наклона).</summary>
    private double CameraDistance() => Math.Max(240.0,
        Bounds.Height * (0.65 + 0.55 * Math.Tan(_pitchDegrees * Math.PI / 180.0)));

    /// <summary>Плоская точка (относительно центра экрана, px) → экран с учётом наклона.</summary>
    private Point FlatToScreen(double u, double v)
    {
        double cx = Bounds.Width / 2;
        double cy = Bounds.Height / 2;
        if (_pitchDegrees <= 0.01)
        {
            return new Point(cx + u, cy + v);
        }

        return Project3D(u, v, 0);
    }

    /// <summary>
    /// Перспективная проекция точки (u — вправо, v — вниз/на юг, w — высота над землёй, px).
    /// Камера находится южнее и выше центра карты и смотрит на север под углом наклона.
    /// </summary>
    private Point Project3D(double u, double v, double wPx)
    {
        double cx = Bounds.Width / 2;
        double cy = Bounds.Height / 2;
        if (_pitchDegrees <= 0.01)
        {
            return new Point(cx + u, cy + v);
        }

        double theta = (90 - _pitchDegrees) * Math.PI / 180.0;
        double cosT = Math.Cos(theta);
        double sinT = Math.Sin(theta);
        double d = CameraDistance();
        double zc = d - v * cosT - wPx * sinT;
        if (zc < 8)
        {
            return new Point(cx + u * 4000, cy - Bounds.Height * 4);
        }

        return new Point(
            cx + d * u / zc,
            cy + d * (v * sinT - wPx * cosT) / zc);
    }

    /// <summary>Экранная точка → плоская (относительно центра экрана, px), обратная к FlatToScreen.</summary>
    private Point ScreenToFlatRel(Point screen)
    {
        double cx = Bounds.Width / 2;
        double cy = Bounds.Height / 2;
        double x = screen.X - cx;
        double y = screen.Y - cy;
        if (_pitchDegrees <= 0.01)
        {
            return new Point(x, y);
        }

        double theta = (90 - _pitchDegrees) * Math.PI / 180.0;
        double sinT = Math.Sin(theta);
        double cosT = Math.Cos(theta);
        double d = CameraDistance();
        double denom = sinT + (y / d) * cosT;
        if (denom < 0.02)
        {
            denom = 0.02;
        }

        double v = y / denom;
        double u = x * (d - v * cosT) / d;
        return new Point(u, v);
    }

    /// <summary>
    /// Настоящие 3D-здания: контуры OSM выдавливаются на высоту из тегов
    /// (height / building:levels) и рисуются в перспективе (стены + крыша, дальние раньше ближних).
    /// </summary>
    private void DrawBuildings(DrawingContext context, Point centerPx)
    {
        if (_pitchDegrees <= 0.5 || _buildings.Count == 0)
        {
            return;
        }

        double theta = (90 - _pitchDegrees) * Math.PI / 180.0;
        double cosT = Math.Cos(theta);
        double sinT = Math.Sin(theta);
        double d = CameraDistance();
        double metersPerPixel = 156543.03392 * Math.Cos(_centerLat * Math.PI / 180.0) / Math.Pow(2, _zoom);
        if (metersPerPixel <= 0 || metersPerPixel > 8.0)
        {
            return; // слишком мелкий масштаб — здания были бы точками
        }

        double pxPerMeter = 1.0 / metersPerPixel;
        var projection = _provider.Projection;
        int tileSize = _provider.TileSize;
        var ordered = new List<(double Depth, int Index)>(_buildings.Count);
        var flatCache = new List<(double[] U, double[] V, double Height)>(_buildings.Count);

        for (int index = 0; index < _buildings.Count; index++)
        {
            LiveLayers.Building building = _buildings[index];
            int count = building.Footprint.Count;
            var us = new double[count];
            var vs = new double[count];
            double sumU = 0;
            double sumV = 0;
            for (int i = 0; i < count; i++)
            {
                LatLon point = building.Footprint[i];
                Point projected = projection.Project(point.Lat, point.Lon, _zoom, tileSize);
                double u = projected.X - centerPx.X;
                double v = projected.Y - centerPx.Y;
                us[i] = u;
                vs[i] = v;
                sumU += u;
                sumV += v;
            }

            double w = building.HeightMeters * pxPerMeter;
            double vc = sumV / count;
            double depth = d - vc * cosT - w * 0.5 * sinT;
            flatCache.Add((us, vs, w));
            ordered.Add((depth, index));
        }

        // Дальние здания рисуем первыми, ближние перекрывают их.
        ordered.Sort((a, b) => b.Depth.CompareTo(a.Depth));

        foreach ((double depth, int index) in ordered)
        {
            if (depth <= 20)
            {
                continue;
            }

            (double[] us, double[] vs, double w) = flatCache[index];
            int count = us.Length;
            var basePoints = new Point[count];
            var topPoints = new Point[count];
            double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
            bool valid = true;

            for (int i = 0; i < count; i++)
            {
                if (d - vs[i] * cosT - w * sinT < 12 || d - vs[i] * cosT < 12)
                {
                    valid = false;
                    break;
                }

                basePoints[i] = Project3D(us[i], vs[i], 0);
                topPoints[i] = Project3D(us[i], vs[i], w);
                minX = Math.Min(minX, Math.Min(basePoints[i].X, topPoints[i].X));
                maxX = Math.Max(maxX, Math.Max(basePoints[i].X, topPoints[i].X));
                minY = Math.Min(minY, Math.Min(basePoints[i].Y, topPoints[i].Y));
                maxY = Math.Max(maxY, Math.Max(basePoints[i].Y, topPoints[i].Y));
            }

            if (!valid || maxX < -60 || minX > Bounds.Width + 60 || maxY < -60 || minY > Bounds.Height + 60)
            {
                continue;
            }

            // Стены: каждая грань — четырёхугольник (низ + верх), затенение по ориентации.
            for (int i = 0; i < count; i++)
            {
                int j = (i + 1) % count;
                double dx = us[j] - us[i];
                double dy = vs[j] - vs[i];
                double edgeLength = Math.Sqrt(dx * dx + dy * dy);
                if (edgeLength < 0.01)
                {
                    continue;
                }

                // Нормаль ребра; считаем освещение от солнца с северо-запада.
                double nx = dy / edgeLength;
                double ny = -dx / edgeLength;
                double light = Math.Clamp(nx * -0.62 + ny * -0.78, -1, 1);
                double shade = 0.52 + 0.30 * (light + 1) / 2;

                var wall = new StreamGeometry();
                using (StreamGeometryContext ctx = wall.Open())
                {
                    ctx.BeginFigure(basePoints[i], true);
                    ctx.LineTo(basePoints[j]);
                    ctx.LineTo(topPoints[j]);
                    ctx.LineTo(topPoints[i]);
                    ctx.EndFigure(true);
                }

                Color wallColor = Color.FromRgb(
                    (byte)(122 * shade + 12),
                    (byte)(140 * shade + 14),
                    (byte)(164 * shade + 18));
                context.DrawGeometry(new SolidColorBrush(wallColor), WallOutlinePen, wall);
            }

            // Крыша.
            var roof = new StreamGeometry();
            using (StreamGeometryContext ctx = roof.Open())
            {
                ctx.BeginFigure(topPoints[0], true);
                for (int i = 1; i < count; i++)
                {
                    ctx.LineTo(topPoints[i]);
                }

                ctx.EndFigure(true);
            }

            double roofTone = 0.82 + 0.14 * Math.Min(1.0, w / 90.0);
            Color roofColor = Color.FromRgb(
                (byte)Math.Min(255, 168 * roofTone),
                (byte)Math.Min(255, 183 * roofTone),
                (byte)Math.Min(255, 204 * roofTone));
            context.DrawGeometry(new SolidColorBrush(roofColor), RoofOutlinePen, roof);
        }
    }

    private static readonly IPen WallOutlinePen = new Pen(Brush("#380B121C"), 0.8);
    private static readonly IPen RoofOutlinePen = new Pen(Brush("#66101820"), 1.0);

    private void DrawSensorOverlay(DrawingContext context)
    {
        if (_sensorMode == SensorMode.Normal)
        {
            return;
        }

        IBrush overlay = _sensorMode switch
        {
            SensorMode.NightVision => Brush("#3215A66F"),
            SensorMode.Flir => Brush("#35FF4A00"),
            SensorMode.Crt => Brush("#24117A65"),
            _ => Brushes.Transparent
        };
        context.DrawRectangle(overlay, null, new Rect(0, 0, Bounds.Width, Bounds.Height));

        if (_sensorMode == SensorMode.Crt)
        {
            IPen scanline = new Pen(Brush("#281BFFB4"), 1);
            for (double y = 0; y < Bounds.Height; y += 4)
            {
                context.DrawLine(scanline, new Point(0, y), new Point(Bounds.Width, y));
            }
        }
        else if (_sensorMode == SensorMode.NightVision)
        {
            IPen vignette = new Pen(Brush("#8034D399"), 18);
            context.DrawRectangle(null, vignette,
                new Rect(9, 9, Math.Max(0, Bounds.Width - 18), Math.Max(0, Bounds.Height - 18)));
        }
    }

    private void DrawLines(DrawingContext context)
    {
        foreach (MapLine line in _lines)
        {
            if (line.Points.Count < 2)
            {
                continue;
            }

            var geometry = new StreamGeometry();
            using (StreamGeometryContext ctx = geometry.Open())
            {
                bool first = true;
                foreach (LatLon point in line.Points)
                {
                    Point screen = ProjectToScreen(point);
                    if (first)
                    {
                        ctx.BeginFigure(screen, false);
                        first = false;
                    }
                    else
                    {
                        ctx.LineTo(screen);
                    }
                }

                ctx.EndFigure(false);
            }

            context.DrawGeometry(null, LinePen, geometry);
        }
    }

    private void DrawAreas(DrawingContext context)
    {
        foreach (MapArea area in _areas)
        {
            if (area.Points.Count < 3)
            {
                continue;
            }

            var geometry = new StreamGeometry();
            using (StreamGeometryContext ctx = geometry.Open())
            {
                ctx.BeginFigure(ProjectToScreen(area.Points[0]), true);
                foreach (LatLon point in area.Points.Skip(1))
                {
                    ctx.LineTo(ProjectToScreen(point));
                }
                ctx.EndFigure(true);
            }

            context.DrawGeometry(AreaFill, AreaPen, geometry);
            if (!string.IsNullOrWhiteSpace(area.Name))
            {
                DrawLabel(context, ProjectToScreen(area.Points[0]), area.Name);
            }
        }
    }

    private void DrawPendingLine(DrawingContext context)
    {
        if (_tool != MapTool.Line || _pendingLine.Count == 0)
        {
            return;
        }

        Point previous = ProjectToScreen(_pendingLine[0]);
        context.DrawEllipse(PendingFill, null, previous, 4, 4);

        for (int i = 1; i < _pendingLine.Count; i++)
        {
            Point current = ProjectToScreen(_pendingLine[i]);
            context.DrawLine(PendingPen, previous, current);
            context.DrawEllipse(PendingFill, null, current, 4, 4);
            previous = current;
        }

        if (_hasMouse)
        {
            context.DrawLine(PendingPen, previous, _mousePosition);
        }
    }

    private void DrawPendingArea(DrawingContext context)
    {
        if (_tool != MapTool.Area || _pendingArea.Count == 0)
        {
            return;
        }

        Point previous = ProjectToScreen(_pendingArea[0]);
        context.DrawEllipse(PendingFill, null, previous, 4, 4);
        for (int i = 1; i < _pendingArea.Count; i++)
        {
            Point current = ProjectToScreen(_pendingArea[i]);
            context.DrawLine(PendingPen, previous, current);
            context.DrawEllipse(PendingFill, null, current, 4, 4);
            previous = current;
        }

        if (_hasMouse)
        {
            context.DrawLine(PendingPen, previous, _mousePosition);
        }
    }

    private void DrawPoints(DrawingContext context)
    {
        foreach (MapPoint point in _points)
        {
            Point screen = ProjectToScreen(new LatLon(point.Lat, point.Lon));
            _pointHits.Add((screen, point));
            context.DrawEllipse(PointFill, MarkerOutlinePen, screen, 7, 7);

            if (_zoom >= 9)
            {
                string label = string.IsNullOrWhiteSpace(point.Name)
                    ? string.Format(CultureInfo.InvariantCulture, "{0:0.00000}, {1:0.00000}", point.Lat, point.Lon)
                    : point.Name;
                DrawLabel(context, screen, label);
            }
        }
    }

    private void DrawPhotos(DrawingContext context)
    {
        for (int i = 0; i < _photos.Count; i++)
        {
            GeoPhoto photo = _photos[i];
            Point screen = ProjectToScreen(new LatLon(photo.Lat, photo.Lon));
            _photoHits.Add((screen, photo));

            if (i == _hoverPhoto)
            {
                context.DrawEllipse(null, PhotoHoverPen, screen, 12, 12);
            }

            context.DrawEllipse(PhotoFill, MarkerOutlinePen, screen, 7, 7);
            context.DrawEllipse(Brushes.White, null, screen, 2.4, 2.4);

            if (_zoom >= 11)
            {
                DrawLabel(context, screen, photo.Name);
            }
        }
    }

    private static readonly IBrush MilitaryFill = Brush("#FFB020");
    private static readonly IPen MilitaryPen = new Pen(Brush("#FFE2A8"), 1.2);

    private void DrawMilitaryAircraft(DrawingContext context)
    {
        DrawAircraftList(context, _military, _militaryHits, MilitaryFill, MilitaryPen);
    }

    private void DrawAircraft(DrawingContext context)
    {
        DrawAircraftList(context, _aircraft, _aircraftHits, PlaneFill, PlanePen);
    }

    private void DrawAircraftList(DrawingContext context, List<Aircraft> aircraftList,
        List<(Point Screen, Aircraft Aircraft)> hits, IBrush fill, IPen pen)
    {
        foreach (Aircraft aircraft in aircraftList)
        {
            Point screen = ProjectToScreen(new LatLon(aircraft.Lat, aircraft.Lon));
            if (screen.X < -40 || screen.Y < -40 ||
                screen.X > Bounds.Width + 40 || screen.Y > Bounds.Height + 40)
            {
                continue;
            }

            hits.Add((screen, aircraft));

            double radians = aircraft.Track * Math.PI / 180.0;
            using (context.PushTransform(
                       Matrix.CreateRotation(radians) * Matrix.CreateTranslation(screen.X, screen.Y)))
            {
                var geometry = new StreamGeometry();
                using (StreamGeometryContext ctx = geometry.Open())
                {
                    ctx.BeginFigure(new Point(0, -8), true);
                    ctx.LineTo(new Point(5.5, 6));
                    ctx.LineTo(new Point(0, 3));
                    ctx.LineTo(new Point(-5.5, 6));
                    ctx.EndFigure(true);
                }

                context.DrawGeometry(fill, pen, geometry);
            }

            if (_zoom >= 7)
            {
                string label = aircraft.OnGround
                    ? aircraft.Callsign
                    : string.Format(CultureInfo.InvariantCulture, "{0} · {1:0.0} км", aircraft.Callsign, aircraft.AltitudeKm);
                DrawLabel(context, screen, label);
            }
        }
    }

    private void DrawQuakes(DrawingContext context)
    {
        foreach (Quake quake in _quakes)
        {
            Point screen = ProjectToScreen(new LatLon(quake.Lat, quake.Lon));
            if (screen.X < -40 || screen.Y < -40 ||
                screen.X > Bounds.Width + 40 || screen.Y > Bounds.Height + 40)
            {
                continue;
            }

            _quakeHits.Add((screen, quake));

            double radius = Math.Clamp(3 + quake.Magnitude * 2.5, 4, 24);
            var geometry = new StreamGeometry();
            using (StreamGeometryContext ctx = geometry.Open())
            {
                ctx.BeginFigure(new Point(screen.X, screen.Y - radius), true);
                ctx.LineTo(new Point(screen.X + radius, screen.Y + radius * 0.7));
                ctx.LineTo(new Point(screen.X - radius, screen.Y + radius * 0.7));
                ctx.EndFigure(true);
            }
            context.DrawGeometry(QuakeFill, QuakePen, geometry);

            if (quake.Magnitude >= 3)
            {
                DrawLabel(context, screen, string.Format(CultureInfo.InvariantCulture, "M{0:0.0}", quake.Magnitude));
            }
        }
    }

    private void DrawMyLocation(DrawingContext context)
    {
        if (_myLocation == null)
        {
            return;
        }

        Point screen = ProjectToScreen(_myLocation.Value);
        context.DrawEllipse(null, MePen, screen, 10, 10);
        context.DrawEllipse(MeFill, MarkerOutlinePen, screen, 5, 5);
        context.DrawLine(MePen, new Point(screen.X - 15, screen.Y), new Point(screen.X + 15, screen.Y));
        context.DrawLine(MePen, new Point(screen.X, screen.Y - 15), new Point(screen.X, screen.Y + 15));
    }

    private void DrawCameras(DrawingContext context)
    {
        foreach (TrafficCamera camera in _cameras)
        {
            Point screen = ProjectToScreen(new LatLon(camera.Lat, camera.Lon));
            if (screen.X < -40 || screen.Y < -40 ||
                screen.X > Bounds.Width + 40 || screen.Y > Bounds.Height + 40)
            {
                continue;
            }

            _cameraHits.Add((screen, camera));

            var rect = new Rect(screen.X - 5, screen.Y - 5, 10, 10);
            context.DrawRectangle(CameraFill, CameraPen, rect, 2, 2);
            context.DrawEllipse(Brushes.White, null, screen, 2, 2);

            if (_zoom >= 9)
            {
                DrawLabel(context, screen, camera.Name);
            }
        }
    }

    private void DrawWorldEvents(DrawingContext context)
    {
        foreach (WorldEvent worldEvent in _worldEvents)
        {
            DrawEventMarker(context, worldEvent, false);
        }

        foreach (WorldEvent fire in _fires)
        {
            DrawEventMarker(context, fire, true);
        }
    }

    private void DrawEventMarker(DrawingContext context, WorldEvent worldEvent, bool isFire)
    {
        Point screen = ProjectToScreen(new LatLon(worldEvent.Lat, worldEvent.Lon));
        if (screen.X < -40 || screen.Y < -40 ||
            screen.X > Bounds.Width + 40 || screen.Y > Bounds.Height + 40)
        {
            return;
        }

        _eventHits.Add((screen, worldEvent));
        double radius = isFire || worldEvent.Category.Contains("Wildfire", StringComparison.OrdinalIgnoreCase)
            ? 7
            : 6;
        context.DrawEllipse(isFire ? FireFill : EventFill,
            isFire ? new Pen(Brush("#FFFF7A1A"), 1.6) : EventPen, screen, radius, radius);
        context.DrawEllipse(null, new Pen(Brush("#66FB7185"), 1), screen, radius + 5, radius + 5);
        if (_zoom >= 3)
        {
            DrawLabel(context, screen, worldEvent.Title);
        }
    }

    private void DrawSatellites(DrawingContext context)
    {
        foreach (Satellite satellite in _satellites)
        {
            Point screen = ProjectToScreen(new LatLon(satellite.Lat, satellite.Lon));
            if (screen.X < -30 || screen.Y < -30 ||
                screen.X > Bounds.Width + 30 || screen.Y > Bounds.Height + 30)
            {
                continue;
            }

            _satelliteHits.Add((screen, satellite));
            var geometry = new StreamGeometry();
            using (StreamGeometryContext ctx = geometry.Open())
            {
                ctx.BeginFigure(new Point(screen.X, screen.Y - 7), true);
                ctx.LineTo(new Point(screen.X + 6, screen.Y + 5));
                ctx.LineTo(new Point(screen.X - 6, screen.Y + 5));
                ctx.EndFigure(true);
            }
            context.DrawGeometry(SatelliteFill, SatellitePen, geometry);
            if (_zoom >= 3)
            {
                DrawLabel(context, screen, satellite.Name);
            }
        }
    }

    private void DrawAircraftTrails(DrawingContext context)
    {
        foreach (var trail in _aircraftTrails.Values)
        {
            if (trail.Count < 2)
            {
                continue;
            }

            var geometry = new StreamGeometry();
            using (StreamGeometryContext ctx = geometry.Open())
            {
                bool first = true;
                foreach (LatLon point in trail)
                {
                    Point screen = ProjectToScreen(point);
                    if (first)
                    {
                        ctx.BeginFigure(screen, false);
                        first = false;
                    }
                    else
                    {
                        ctx.LineTo(screen);
                    }
                }

                ctx.EndFigure(false);
            }

            context.DrawGeometry(null, TrailPen, geometry);
        }
    }

    private void DrawLabel(DrawingContext context, Point anchor, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        FormattedText formatted = CreateText(text, 11.5, Brushes.White);
        var rect = new Rect(anchor.X + 10, anchor.Y - formatted.Height / 2 - 2, formatted.Width + 8, formatted.Height + 4);
        context.DrawRectangle(LabelBackground, null, rect, 4, 4);
        context.DrawText(formatted, new Point(rect.X + 4, rect.Y + 1));
    }

    private void DrawScaleBar(DrawingContext context)
    {
        if (Bounds.Width < 260 || Bounds.Height < 120)
        {
            return;
        }

        double metersPerPixel = 156543.03392 * Math.Cos(_centerLat * Math.PI / 180.0) / Math.Pow(2, _zoom);
        double meters = metersPerPixel * 110;
        double power = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(meters, 0.0001))));
        double normalized = meters / power;
        double nice = normalized >= 5 ? 5 : normalized >= 2 ? 2 : 1;
        double distance = nice * power;
        double width = distance / metersPerPixel;

        double x = 14;
        double y = Bounds.Height - 24;

        context.DrawLine(ScalePen, new Point(x, y), new Point(x + width, y));
        context.DrawLine(ScalePen, new Point(x, y - 5), new Point(x, y + 2));
        context.DrawLine(ScalePen, new Point(x + width, y - 5), new Point(x + width, y + 2));

        string label = distance >= 1000
            ? string.Format(CultureInfo.InvariantCulture, "{0:0.#} км", distance / 1000.0)
            : string.Format(CultureInfo.InvariantCulture, "{0:0} м", distance);

        FormattedText text = CreateText(label, 11, Brushes.White);
        context.DrawText(text, new Point(x, y - text.Height - 6));
    }

    private void DrawAttribution(DrawingContext context)
    {
        string attribution = _provider.Attribution + "  ·  z" + _zoom;
        FormattedText text = CreateText(attribution, 11, Brush("#CCE5E7EB"));
        var rect = new Rect(
            Bounds.Width - text.Width - 18,
            Bounds.Height - text.Height - 12,
            text.Width + 10,
            text.Height + 6);

        context.DrawRectangle(LabelBackground, null, rect, 4, 4);
        context.DrawText(text, new Point(rect.X + 5, rect.Y + 3));
    }

    private static FormattedText CreateText(string text, double size, IBrush brush) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, size, brush);

    // ---------------------------------------------------------------- ввод

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();

        Point position = e.GetPosition(this);
        PointerPointProperties properties = e.GetCurrentPoint(this).Properties;

        if (properties.PointerUpdateKind == PointerUpdateKind.RightButtonPressed)
        {
            CancelPending();
            if (_tool != MapTool.Pan)
            {
                SetTool(MapTool.Pan);
            }

            e.Handled = true;
            return;
        }

        if (!properties.IsLeftButtonPressed)
        {
            return;
        }

        if (_tool == MapTool.Line)
        {
            if (e.ClickCount >= 2)
            {
                FinishLine();
            }
            else
            {
                _pendingLine.Add(UnprojectScreen(position));
                StatusMessage?.Invoke($"Линия: {_pendingLine.Count} точек. Enter — завершить, Esc — отмена.");
                InvalidateVisual();
            }

            e.Handled = true;
            return;
        }

        if (_tool == MapTool.Area)
        {
            if (e.ClickCount >= 2)
            {
                FinishArea();
            }
            else
            {
                _pendingArea.Add(UnprojectScreen(position));
                StatusMessage?.Invoke($"Область: {_pendingArea.Count} вершин. Enter — завершить, Esc — отмена.");
                InvalidateVisual();
            }

            e.Handled = true;
            return;
        }

        if (_tool == MapTool.Point)
        {
            LatLon location = UnprojectScreen(position);
            AddPoint(location.Lat, location.Lon);
            SetTool(MapTool.Pan);
            StatusMessage?.Invoke(string.Format(CultureInfo.InvariantCulture,
                "Метка добавлена: {0:0.00000}, {1:0.00000}. Инструмент выключен — клики снова двигают карту.",
                location.Lat, location.Lon));
            e.Handled = true;
            return;
        }

        int aircraftIndex = HitAircraft(position);
        if (aircraftIndex >= 0)
        {
            AircraftActivated?.Invoke(_aircraftHits[aircraftIndex].Aircraft);
            e.Handled = true;
            return;
        }

        int militaryIndex = HitList(position, _militaryHits, 14);
        if (militaryIndex >= 0)
        {
            AircraftActivated?.Invoke(_militaryHits[militaryIndex].Aircraft);
            e.Handled = true;
            return;
        }

        int pointIndex = HitPoint(position);
        if (pointIndex >= 0)
        {
            PointActivated?.Invoke(_pointHits[pointIndex].Point);
            e.Handled = true;
            return;
        }

        int quakeIndex = HitQuake(position);
        if (quakeIndex >= 0)
        {
            QuakeActivated?.Invoke(_quakeHits[quakeIndex].Quake);
            e.Handled = true;
            return;
        }

        int cameraIndex = HitCamera(position);
        if (cameraIndex >= 0)
        {
            CameraActivated?.Invoke(_cameraHits[cameraIndex].Camera);
            e.Handled = true;
            return;
        }

        int eventIndex = HitWorldEvent(position);
        if (eventIndex >= 0)
        {
            WorldEventActivated?.Invoke(_eventHits[eventIndex].Event);
            e.Handled = true;
            return;
        }

        int satelliteIndex = HitSatellite(position);
        if (satelliteIndex >= 0)
        {
            SatelliteActivated?.Invoke(_satelliteHits[satelliteIndex].Satellite);
            e.Handled = true;
            return;
        }

        int photoIndex = HitPhoto(position);
        if (photoIndex >= 0)
        {
            PhotoActivated?.Invoke(_photos[photoIndex].Path);
            e.Handled = true;
            return;
        }

        if (e.ClickCount >= 2)
        {
            ZoomAt(_zoom + 1, position);
            e.Handled = true;
            return;
        }

        _panning = true;
        _panStart = position;
        _lastPanScreen = position;
        _panStartCenterPx = _provider.Projection.Project(_centerLat, _centerLon, _zoom, _provider.TileSize);
        Cursor = HandCursor;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);

        if (_panning && e.InitialPressMouseButton == MouseButton.Left)
        {
            _panning = false;
            Cursor = _tool == MapTool.Pan ? ArrowCursor : CrossCursor;
            e.Pointer.Capture(null);
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Point position = e.GetPosition(this);
        _mousePosition = position;
        _hasMouse = true;

        if (_panning)
        {
            // В 3D-наклоне экранные пиксели неравномерны: переводим движение в плоские координаты.
            Point flatNow = ScreenToFlatRel(position);
            Point flatLast = ScreenToFlatRel(_lastPanScreen);
            _lastPanScreen = position;

            Point currentCenter = _provider.Projection.Project(_centerLat, _centerLon, _zoom, _provider.TileSize);
            var moved = new Point(
                currentCenter.X - (flatNow.X - flatLast.X),
                currentCenter.Y - (flatNow.Y - flatLast.Y));
            Point clamped = ClampToWorld(moved, _zoom, _provider.TileSize);
            var center = _provider.Projection.Unproject(clamped, _zoom, _provider.TileSize);
            _centerLat = Math.Clamp(center.Latitude, -85.0, 85.0);
            _centerLon = NormalizeLon(center.Longitude);
            InvalidateVisual();
            ViewChanged?.Invoke();
        }
        else if ((_tool == MapTool.Line && _pendingLine.Count > 0) ||
                 (_tool == MapTool.Area && _pendingArea.Count > 0))
        {
            InvalidateVisual();
        }

        LatLon cursor = ScreenToLatLon(position);
        CursorMoved?.Invoke(cursor.Lat, cursor.Lon);

        int hover = HitPhoto(position);
        int hoverAircraft = HitAircraft(position);
        int hoverQuake = HitQuake(position);
        int hoverCamera = HitCamera(position);
        bool anyHover = hover >= 0 || hoverAircraft >= 0 || hoverQuake >= 0 || hoverCamera >= 0;
        if (hover != _hoverPhoto || hoverAircraft >= 0 || hoverQuake >= 0)
        {
            _hoverPhoto = hover;
            Cursor = anyHover ? HandCursor : _tool == MapTool.Pan ? ArrowCursor : CrossCursor;
            InvalidateVisual();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hasMouse = false;
        if (_tool == MapTool.Line)
        {
            InvalidateVisual();
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Math.Abs(e.Delta.Y) < 0.01)
        {
            return;
        }

        // Трекпад присылает десятки событий с инерцией: меняем зум не чаще 4 раз в секунду.
        if ((DateTime.UtcNow - _lastWheelZoom).TotalMilliseconds < 250)
        {
            return;
        }

        _lastWheelZoom = DateTime.UtcNow;
        ZoomAt(_zoom + Math.Sign(e.Delta.Y), e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        double step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 260 : 80;

        switch (e.Key)
        {
            case Key.Left:
                PanByPixels(step, 0);
                e.Handled = true;
                break;
            case Key.Right:
                PanByPixels(-step, 0);
                e.Handled = true;
                break;
            case Key.Up:
                PanByPixels(0, step);
                e.Handled = true;
                break;
            case Key.Down:
                PanByPixels(0, -step);
                e.Handled = true;
                break;
            case Key.Home:
                SetView(55.752826, 37.622337, 12);
                e.Handled = true;
                break;
            case Key.Enter when _tool == MapTool.Area:
                FinishArea();
                e.Handled = true;
                break;
            default:
                base.OnKeyDown(e);
                break;
        }
    }

    private void PanByPixels(double dx, double dy)
    {
        Point center = _provider.Projection.Project(_centerLat, _centerLon, _zoom, _provider.TileSize);
        var moved = new Point(center.X + dx, center.Y + dy);
        Point clamped = ClampToWorld(moved, _zoom, _provider.TileSize);
        var next = _provider.Projection.Unproject(clamped, _zoom, _provider.TileSize);

        _centerLat = Math.Clamp(next.Latitude, -85.0, 85.0);
        _centerLon = NormalizeLon(next.Longitude);
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    // ---------------------------------------------------------------- геометрия

    private Point ProjectToScreen(LatLon location)
    {
        Point projected = _provider.Projection.Project(location.Lat, location.Lon, _zoom, _provider.TileSize);
        double u = projected.X + _offsetX - Bounds.Width / 2;
        double v = projected.Y + _offsetY - Bounds.Height / 2;
        return FlatToScreen(u, v);
    }

    private LatLon ScreenToLatLon(Point screen)
    {
        if (Bounds.Width < 1 || Bounds.Height < 1)
        {
            return new LatLon(_centerLat, _centerLon);
        }

        Point center = _provider.Projection.Project(_centerLat, _centerLon, _zoom, _provider.TileSize);
        Point flat = ScreenToFlatRel(screen);
        var world = new Point(center.X + flat.X, center.Y + flat.Y);

        var (lat, lon) = _provider.Projection.Unproject(world, _zoom, _provider.TileSize);
        return new LatLon(Math.Clamp(lat, -85.0, 85.0), NormalizeLon(lon));
    }

    private LatLon UnprojectScreen(Point screen)
    {
        LatLon location = ScreenToLatLon(screen);
        return new LatLon(Math.Clamp(location.Lat, -85.0, 85.0), NormalizeLon(location.Lon));
    }

    private static Point ClampToWorld(Point pixel, int zoom, int tileSize)
    {
        double world = (double)tileSize * (1L << zoom);
        return new Point(
            Math.Clamp(pixel.X, 0, world - 0.001),
            Math.Clamp(pixel.Y, 0, world - 0.001));
    }

    private static double NormalizeLon(double longitude)
    {
        if (double.IsNaN(longitude) || double.IsInfinity(longitude))
        {
            return 0;
        }

        double lon = (longitude + 180.0) % 360.0;
        if (lon < 0)
        {
            lon += 360.0;
        }

        return lon - 180.0;
    }

    private int HitAircraft(Point position)
    {
        for (int i = _aircraftHits.Count - 1; i >= 0; i--)
        {
            Point delta = _aircraftHits[i].Screen - position;
            if (Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y) <= 12)
            {
                return i;
            }
        }

        return -1;
    }

    private static int HitList(Point position, List<(Point Screen, Aircraft Aircraft)> hits, double radius)
    {
        for (int i = hits.Count - 1; i >= 0; i--)
        {
            Point screen = hits[i].Screen;
            double dx = position.X - screen.X;
            double dy = position.Y - screen.Y;
            if (dx * dx + dy * dy <= radius * radius)
            {
                return i;
            }
        }

        return -1;
    }

    private int HitPoint(Point position)
    {
        for (int i = _pointHits.Count - 1; i >= 0; i--)
        {
            Point delta = _pointHits[i].Screen - position;
            if (Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y) <= 13)
            {
                return i;
            }
        }

        return -1;
    }

    private int HitQuake(Point position)
    {
        for (int i = _quakeHits.Count - 1; i >= 0; i--)
        {
            Point delta = _quakeHits[i].Screen - position;
            if (Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y) <= 16)
            {
                return i;
            }
        }

        return -1;
    }

    private int HitCamera(Point position)
    {
        for (int i = _cameraHits.Count - 1; i >= 0; i--)
        {
            Point delta = _cameraHits[i].Screen - position;
            if (Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y) <= 10)
            {
                return i;
            }
        }

        return -1;
    }

    private int HitWorldEvent(Point position)
    {
        for (int i = _eventHits.Count - 1; i >= 0; i--)
        {
            Point delta = _eventHits[i].Screen - position;
            if (Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y) <= 14)
            {
                return i;
            }
        }

        return -1;
    }

    private int HitSatellite(Point position)
    {
        for (int i = _satelliteHits.Count - 1; i >= 0; i--)
        {
            Point delta = _satelliteHits[i].Screen - position;
            if (Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y) <= 13)
            {
                return i;
            }
        }

        return -1;
    }

    private int HitPhoto(Point position)
    {
        for (int i = _photoHits.Count - 1; i >= 0; i--)
        {
            Point delta = _photoHits[i].Screen - position;
            if (Math.Sqrt(delta.X * delta.X + delta.Y * delta.Y) <= 11)
            {
                return i;
            }
        }

        return -1;
    }

    private IEnumerable<(int X, int Y)> VisibleTileIndices()
    {
        if (Bounds.Width < 1 || Bounds.Height < 1)
        {
            yield break;
        }

        int tileSize = _provider.TileSize;
        Point center = _provider.Projection.Project(_centerLat, _centerLon, _zoom, tileSize);
        int count = TileMath.TileCount(_zoom);

        int firstX = (int)Math.Floor((center.X - Bounds.Width / 2) / tileSize);
        int lastX = (int)Math.Floor((center.X + Bounds.Width / 2) / tileSize);
        int firstY = (int)Math.Floor((center.Y - Bounds.Height / 2) / tileSize);
        int lastY = (int)Math.Floor((center.Y + Bounds.Height / 2) / tileSize);

        for (int x = Math.Max(0, firstX); x <= Math.Min(count - 1, lastX); x++)
        {
            for (int y = Math.Max(0, firstY); y <= Math.Min(count - 1, lastY); y++)
            {
                yield return (x, y);
            }
        }
    }

    private static IBrush Brush(string hex) => new SolidColorBrush(Color.Parse(hex));
}
