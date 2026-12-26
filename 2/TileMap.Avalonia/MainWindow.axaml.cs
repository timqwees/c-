using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using Avalonia.Media.Imaging;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using TileMapAvalonia.Dialogs;
using TileMapAvalonia.Map;

namespace TileMapAvalonia;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly TileCache _cache;
    private readonly TileLoader _loader;
    private readonly HttpClient _http;
    private readonly DispatcherTimer _statusTimer;
    private readonly DispatcherTimer _liveTimer;
    private readonly DispatcherTimer _buildingsTimer;

    private bool _buildingsBusy;
    private string _buildingsKey = string.Empty;
    private bool _militaryOn;
    private bool _weatherOn;
    private readonly WeatherTileLayer _weatherLayer;
    private bool _weatherBusy;
    private bool _militaryBusy;
    private bool _closed;
    private Globe.GlobeServer? _globeServer;
    private readonly Dictionary<(double Lat, double Lon), object> _globeBuildingCache = new();
    private bool _helpVisible;
    private bool _statsBusy;
    private bool _aircraftOn;
    private bool _quakesOn;
    private bool _liveBusy;
    private bool _camerasOn;
    private bool _eventsOn;
    private bool _satellitesOn;
    private bool _firesOn;
    private Aircraft? _selectedAircraft;
    private bool _globeAircraftBusy;

    public MainWindow()
    {
        InitializeComponent();

        _settings = AppSettings.Load(AppPaths.SettingsFile);
        _http = TileLoader.CreateHttpClient();
        _weatherLayer = new WeatherTileLayer(_http, () => Map.InvalidateVisual());
        _cache = new TileCache(AppPaths.CacheDir, _settings.Cache);
        _loader = new TileLoader(_cache, _http, _settings.Cache.MaxParallelDownloads);

        Map.Attach(_loader);
        LoadAutosavedMap();
        Map.CursorMoved += OnCursorMoved;
        Map.ViewChanged += UpdateStatus;
        Map.ContentChanged += UpdateStatus;
        Map.ContentChanged += SaveAutosavedMap;
        Map.StatusMessage += message => HintText.Text = message;
        Map.ToolChanged += UpdateToolUi;
        Map.ViewChanged += OnMapViewChangedForBuildings;
        Map.PhotoActivated += OpenPhoto;
        Map.PointActivated += point =>
        {
            _selectedAircraft = null;
            FollowAircraftButton.IsVisible = false;
            SelectedTitleText.Text = point.Name;
            SelectedMetaText.Text =
                $"МЕТКА · {point.Lat:0.000000}, {point.Lon:0.000000}";
        };
        Map.AircraftActivated += aircraft =>
        {
            _selectedAircraft = aircraft;
            FollowAircraftButton.IsVisible = true;
            FollowAircraftButton.Content = Map.FollowedAircraft?.Icao == aircraft.Icao
                ? "ОСТАНОВИТЬ СЛЕДОВАНИЕ"
                : "СЛЕДОВАТЬ ЗА САМОЛЁТОМ";
            SelectedTitleText.Text = aircraft.Callsign;
            SelectedMetaText.Text =
                $"САМОЛЁТ · {aircraft.Lat:0.0000}, {aircraft.Lon:0.0000}\n" +
                $"Высота: {aircraft.AltitudeKm:0.0} км · курс {aircraft.Track:0}°\n" +
                $"Скорость: {aircraft.Velocity * 3.6:0} км/ч · " + (aircraft.OnGround ? "на земле" : "в воздухе");
        };
        Map.QuakeActivated += quake =>
        {
            _selectedAircraft = null;
            FollowAircraftButton.IsVisible = false;
            SelectedTitleText.Text = $"M{quake.Magnitude:0.0} · {quake.Place}";
            SelectedMetaText.Text = $"ЗЕМЛЕТРЯСЕНИЕ · {quake.Lat:0.0000}, {quake.Lon:0.0000}";
        };
        Map.CameraActivated += camera =>
        {
            _selectedAircraft = null;
            FollowAircraftButton.IsVisible = false;
            SelectedTitleText.Text = camera.Name;
            SelectedMetaText.Text = $"КАМЕРА · {camera.Lat:0.0000}, {camera.Lon:0.0000}";
            var window = new CameraWindow(camera);
            window.Show(this);
        };
        Map.WorldEventActivated += worldEvent =>
        {
            _selectedAircraft = null;
            FollowAircraftButton.IsVisible = false;
            SelectedTitleText.Text = worldEvent.Title;
            SelectedMetaText.Text =
                $"{worldEvent.Category} · {worldEvent.Lat:0.0000}, {worldEvent.Lon:0.0000}\nОбновлено: {worldEvent.Date}";
        };
        Map.SatelliteActivated += satellite =>
        {
            _selectedAircraft = null;
            FollowAircraftButton.IsVisible = false;
            SelectedTitleText.Text = satellite.Name;
            SelectedMetaText.Text =
                $"NORAD: {satellite.Id} · приблизительная орбита\nВысота: {satellite.AltitudeKm:0} км\n" +
                $"Наклонение: {satellite.Inclination:0.0}°\n{satellite.Lat:0.0000}, {satellite.Lon:0.0000}";
        };

        ProviderBox.ItemsSource = TileProviders.All;
        TileProvider startupProvider = TileProviders.GetOrDefault(_settings.LastProviderId);
        ProviderBox.SelectedItem = startupProvider;
        Map.SetProvider(startupProvider);
        Map.SetView(_settings.CenterLat, _settings.CenterLon, _settings.Zoom);
        ResetLiveLayersFor2D();

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _statusTimer.Tick += async (_, _) => await RefreshCacheStatusAsync();
        _statusTimer.Start();

        _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _liveTimer.Tick += async (_, _) =>
        {
            if (_aircraftOn)
            {
                await RefreshAircraftAsync();
            }

            if (_quakesOn)
            {
                await RefreshQuakesAsync();
            }

            if (_eventsOn)
            {
                await RefreshWorldEventsAsync();
            }

            if (_satellitesOn)
            {
                await RefreshSatellitesAsync();
            }

            if (_firesOn)
            {
                await RefreshFiresAsync();
            }
            if (_militaryOn) await RefreshMilitaryAsync();
            if (_weatherOn) await RefreshWeatherAsync();
        };

        _buildingsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _buildingsTimer.Tick += async (_, _) =>
        {
            _buildingsTimer.Stop();
            await RefreshBuildingsAsync();
        };

        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        Opened += async (_, _) =>
        {
            Console.WriteLine("Window opened");
            Console.WriteLine("Args: " + string.Join(" | ", Environment.GetCommandLineArgs()));
            Map.Focus();
            UpdateStatus();
            await RefreshCacheStatusAsync();
            if (Environment.GetCommandLineArgs().Contains("--globe"))
            {
                _globeServer ??= new Globe.GlobeServer(Map.CreateGlobeSnapshot, LoadGlobeBuildingsAsync,
                    async (minLat, minLon, maxLat, maxLon) =>
                    {
                        bool wholeWorld = minLat <= -89.9 && maxLat >= 89.9 &&
                                          minLon <= -179.9 && maxLon >= 179.9;
                        if (!wholeWorld)
                        {
                            double centerLat = (minLat + maxLat) / 2.0;
                            double centerLon = (minLon + maxLon) / 2.0;
                            int zoom = Math.Clamp(
                                (int)Math.Round(Math.Log2(360.0 / Math.Max(0.01, maxLon - minLon))),
                                1, 18);
                            Map.SetView(centerLat, centerLon, zoom);
                        }
                        if (!_aircraftOn)
                        {
                            return;
                        }
                        List<Aircraft> aircraft = await LiveLayers.GetAircraftAsync(_http,
                            wholeWorld ? -90 : minLat, wholeWorld ? -180 : minLon,
                            wholeWorld ? 90 : maxLat, wholeWorld ? 180 : maxLon);
                        await Dispatcher.UIThread.InvokeAsync(() => Map.SetAircraft(aircraft));
                    },
                    async () => await Dispatcher.UIThread.InvokeAsync(() => Map.ClearAnnotations()),
                    () => RefreshAircraftForGlobeAsync(),
                    () => RefreshAircraftForGlobeAsync(true),
                    RefreshGlobeLayerAsync,
                    GetGlobeWeatherRadarAsync);
                Console.WriteLine("3D: " + _globeServer.Url);
            }
            if (Environment.GetCommandLineArgs().Contains("--overview"))
            {
                Console.WriteLine("Loading overview...");
                await LoadOverviewAsync();
            }
            else
            {
                Console.WriteLine("No --overview flag found");
            }
            if (Environment.GetCommandLineArgs().Contains("--open-globe"))
            {
                Console.WriteLine("Opening embedded globe...");
                Globe_Click(this, new RoutedEventArgs());
            }
        };
        Closing += OnClosing;

        _ = _cache.EnforceLimitAsync();
    }

    /// <summary>
    /// Чистый старт 2D-карты: live-слои включаются только явным кликом.
    /// Кнопка «Обзор планеты» остаётся отдельным режимом массовой загрузки.
    /// </summary>
    private void ResetLiveLayersFor2D()
    {
        _aircraftOn = false;
        _militaryOn = false;
        _weatherOn = false;
        _quakesOn = false;
        _camerasOn = false;
        _eventsOn = false;
        _satellitesOn = false;
        _firesOn = false;

        Map.SetAircraft(Array.Empty<Aircraft>());
        Map.SetMilitaryAircraft(Array.Empty<Aircraft>());
        Map.SetQuakes(Array.Empty<Quake>());
        Map.SetCameras(Array.Empty<TrafficCamera>());
        Map.SetWorldEvents(Array.Empty<WorldEvent>());
        Map.SetSatellites(Array.Empty<Satellite>());
        Map.SetFires(Array.Empty<WorldEvent>());
        Map.SetBuildings(Array.Empty<LiveLayers.Building>());
        Map.SetWeatherOverlay(null, false);
    }

    private void SaveAutosavedMap()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(AppPaths.AutoDocumentFile, DocumentJson.Serialize(Map.ExportDocument()));
        }
        catch (Exception ex)
        {
            Console.WriteLine("Autosave map failed: " + ex.Message);
        }
    }

    private void LoadAutosavedMap()
    {
        try
        {
            if (File.Exists(AppPaths.AutoDocumentFile))
                Map.ImportDocument(DocumentJson.Deserialize(File.ReadAllText(AppPaths.AutoDocumentFile)));
        }
        catch (Exception ex)
        {
            Console.WriteLine("Load autosaved map failed: " + ex.Message);
        }
    }

    // ------------------------------------------------------------ меню и кнопки

    private void ProviderBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ProviderBox.SelectedItem is not TileProvider provider)
        {
            return;
        }

        if (!string.Equals(Map.Provider.Id, provider.Id, StringComparison.Ordinal))
        {
            Map.SetProvider(provider);
        }

        _settings.LastProviderId = provider.Id;
        Title = $"QTV // GOD'S EYE — {provider.Name}";
        ZoomText.Text = "z" + Map.Zoom;
    }

    private void ZoomIn_Click(object? sender, RoutedEventArgs e)
    {
        Map.ZoomBy(1);
        Map.Focus();
    }

    private void ZoomOut_Click(object? sender, RoutedEventArgs e)
    {
        Map.ZoomBy(-1);
        Map.Focus();
    }

    /// <summary>Кнопка инструмента работает как переключатель: повторное нажатие выключает инструмент.</summary>
    private void ToggleTool(MapTool tool)
    {
        Map.SetTool(Map.Tool == tool ? MapTool.Pan : tool);
        Map.Focus();
    }

    private void PanMode_Click(object? sender, RoutedEventArgs e)
    {
        Map.SetTool(MapTool.Pan);
        Map.Focus();
    }

    private void PointMode_Click(object? sender, RoutedEventArgs e) => ToggleTool(MapTool.Point);

    private void LineMode_Click(object? sender, RoutedEventArgs e) => ToggleTool(MapTool.Line);

    private void AreaMode_Click(object? sender, RoutedEventArgs e) => ToggleTool(MapTool.Area);

    private void Mode3D_Click(object? sender, RoutedEventArgs e) => Toggle3D();

    private void Globe_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            _globeServer ??= new Globe.GlobeServer(Map.CreateGlobeSnapshot, LoadGlobeBuildingsAsync,
                    async (minLat, minLon, maxLat, maxLon) =>
                    {
                        bool wholeWorld = minLat <= -89.9 && maxLat >= 89.9 &&
                                      minLon <= -179.9 && maxLon >= 179.9;
                    if (!wholeWorld)
                    {
                        double centerLat = (minLat + maxLat) / 2.0;
                        double centerLon = (minLon + maxLon) / 2.0;
                        int zoom = Math.Clamp(
                            (int)Math.Round(Math.Log2(360.0 / Math.Max(0.01, maxLon - minLon))),
                            1, 18);
                            Map.SetView(centerLat, centerLon, zoom);
                        }
                        if (!_aircraftOn)
                        {
                            return;
                        }
                        List<Aircraft> aircraft = await LiveLayers.GetAircraftAsync(_http,
                        wholeWorld ? -90 : minLat, wholeWorld ? -180 : minLon,
                        wholeWorld ? 90 : maxLat, wholeWorld ? 180 : maxLon);
                    await Dispatcher.UIThread.InvokeAsync(() => Map.SetAircraft(aircraft));
                },
                async () => await Dispatcher.UIThread.InvokeAsync(() => Map.ClearAnnotations()),
                () => RefreshAircraftForGlobeAsync(),
                () => RefreshAircraftForGlobeAsync(true),
                RefreshGlobeLayerAsync,
                GetGlobeWeatherRadarAsync);
            var globeWindow = new GlobeWindow(_globeServer.Url);
            globeWindow.Show(this);
            HintText.Text = "3D-глобус открыт · слои выключены до ручного включения.";
        }
        catch (Exception ex)
        {
            Console.WriteLine("Globe WebView failed: " + ex);
            HintText.Text = "Не удалось открыть встроенный WebView: " + ex.Message;
        }
    }

    private async Task<object> LoadGlobeBuildingsAsync(double lat, double lon)
    {
        // Вызывается сервером последовательно под семафором: область всегда ограничена ~1 км.
        var key = (Math.Round(lat, 3), Math.Round(lon, 3));
        if (_globeBuildingCache.TryGetValue(key, out object? cached)) return cached;
        double dLon = 0.004 / Math.Max(0.25, Math.Cos(lat * Math.PI / 180));
        object result = await LiveLayers.GetBuildingsAsync(_http,
            Math.Max(-85, lat - 0.004), Math.Max(-180, lon - dLon),
            Math.Min(85, lat + 0.004), Math.Min(180, lon + dLon));
        if (_globeBuildingCache.Count >= 12) _globeBuildingCache.Clear();
        _globeBuildingCache[key] = result;
        return result;
    }

    private async Task RefreshAircraftForGlobeAsync(bool global = false)
    {
        if (_globeAircraftBusy) return;
        _globeAircraftBusy = true;
        try
        {
            var (minLat, minLon, maxLat, maxLon) = global
                ? (-90d, -180d, 90d, 180d)
                : Map.GetViewBounds();
            Console.WriteLine($"Globe aircraft request: {minLat:F4},{minLon:F4} – {maxLat:F4},{maxLon:F4}");
            List<Aircraft> aircraft = await LiveLayers.GetAircraftAsync(
                _http, minLat, minLon, maxLat, maxLon);
            await Dispatcher.UIThread.InvokeAsync(() => Map.SetAircraft(aircraft));
            await Dispatcher.UIThread.InvokeAsync(() =>
                HintText.Text = $"Самолётов загружено: {aircraft.Count} · live ADS-B / Flightradar24");
        }
        catch (Exception ex)
        {
            Console.WriteLine("Globe aircraft request failed: " + ex.Message);
            await Dispatcher.UIThread.InvokeAsync(() =>
                HintText.Text = "Самолёты: источники временно недоступны (" + ex.Message + ")");
        }
        finally
        {
            _globeAircraftBusy = false;
        }
    }

    private async Task RefreshGlobeLayerAsync(string layer)
    {
        try
        {
            switch (layer.ToLowerInvariant())
            {
                case "quakes":
                    List<Quake> quakes = await LiveLayers.GetQuakesAsync(_http);
                    await Dispatcher.UIThread.InvokeAsync(() => Map.SetQuakes(quakes));
                    break;
                case "events":
                    List<WorldEvent> events = await LiveLayers.GetWorldEventsAsync(_http);
                    await Dispatcher.UIThread.InvokeAsync(() => Map.SetWorldEvents(events));
                    break;
                case "fires":
                    List<WorldEvent> fires = await LiveLayers.GetFiresAsync(_http);
                    await Dispatcher.UIThread.InvokeAsync(() => Map.SetFires(fires));
                    break;
                case "satellites":
                    List<Satellite> satellites = await LiveLayers.GetSatellitesAsync(_http);
                    await Dispatcher.UIThread.InvokeAsync(() => Map.SetSatellites(satellites));
                    break;
                case "military":
                    var bounds = Map.GetViewBounds();
                    List<Aircraft> military = await LiveLayers.GetMilitaryAircraftAsync(
                        _http, bounds.MinLat, bounds.MinLon, bounds.MaxLat, bounds.MaxLon);
                    await Dispatcher.UIThread.InvokeAsync(() => Map.SetMilitaryAircraft(military));
                    break;
                case "cameras":
                    List<TrafficCamera> cameras = await LiveLayers.GetPublicCamerasAsync(_http);
                    await Dispatcher.UIThread.InvokeAsync(() => Map.SetCameras(cameras));
                    break;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Globe layer '{layer}' failed: {ex.Message}");
        }
    }

    private async Task<object?> GetGlobeWeatherRadarAsync()
    {
        LiveLayers.WeatherRadar? frame = await LiveLayers.GetWeatherRadarAsync(_http);
        return frame == null
            ? null
            : new { host = frame.Host, path = frame.Path, time = frame.Time };
    }

    private async void Overview_Click(object? sender, RoutedEventArgs e) => await LoadOverviewAsync();

    private async Task LoadOverviewAsync()
    {
        Console.WriteLine("LoadOverviewAsync started");
        if (!OverviewButton.IsEnabled) return;
        OverviewButton.IsEnabled = false;
        _liveBusy = false;
        try
        {
            Map.SetTool(MapTool.Pan);
            Map.SetView(50, 10, 4);
            _aircraftOn = _quakesOn = _eventsOn = _satellitesOn = _militaryOn = _firesOn = true;
            _camerasOn = true;
            QuakesButton.Content = "◉  ЗЕМЛЕТРЯСЕНИЯ ✓";
            EventsButton.Content = "✦  СОБЫТИЯ МИРА ✓";
            SatellitesButton.Content = "✧  СПУТНИКИ ✓";
            MilitaryButton.Content = "ВОЕННЫЕ БОРТА · ВКЛ";
            CamerasButton.Content = "▣  КАМЕРЫ ✓";
            foreach (Button button in new[] { QuakesButton, EventsButton, SatellitesButton, MilitaryButton })
                button.Classes.Set("active", true);
            await RefreshQuakesAsync();
            if (_closed) return;
            await RefreshWorldEventsAsync();
            if (_closed) return;
            await RefreshFiresAsync();
            if (_closed) return;
            // Слои грузятся параллельно: сеть не зависит друг от друга,
            // а пока CelesTrak может быть недоступен, не ждём его окончательно.
            var satTask = LoadSatellitesWithFallbackAsync();
            var milTask = RefreshMilitaryAsync();
            var airTask = RefreshAircraftAsync();
            var eventsTask = RefreshWorldEventsAsync();
            var firesTask = RefreshFiresAsync();
            _ = RefreshCamerasAsync();
            if (_closed) return;

            // Локальный резерв появляется сразу, до сетевого ответа.
            await Task.WhenAny(satTask, Task.Delay(30000));
            if (_closed) return;
            if (satTask.Status == TaskStatus.RanToCompletion)
            {
                var earlySatellites = await satTask;
                if (earlySatellites.Count > 0)
                {
                    await Dispatcher.UIThread.InvokeAsync(() => Map.SetSatellites(earlySatellites));
                    HintText.Text = $"Спутники: {earlySatellites.Count} · резервные орбиты · CelesTrak обновит позже";
                }
            }

            System.IO.File.AppendAllText("/tmp/overview-debug.txt", "all done\\n");
            UpdateLiveTimer();
        }
        finally { OverviewButton.IsEnabled = true; }
    }

    private void Toggle3D()
    {
        if (Map.IsTilted)
        {
            Map.SetPitch(0);
            HintText.Text = "3D-наклон выключен · вид сверху";
        }
        else
        {
            Map.SetPitch(55);
            HintText.Text = "Наклон 2D-карты включён · полноценная 3D-сцена — кнопка «Открыть 3D-глобус»";
        }

        Update3DUi();
        if (Map.IsTilted)
        {
            _buildingsTimer.Stop();
            _buildingsTimer.Start();
        }

        Map.Focus();
    }

    private void OnMapViewChangedForBuildings()
    {
        if (!Map.IsTilted)
        {
            return;
        }

        // Перезапрашиваем здания после остановки карты, а не на каждый кадр перетаскивания.
        _buildingsTimer.Stop();
        _buildingsTimer.Start();
    }

    private async Task RefreshBuildingsAsync()
    {
        if (_buildingsBusy || !Map.IsTilted)
        {
            return;
        }

        if (Map.Zoom < 13)
        {
            HintText.Text = "3D-здания: приблизьте карту до z13+, чтобы подгрузить дома (OpenStreetMap)";
            return;
        }

        int zoom = Map.Zoom;
        double latDelta = zoom >= 16 ? 0.0022 : zoom == 15 ? 0.0045 : zoom == 14 ? 0.009 : 0.018;
        double lonDelta = latDelta / Math.Max(0.25, Math.Cos(Map.CenterLat * Math.PI / 180.0));
        double minLat = Map.CenterLat - latDelta;
        double maxLat = Map.CenterLat + latDelta;
        double minLon = Map.CenterLon - lonDelta;
        double maxLon = Map.CenterLon + lonDelta;
        string key = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{zoom}|{minLat:0.000}|{minLon:0.000}|{maxLat:0.000}|{maxLon:0.000}");
        if (key == _buildingsKey)
        {
            return;
        }

        _buildingsBusy = true;
        HintText.Text = "3D-здания: загружаю контуры домов из OpenStreetMap (Overpass)…";
        try
        {
            List<LiveLayers.Building> buildings = await LiveLayers.GetBuildingsAsync(_http, minLat, minLon, maxLat, maxLon);
            if (_closed) return;
            if (buildings.Count > 0)
            {
                _buildingsKey = key;
                Map.SetBuildings(buildings);
                HintText.Text = $"3D-здания: {buildings.Count} · OpenStreetMap / Overpass · наклон {Map.PitchDegrees:0}°";
            }
            else
            {
                HintText.Text = "3D-здания: в этой области OSM-контуров не найдено";
            }
        }
        catch (Exception ex)
        {
            HintText.Text = "3D-здания недоступны (Overpass): " + ex.Message;
        }
        finally
        {
            _buildingsBusy = false;
        }
    }

    private void TiltUp_Click(object? sender, RoutedEventArgs e)
    {
        Map.SetPitch(Map.PitchDegrees + 10);
        Update3DUi();
        HintText.Text = $"3D-наклон: {Map.PitchDegrees:0}°";
        Map.Focus();
    }

    private void TiltDown_Click(object? sender, RoutedEventArgs e)
    {
        Map.SetPitch(Map.PitchDegrees - 10);
        Update3DUi();
        HintText.Text = Map.IsTilted ? $"3D-наклон: {Map.PitchDegrees:0}°" : "3D-наклон выключен · вид сверху";
        Map.Focus();
    }

    private void Update3DUi()
    {
        bool tilted = Map.IsTilted;
        Mode3DButton.Classes.Set("active", tilted);
        Mode3DButton.Content = tilted
            ? $"▣  3D-НАКЛОН: {Map.PitchDegrees:0}°  —  ВКЛЮЧЕНО (нажмите, чтобы выключить)"
            : "▣  3D-НАКЛОН КАРТЫ  [3]";
    }

    private void UpdateToolUi()
    {
        Update3DUi();
        MapTool tool = Map.Tool;
        SelectButton.Classes.Set("active", tool == MapTool.Pan);
        PointButton.Classes.Set("active", tool == MapTool.Point);
        LineButton.Classes.Set("active", tool == MapTool.Line);
        AreaButton.Classes.Set("active", tool == MapTool.Area);
        PointButton.Content = tool == MapTool.Point ? "＋  МЕТКА — ВКЛЮЧЕНО (нажмите, чтобы выключить)" : "＋  ПОСТАВИТЬ МЕТКУ  [P]";
        LineButton.Content = tool == MapTool.Line ? "／  ЛИНИЯ — ВКЛЮЧЕНО (нажмите, чтобы выключить)" : "／  ЛИНИЯ  [L]";
        AreaButton.Content = tool == MapTool.Area ? "◇  ОБЛАСТЬ — ВКЛЮЧЕНО (нажмите, чтобы выключить)" : "◇  ОБЛАСТЬ  [A]";
    }

    private void UpdateSensorUi(SensorMode mode)
    {
        RgbButton.Classes.Set("active", mode == SensorMode.Normal);
        NvgButton.Classes.Set("active", mode == SensorMode.NightVision);
        FlirButton.Classes.Set("active", mode == SensorMode.Flir);
        CrtButton.Classes.Set("active", mode == SensorMode.Crt);
    }

    private void Clear_Click(object? sender, RoutedEventArgs e)
    {
        Map.ClearAll();
        HintText.Text = "Карта очищена.";
        Map.Focus();
    }

    private void NormalMode_Click(object? sender, RoutedEventArgs e) => SetSensor(SensorMode.Normal, "RGB");

    private void NightVisionMode_Click(object? sender, RoutedEventArgs e) => SetSensor(SensorMode.NightVision, "NVG");

    private void FlirMode_Click(object? sender, RoutedEventArgs e) => SetSensor(SensorMode.Flir, "FLIR");

    private void CrtMode_Click(object? sender, RoutedEventArgs e) => SetSensor(SensorMode.Crt, "CRT");

    private void SetSensor(SensorMode mode, string label)
    {
        Map.SetSensorMode(mode);
        UpdateSensorUi(mode);
        HintText.Text = "Режим сенсора: " + label;
        Map.Focus();
    }

    private void FollowAircraft_Click(object? sender, RoutedEventArgs e)
    {
        if (_selectedAircraft == null)
        {
            return;
        }

        if (Map.FollowedAircraft?.Icao == _selectedAircraft.Icao)
        {
            Map.StopFollowingAircraft();
            FollowAircraftButton.Content = "СЛЕДОВАТЬ ЗА САМОЛЁТОМ";
        }
        else
        {
            Map.FollowAircraft(_selectedAircraft);
            FollowAircraftButton.Content = "ОСТАНОВИТЬ СЛЕДОВАНИЕ";
        }

        Map.Focus();
    }

    private void SearchBox_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Search_Click(sender, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private async void Search_Click(object? sender, RoutedEventArgs e)
    {
        string query = SearchBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(query))
        {
            return;
        }

        if (TryParseCoordinates(query, out double lat, out double lon))
        {
            Map.SetView(lat, lon, Math.Max(Map.Zoom, 13));
            HintText.Text = $"Координаты · {lat:0.000000}, {lon:0.000000}";
            Map.Focus();
            return;
        }

        HintText.Text = "Ищу место через открытый геокодер…";
        try
        {
            using var searchRequest = new HttpRequestMessage(HttpMethod.Get,
                "https://nominatim.openstreetmap.org/search?format=json&limit=1&q=" +
                Uri.EscapeDataString(query));
            searchRequest.Headers.TryAddWithoutValidation("User-Agent",
                "QTV-GodsEye/0.2 (educational project)");
            // Наш общий HttpClient задан для картинок тайлов; для геокодера нужен JSON.
            searchRequest.Headers.TryAddWithoutValidation("Accept", "application/json");
            using HttpResponseMessage response = await _http.SendAsync(searchRequest);
            response.EnsureSuccessStatusCode();
            using JsonDocument document = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync());
            JsonElement first = document.RootElement.ValueKind == JsonValueKind.Array &&
                                document.RootElement.GetArrayLength() > 0
                ? document.RootElement.EnumerateArray().First()
                : default;
            if (first.ValueKind == JsonValueKind.Undefined ||
                !double.TryParse(first.GetProperty("lat").GetString(),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out lat) ||
                !double.TryParse(first.GetProperty("lon").GetString(),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out lon))
            {
                HintText.Text = "Место не найдено.";
                return;
            }

            Map.SetView(lat, lon, Math.Max(Map.Zoom, 13));
            string display = first.TryGetProperty("display_name", out JsonElement name)
                ? name.GetString() ?? query
                : query;
            HintText.Text = $"Найдено · {display}";
            Map.Focus();
        }
        catch (Exception ex)
        {
            HintText.Text = "Поиск недоступен: " + ex.Message;
        }
    }

    private static bool TryParseCoordinates(string value, out double lat, out double lon)
    {
        lat = lon = 0;
        string[] parts = value.Split(new[] { ',', ';', ' ' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length >= 2 &&
               double.TryParse(parts[0], System.Globalization.NumberStyles.Float,
                   System.Globalization.CultureInfo.InvariantCulture, out lat) &&
               double.TryParse(parts[1], System.Globalization.NumberStyles.Float,
                   System.Globalization.CultureInfo.InvariantCulture, out lon) &&
               lat is >= -90 and <= 90 && lon is >= -180 and <= 180;
    }

    private void Undo_Click(object? sender, RoutedEventArgs e)
    {
        Map.Undo();
        Map.Focus();
    }

    private void Help_Click(object? sender, RoutedEventArgs e) => ToggleHelp();

    private void ToggleHelp()
    {
        _helpVisible = !_helpVisible;
        HelpPanel.IsVisible = _helpVisible;
        if (_helpVisible)
        {
            HintText.Text = "Справка открыта. F1 или Esc — закрыть.";
        }
    }

    private async void Save_Click(object? sender, RoutedEventArgs e) => await SaveDocumentAsync();

    private async void Open_Click(object? sender, RoutedEventArgs e) => await OpenDocumentAsync();

    private async Task SaveDocumentAsync()
    {
        try
        {
            IStorageFile? file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Сохранить карту",
                SuggestedFileName = "map.tilemap.json",
                DefaultExtension = "json",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("Карта TileMap")
                    {
                        Patterns = new[] { "*.tilemap.json", "*.json" }
                    }
                }
            });

            if (file == null)
            {
                return;
            }

            await using Stream stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream);
            await writer.WriteAsync(DocumentJson.Serialize(Map.ExportDocument()));
            HintText.Text = "Сохранено: " + file.Path.LocalPath;
        }
        catch (Exception ex)
        {
            await MessageDialog.ShowInfoAsync(this, "Ошибка", "Не удалось сохранить файл:\n" + ex.Message);
        }
    }

    private async Task OpenDocumentAsync()
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Открыть карту",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Карта TileMap")
                    {
                        Patterns = new[] { "*.tilemap.json", "*.json" }
                    }
                }
            });

            if (files.Count == 0)
            {
                return;
            }

            await using Stream stream = await files[0].OpenReadAsync();
            using var reader = new StreamReader(stream);
            string json = await reader.ReadToEndAsync();
            MapDocument document = DocumentJson.Deserialize(json);

            if (document.View != null)
            {
                TileProvider? provider = TileProviders.All.FirstOrDefault(
                    p => string.Equals(p.Id, document.View.ProviderId, StringComparison.OrdinalIgnoreCase));
                if (provider != null)
                {
                    ProviderBox.SelectedItem = provider;
                }
            }

            Map.ImportDocument(document);
            UpdateStatus();
            HintText.Text = $"Загружено: {Map.Points.Count} меток, {Map.Lines.Count} линий, {Map.Areas.Count} областей";
        }
        catch (Exception ex)
        {
            await MessageDialog.ShowInfoAsync(this, "Ошибка", "Не удалось открыть файл:\n" + ex.Message);
        }
    }

    private async void AddPhotos_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Фотографии с GPS-координатами",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Изображения")
                {
                    Patterns = new[] { "*.jpg", "*.jpeg", "*.jfif", "*.tif", "*.tiff", "*.png", "*.heic" }
                },
                FilePickerFileTypes.All
            }
        });

        if (files.Count == 0)
        {
            return;
        }

        int added = 0;
        int skipped = 0;
        LatLon? first = null;
        string? lastPath = null;

        foreach (IStorageFile file in files)
        {
            string path = file.Path.LocalPath;
            lastPath = path;
            LatLon? location = PhotoGeo.TryRead(path);
            if (location == null)
            {
                skipped++;
                continue;
            }

            Map.AddPhoto(location.Value.Lat, location.Value.Lon, path);
            first ??= location;
            added++;
        }

        if (added > 0 && first != null)
        {
            Map.SetView(first.Value.Lat, first.Value.Lon, Math.Max(Map.Zoom, 15));
        }
        else if (lastPath != null)
        {
            HintText.Text = "В выбранных файлах не найдено GPS-координат.";
        }

        Map.Focus();
        UpdateStatus();
        await RefreshCacheStatusAsync();

        await MessageDialog.ShowInfoAsync(this, "Фотографии",
            $"Добавлено фотографий: {added}.\nБез GPS-координат (или формат не поддерживается): {skipped}.");
    }

    private void OpenPhoto(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                HintText.Text = "Файл не найден: " + path;
                return;
            }

            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            HintText.Text = "Не удалось открыть фото: " + ex.Message;
        }
    }

    private async void MyLocation_Click(object? sender, RoutedEventArgs e)
    {
        HintText.Text = "Определяю местоположение по IP…";
        try
        {
            var location = await LiveLayers.GetMyLocationAsync(_http);
            if (location == null)
            {
                HintText.Text = "Не удалось определить местоположение.";
                await MessageDialog.ShowInfoAsync(this, "Я здесь",
                    "Сервис геолокации не ответил. Проверьте интернет и попробуйте ещё раз.");
                return;
            }

            (LatLon point, string city) = location.Value;
            Map.SetMyLocation(point);
            Map.SetView(point.Lat, point.Lon, Math.Max(Map.Zoom, 12));

            string where = string.IsNullOrWhiteSpace(city) ? "ваш регион" : city;
            HintText.Text = $"Вы здесь (по IP): {where} · {point.Lat:0.0000}, {point.Lon:0.0000}. " +
                            "Точность — город: при VPN или мобильном интернете может ошибаться.";
        }
        catch (Exception ex)
        {
            HintText.Text = "Ошибка геолокации: " + ex.Message;
        }
    }

    private async void Aircraft_Click(object? sender, RoutedEventArgs e)
    {
        _aircraftOn = !_aircraftOn;
        AircraftButton.Content = _aircraftOn ? "✈  САМОЛЁТЫ ✓" : "✈  САМОЛЁТЫ";

        if (!_aircraftOn)
        {
            Map.SetAircraft(Array.Empty<Aircraft>());
            UpdateLiveTimer();
            HintText.Text = "Слой самолётов выключен.";
            return;
        }

        _liveTimer.Start();
        await RefreshAircraftAsync();
    }

    private async Task RefreshAircraftAsync()
    {
        _liveBusy = true;
        try
        {
            // Даем UI шанс обновить границы после SetView
            await Task.Yield();
            var (minLat, minLon, maxLat, maxLon) = Map.GetViewBounds();
            Console.WriteLine($"RefreshAircraftAsync bounds: {minLat:F4},{minLon:F4} – {maxLat:F4},{maxLon:F4}");
            List<Aircraft> aircraft = await LiveLayers.GetAircraftAsync(_http, minLat, minLon, maxLat, maxLon);
            Console.WriteLine($"RefreshAircraftAsync: found {aircraft.Count} aircraft");
            await Dispatcher.UIThread.InvokeAsync(() => Map.SetAircraft(aircraft));
            await Dispatcher.UIThread.InvokeAsync(() => HintText.Text = aircraft.Count == 0
                ? "В видимой области самолётов нет (данные OpenSky)."
                : $"Самолётов в кадре: {aircraft.Count}. Live ADS-B / Flightradar24.");
        }
        catch (Exception ex)
        {
            Console.WriteLine("RefreshAircraftAsync error: " + ex.GetType().Name + ": " + ex.Message);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                HintText.Text = "Самолёты: источник временно ограничен (429). Сохраняю последний успешный кадр.";
            });
        }
        finally
        {
            _liveBusy = false;
        }
    }

    private async Task RefreshCamerasAsync()
    {
        HintText.Text = "Загружаю публичные камеры…";
        try
        {
            List<TrafficCamera> cameras = await LiveLayers.GetPublicCamerasAsync(_http);
            await Dispatcher.UIThread.InvokeAsync(() => Map.SetCameras(cameras));
            await Dispatcher.UIThread.InvokeAsync(() => HintText.Text = cameras.Count == 0
                ? "Публичные камеры не найдены."
                : $"Камер: {cameras.Count} · GeoCam Россия/Москва, Caltrans, DriveBC, Singapore, Finland · live и снимки.");
        }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => HintText.Text = "Источники камер недоступны: " + ex.Message);
        }
    }

    private async void Cameras_Click(object? sender, RoutedEventArgs e)
    {
        _camerasOn = !_camerasOn;
        CamerasButton.Content = _camerasOn ? "▣  КАМЕРЫ ✓" : "▣  КАМЕРЫ";

        if (!_camerasOn)
        {
            Map.SetCameras(Array.Empty<TrafficCamera>());
            HintText.Text = "Слой камер выключен.";
            return;
        }

        await RefreshCamerasAsync();
    }

    private async void Quakes_Click(object? sender, RoutedEventArgs e)
    {
        _quakesOn = !_quakesOn;
        QuakesButton.Content = _quakesOn ? "◉  ЗЕМЛЕТРЯСЕНИЯ ✓" : "◉  ЗЕМЛЕТРЯСЕНИЯ";

        if (!_quakesOn)
        {
            Map.SetQuakes(Array.Empty<Quake>());
            UpdateLiveTimer();
            HintText.Text = "Слой землетрясений выключен.";
            return;
        }

        _liveTimer.Start();
        await RefreshQuakesAsync();
    }

    private async Task RefreshQuakesAsync()
    {
        _liveBusy = true;
        try
        {
            List<Quake> quakes = await LiveLayers.GetQuakesAsync(_http);
            Console.WriteLine($"RefreshQuakesAsync: found {quakes.Count} quakes");
            Map.SetQuakes(quakes);
            HintText.Text = quakes.Count == 0
                ? "За последние сутки землетрясений M2.5+ нет."
                : $"Землетрясения: {quakes.Count} · USGS · автообновление 60 с";
        }
        catch (Exception ex)
        {
            Console.WriteLine($"RefreshQuakesAsync error: {ex.Message}");
            HintText.Text = "USGS недоступен: " + ex.Message;
        }
        finally
        {
            _liveBusy = false;
        }
    }

    private async void Events_Click(object? sender, RoutedEventArgs e)
    {
        _eventsOn = !_eventsOn;
        EventsButton.Content = _eventsOn ? "✦  СОБЫТИЯ МИРА ✓" : "✦  СОБЫТИЯ МИРА";
        if (!_eventsOn)
        {
            Map.SetWorldEvents(Array.Empty<WorldEvent>());
            UpdateLiveTimer();
            HintText.Text = "Слой событий мира выключен.";
            return;
        }

        _liveTimer.Start();
        await RefreshWorldEventsAsync();
    }

    private async Task RefreshWorldEventsAsync()
    {
        _liveBusy = true;
        try
        {
            Console.WriteLine("RefreshWorldEventsAsync starting...");
            List<WorldEvent> events = await LiveLayers.GetWorldEventsAsync(_http);
            Console.WriteLine($"RefreshWorldEventsAsync: found {events.Count} events");
            await Dispatcher.UIThread.InvokeAsync(() => Map.SetWorldEvents(events));
            await Dispatcher.UIThread.InvokeAsync(() => HintText.Text = $"События мира: {events.Count} · NASA EONET · автообновление 60 с");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"RefreshWorldEventsAsync error: {ex.Message}");
            await Dispatcher.UIThread.InvokeAsync(() => HintText.Text = "NASA EONET недоступен: " + ex.Message);
        }
        finally
        {
            _liveBusy = false;
        }
    }

    private void UpdateLiveTimer()
    {
        if (_aircraftOn || _quakesOn || _eventsOn || _satellitesOn || _firesOn || _militaryOn || _weatherOn)
        {
            _liveTimer.Start();
        }
        else
        {
            _liveTimer.Stop();
        }
    }

    private async void Satellites_Click(object? sender, RoutedEventArgs e)
    {
        _satellitesOn = !_satellitesOn;
        SatellitesButton.Content = _satellitesOn ? "✧  СПУТНИКИ ✓" : "✧  СПУТНИКИ";
        if (!_satellitesOn)
        {
            Map.SetSatellites(Array.Empty<Satellite>());
            UpdateLiveTimer();
            HintText.Text = "Слой спутников выключен.";
            return;
        }

        UpdateLiveTimer();
        await RefreshSatellitesAsync();
    }

    private async Task<List<Satellite>> LoadSatellitesWithFallbackAsync()
    {
        try
        {
            Console.WriteLine("LoadSatellitesWithFallbackAsync starting...");
            List<Satellite> satellites = await LiveLayers.GetSatellitesAsync(_http);
            Console.WriteLine($"LoadSatellitesWithFallbackAsync: found {satellites.Count} satellites");
            return satellites;
        }
        catch (Exception ex)
        {
            Console.WriteLine("LoadSatellitesWithFallbackAsync error: " + ex.GetType().Name + ": " + ex.Message);
            return new List<Satellite>();
        }
    }

    private async Task RefreshSatellitesAsync()
    {
        _liveBusy = true;
        try
        {
            Console.WriteLine("RefreshSatellitesAsync starting...");
            List<Satellite> satellites = await LiveLayers.GetSatellitesAsync(_http);
            Console.WriteLine($"RefreshSatellitesAsync: found {satellites.Count} satellites");
            await Dispatcher.UIThread.InvokeAsync(() => Map.SetSatellites(satellites));
            await Dispatcher.UIThread.InvokeAsync(() => HintText.Text = $"Спутники: {satellites.Count} · орбитальные элементы CelesTrak · автообновление 60 с");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"RefreshSatellitesAsync error: {ex.GetType().Name}: {ex.Message}");
            await Dispatcher.UIThread.InvokeAsync(() => HintText.Text = "CelesTrak недоступен: " + ex.Message);
        }
        finally
        {
            _liveBusy = false;
        }
    }

    private async void Fires_Click(object? sender, RoutedEventArgs e)
    {
        _firesOn = !_firesOn;
        FiresButton.Content = _firesOn ? "▲  ПОЖАРЫ ✓" : "▲  ПОЖАРЫ";
        if (!_firesOn)
        {
            Map.SetFires(Array.Empty<WorldEvent>());
            UpdateLiveTimer();
            HintText.Text = "Слой пожаров выключен.";
            return;
        }

        UpdateLiveTimer();
        await RefreshFiresAsync();
    }

    private async Task RefreshFiresAsync()
    {
        _liveBusy = true;
        try
        {
            List<WorldEvent> fires = await LiveLayers.GetFiresAsync(_http);
            Map.SetFires(fires);
            string source = string.IsNullOrWhiteSpace(App.Config.Get("FIRMS_MAP_KEY"))
                ? "периметры NIFC WFIGS (США, без ключа; FIRMS_MAP_KEY — глобальные VIIRS)"
                : "NASA FIRMS VIIRS · резерв NIFC WFIGS";
            HintText.Text = $"Пожары: {fires.Count} · {source} · автообновление 60 с";
        }
        catch (Exception ex)
        {
            HintText.Text = "NASA FIRMS unavailable: " + ex.Message;
        }
        finally
        {
            _liveBusy = false;
        }
    }

    private async void Military_Click(object? sender, RoutedEventArgs e)
    {
        _militaryOn = !_militaryOn;
        MilitaryButton.Classes.Set("active", _militaryOn);
        MilitaryButton.Content = _militaryOn ? "ВОЕННЫЕ БОРТА · ВКЛ" : "ВОЕННЫЕ БОРТА · ADS-B";
        UpdateLiveTimer();
        if (_militaryOn) await RefreshMilitaryAsync();
        else Map.SetMilitaryAircraft(Array.Empty<Aircraft>());
    }

    private async Task RefreshMilitaryAsync()
    {
        if (_militaryBusy || _closed) return;
        _militaryBusy = true;
        try
        {
            await Task.Yield();
            var (minLat, minLon, maxLat, maxLon) = Map.GetViewBounds();
            Console.WriteLine($"RefreshMilitaryAsync bounds: {minLat:F4},{minLon:F4} – {maxLat:F4},{maxLon:F4}");
            List<Aircraft> contacts = await LiveLayers.GetMilitaryAircraftAsync(
                _http, minLat, minLon, maxLat, maxLon);
            Console.WriteLine($"RefreshMilitaryAsync: found {contacts.Count} military contacts");
            if (!_militaryOn || _closed) return;
            await Dispatcher.UIThread.InvokeAsync(() => Map.SetMilitaryAircraft(contacts));
            await Dispatcher.UIThread.InvokeAsync(() => HintText.Text = $"Военные борта в области: {contacts.Count} · adsb.lol · {DateTime.Now:HH:mm:ss} · покрытие ADS-B неполное");
        }
        catch (Exception ex)
        {
            Console.WriteLine("RefreshMilitaryAsync error: " + ex.GetType().Name + ": " + ex.Message);
            if (!_closed) await Dispatcher.UIThread.InvokeAsync(() => HintText.Text = "Военные борта: источник недоступен. Ранее загруженные позиции могут быть устаревшими.");
        }
        finally { _militaryBusy = false; }
    }

    private async void Weather_Click(object? sender, RoutedEventArgs e)
    {
        _weatherOn = !_weatherOn;
        WeatherButton.Classes.Set("active", _weatherOn);
        WeatherButton.Content = _weatherOn ? "ОСАДКИ · ВКЛ" : "ОСАДКИ · РАДАР";
        UpdateLiveTimer();
        Map.SetWeatherOverlay(_weatherLayer.TryGet, _weatherOn);
        if (_weatherOn) await RefreshWeatherAsync();
        else WeatherStatus.Text = "Радар выключен";
    }

    private async Task RefreshWeatherAsync()
    {
        if (_weatherBusy || _closed) return;
        _weatherBusy = true;
        WeatherStatus.Text = "Загружаю кадр радара…";
        try
        {
            LiveLayers.WeatherRadar? frame = await LiveLayers.GetWeatherRadarAsync(_http);
            if (_closed || !_weatherOn) return;
            if (frame == null) throw new InvalidDataException();
            _weatherLayer.SetFrame(frame);
            Map.SetWeatherOverlay(_weatherLayer.TryGet, true);
            DateTimeOffset time = DateTimeOffset.FromUnixTimeSeconds(frame.Time).ToLocalTime();
            WeatherStatus.Text = $"RainViewer · {time:dd.MM HH:mm} · синий → жёлтый → красный: интенсивность растёт. Пробелы могут означать отсутствие покрытия.";
        }
        catch (Exception)
        {
            if (!_closed && _weatherOn) WeatherStatus.Text = "RainViewer недоступен. Прежний кадр, если есть, может быть устаревшим.";
        }
        finally { _weatherBusy = false; }
    }

    private async void PowerUp_Click(object? sender, RoutedEventArgs e)
    {
        var window = new PowerUpWindow();
        bool saved = await window.ShowDialog<bool>(this);
        if (saved)
        {
            HintText.Text = "Ключи сохранены в локальный .env (только владелец, вне Git). Переключите слой, чтобы применить.";
        }

        Map.Focus();
    }

    private async void CacheSettings_Click(object? sender, RoutedEventArgs e)
    {
        var window = new CacheSettingsWindow(_cache);
        bool applied = await window.ShowDialog<bool>(this);

        if (applied)
        {
            _settings.Cache = _cache.Options;
            _settings.Save(AppPaths.SettingsFile);
            await RefreshCacheStatusAsync();
            Map.RefreshVisible();
        }

        Map.Focus();
    }

    private async void Preload_Click(object? sender, RoutedEventArgs e)
    {
        if (!_cache.Options.Enabled)
        {
            await MessageDialog.ShowInfoAsync(this, "Предзагрузка",
                "Кеширование выключено. Включите его в «Настройках кеша», иначе предзагрузка не имеет смысла.");
            return;
        }

        var window = new PreloadWindow(_cache, _http, Map.Provider, Map.GetViewBounds());
        await window.ShowDialog(this);

        await RefreshCacheStatusAsync();
        Map.Focus();
    }

    // ------------------------------------------------------------ горячие клавиши

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox) return;
        bool control = e.KeyModifiers.HasFlag(KeyModifiers.Control) ||
                       e.KeyModifiers.HasFlag(KeyModifiers.Meta);

        switch (e.Key)
        {
            case Key.F1:
                ToggleHelp();
                e.Handled = true;
                break;

            case Key.F5:
                Map.RefreshVisible();
                e.Handled = true;
                break;

            case Key.Home:
                Map.SetView(55.752826, 37.622337, 12);
                e.Handled = true;
                break;

            case Key.Escape:
                if (_helpVisible)
                {
                    ToggleHelp();
                }
                else
                {
                    Map.SetTool(MapTool.Pan);
                }

                e.Handled = true;
                break;

            case Key.P when !control:
                ToggleTool(MapTool.Point);
                e.Handled = true;
                break;

            case Key.L when !control:
                ToggleTool(MapTool.Line);
                e.Handled = true;
                break;

            case Key.A when !control:
                ToggleTool(MapTool.Area);
                e.Handled = true;
                break;

            case Key.Enter when Map.Tool == MapTool.Line:
                Map.FinishLine();
                e.Handled = true;
                break;

            case Key.D3 when !control:
                Toggle3D();
                e.Handled = true;
                break;

            case Key.S when control:
                _ = SaveDocumentAsync();
                e.Handled = true;
                break;

            case Key.O when control:
                _ = OpenDocumentAsync();
                e.Handled = true;
                break;

            case Key.Z when control:
                Map.Undo();
                e.Handled = true;
                break;

            case Key.Add:
            case Key.OemPlus:
                if (!control)
                {
                    Map.ZoomBy(1);
                    e.Handled = true;
                }

                break;

            case Key.Subtract:
            case Key.OemMinus:
                if (!control)
                {
                    Map.ZoomBy(-1);
                    e.Handled = true;
                }

                break;
        }
    }

    // ------------------------------------------------------------ статус

    private void OnCursorMoved(double latitude, double longitude)
    {
        CoordText.Text = string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "{0:0.000000}, {1:0.000000}", latitude, longitude);
    }

    private void UpdateStatus()
    {
        ZoomText.Text = "z" + Map.Zoom;

        string mode = Map.Tool switch
        {
            MapTool.Point => "точка",
            MapTool.Line => "линия",
            MapTool.Area => "область",
            _ => "панорама"
        };

        ModeText.Text = $"РЕЖИМ: {mode.ToUpperInvariant()}";
        UpdateToolUi();
        PointsCountText.Text = Map.Points.Count.ToString();
        LinesCountText.Text = Map.Lines.Count.ToString();
        AreasCountText.Text = Map.Areas.Count.ToString();
    }

    private async Task RefreshCacheStatusAsync()
    {
        if (_statsBusy)
        {
            return;
        }

        _statsBusy = true;
        try
        {
            CacheStats stats = await _cache.ComputeStatsAsync();
            CacheText.Text = $"Кеш: {stats.Tiles:N0} тайлов · {stats.HumanSize} · память {_loader.MemoryCount}";
            ToolTip.SetTip(CacheText, _cache.GetStatsLine());
        }
        catch
        {
            // статус — не повод падать
        }
        finally
        {
            _statsBusy = false;
        }
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        _settings.LastProviderId = Map.Provider.Id;
        _settings.CenterLat = Map.CenterLat;
        _settings.CenterLon = Map.CenterLon;
        _settings.Zoom = Map.Zoom;
        _settings.Cache = _cache.Options;
        _settings.Save(AppPaths.SettingsFile);

        _statusTimer.Stop();
        _liveTimer.Stop();
        _buildingsTimer.Stop();
        _closed = true;
        _globeServer?.Dispose();
        _weatherLayer.Dispose();
        _loader.Dispose();
        _http.Dispose();
    }
}
