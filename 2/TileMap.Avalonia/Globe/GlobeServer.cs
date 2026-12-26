using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using TileMapAvalonia.Map;

namespace TileMapAvalonia.Globe;

/// <summary>Только чтение, только loopback. Никаких ключей или файловых путей в снимке.</summary>
public sealed class GlobeServer : IDisposable
{
    private static readonly HttpClient _http = new();
    private readonly HttpListener _listener = new();
    private readonly Func<object> _snapshot;
    private readonly Func<double, double, Task<object>> _buildings;
    private readonly Func<double, double, double, double, Task> _setView;
    private readonly Func<Task> _clearAnnotations;
    private readonly Func<Task> _refreshAircraft;
    private readonly Func<Task> _refreshGlobalAircraft;
    private readonly Func<string, Task> _refreshLayer;
    private readonly Func<Task<object?>> _weatherRadar;
    private readonly SemaphoreSlim _buildingGate = new(1);
    private readonly Task _loop;
    public string Url { get; }
    private bool _disposed;

    public GlobeServer(Func<object> snapshot, Func<double, double, Task<object>> buildings,
        Func<double, double, double, double, Task>? setView = null,
        Func<Task>? clearAnnotations = null, Func<Task>? refreshAircraft = null,
        Func<Task>? refreshGlobalAircraft = null, Func<string, Task>? refreshLayer = null)
        : this(snapshot, buildings, setView, clearAnnotations, refreshAircraft,
            refreshGlobalAircraft, refreshLayer, null)
    {
    }

    public GlobeServer(Func<object> snapshot, Func<double, double, Task<object>> buildings,
        Func<double, double, double, double, Task>? setView,
        Func<Task>? clearAnnotations, Func<Task>? refreshAircraft,
        Func<Task>? refreshGlobalAircraft, Func<string, Task>? refreshLayer,
        Func<Task<object?>>? weatherRadar)
    {
        _snapshot = snapshot;
        _buildings = buildings;
        _setView = setView ?? ((_, _, _, _) => Task.CompletedTask);
        _clearAnnotations = clearAnnotations ?? (() => Task.CompletedTask);
        _refreshAircraft = refreshAircraft ?? (() => Task.CompletedTask);
        _refreshGlobalAircraft = refreshGlobalAircraft ?? (() => Task.CompletedTask);
        _refreshLayer = refreshLayer ?? (_ => Task.CompletedTask);
        _weatherRadar = weatherRadar ?? (() => Task.FromResult<object?>(null));
        Url = "http://localhost:5050/";
        _listener.Prefixes.Add(Url);
        _listener.Start();
        _loop = RunAsync();
    }

    private async Task RunAsync()
    {
        while (!_disposed)
        {
            try
            {
                HttpListenerContext context = await _listener.GetContextAsync();
                _ = RespondSafelyAsync(context);
            }
            catch (Exception) when (_disposed) { break; }
            catch (Exception) { /* Ошибка одного запроса не останавливает сервер. */ }
        }
    }

    private async Task RespondSafelyAsync(HttpListenerContext context)
    {
        try { await RespondAsync(context); }
        catch
        {
            try { context.Response.StatusCode = 503; context.Response.Close(); }
            catch { /* Клиент уже отключился. */ }
        }
    }

    private async Task RespondAsync(HttpListenerContext context)
    {
        using HttpListenerResponse response = context.Response;
        HttpListenerRequest request = context.Request;
        response.Headers["Cache-Control"] = "no-store";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["X-Frame-Options"] = "DENY";
        string path = request.Url?.AbsolutePath ?? "/";
        if (request.HttpMethod != "GET")
        {
            response.StatusCode = 405;
            return;
        }
        byte[] bytes = Array.Empty<byte>();
        if (path is "/state" or "/buildings" or "/geocode" or "/view" or "/aircraft" or "/aircraft-global" or "/layer" or "/weather-radar" or "/weather" or "/weather-forecast" or "/annotations/clear" or "/cesium-token" || path.StartsWith("/geocode/") || path.StartsWith("/buildings/"))
        {
            var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            if (path == "/cesium-token")
            {
                bytes = Encoding.UTF8.GetBytes(App.Config.Get("CESIUM_ION_TOKEN") ?? string.Empty);
                response.ContentType = "text/plain; charset=utf-8";
            }
            else if (path == "/aircraft")
            {
                await _refreshAircraft();
                bytes = Encoding.UTF8.GetBytes("{}");
                response.ContentType = "application/json; charset=utf-8";
            }
            else if (path == "/aircraft-global")
            {
                await _refreshGlobalAircraft();
                bytes = Encoding.UTF8.GetBytes("{}");
                response.ContentType = "application/json; charset=utf-8";
            }
            else if (path == "/layer")
            {
                await _refreshLayer(request.QueryString["name"] ?? string.Empty);
                bytes = Encoding.UTF8.GetBytes("{}");
                response.ContentType = "application/json; charset=utf-8";
            }
            else if (path == "/weather-radar")
            {
                bytes = JsonSerializer.SerializeToUtf8Bytes(await _weatherRadar(), jsonOptions);
                response.ContentType = "application/json; charset=utf-8";
            }
            else if (path == "/weather")
            {
                if (!double.TryParse(request.QueryString["lat"], NumberStyles.Float, CultureInfo.InvariantCulture, out double lat) ||
                    !double.TryParse(request.QueryString["lon"], NumberStyles.Float, CultureInfo.InvariantCulture, out double lon) ||
                    !double.IsFinite(lat) || !double.IsFinite(lon) ||
                    Math.Abs(lat) > 90 || Math.Abs(lon) > 180)
                {
                    response.StatusCode = 400;
                    return;
                }
                bytes = JsonSerializer.SerializeToUtf8Bytes(
                    await LiveLayers.GetWeatherNowAsync(_http, lat, lon), jsonOptions);
                response.ContentType = "application/json; charset=utf-8";
            }
            else if (path == "/weather-forecast")
            {
                bytes = JsonSerializer.SerializeToUtf8Bytes(
                    await LiveLayers.GetWeatherGridAsync(_http), jsonOptions);
                response.ContentType = "application/json; charset=utf-8";
            }
            else if (path == "/annotations/clear")
            {
                await _clearAnnotations();
                bytes = Encoding.UTF8.GetBytes("{}");
                response.ContentType = "application/json; charset=utf-8";
            }
            else if (path == "/state")
                bytes = await Dispatcher.UIThread.InvokeAsync(() => JsonSerializer.SerializeToUtf8Bytes(
                    _snapshot(), jsonOptions));
            else if (path == "/view")
            {
                double lat = double.TryParse(request.QueryString["lat"], NumberStyles.Float, CultureInfo.InvariantCulture, out var la) ? la : 0;
                double lon = double.TryParse(request.QueryString["lon"], NumberStyles.Float, CultureInfo.InvariantCulture, out var lo) ? lo : 0;
                double minLat = double.TryParse(request.QueryString["minLat"], NumberStyles.Float, CultureInfo.InvariantCulture, out var minLa) ? minLa : lat - 10;
                double maxLat = double.TryParse(request.QueryString["maxLat"], NumberStyles.Float, CultureInfo.InvariantCulture, out var maxLa) ? maxLa : lat + 10;
                double minLon = double.TryParse(request.QueryString["minLon"], NumberStyles.Float, CultureInfo.InvariantCulture, out var minLo) ? minLo : lon - 10;
                double maxLon = double.TryParse(request.QueryString["maxLon"], NumberStyles.Float, CultureInfo.InvariantCulture, out var maxLo) ? maxLo : lon + 10;
                await _setView(minLat, minLon, maxLat, maxLon);
                bytes = Encoding.UTF8.GetBytes("{}");
                response.ContentType = "application/json; charset=utf-8";
            }
            else if (path == "/buildings" || path.StartsWith("/buildings/"))
            {
                if (!double.TryParse(request.QueryString["lat"], NumberStyles.Float, CultureInfo.InvariantCulture, out double lat) ||
                    !double.TryParse(request.QueryString["lon"], NumberStyles.Float, CultureInfo.InvariantCulture, out double lon) ||
                    !double.IsFinite(lat) || !double.IsFinite(lon) || Math.Abs(lat) > 85 || Math.Abs(lon) > 180)
                {
                    response.StatusCode = 400;
                    return;
                }
                if (!await _buildingGate.WaitAsync(0))
                {
                    response.StatusCode = 429;
                    return;
                }
                try { bytes = JsonSerializer.SerializeToUtf8Bytes(await _buildings(lat, lon), jsonOptions); }
                catch (Exception)
                {
                    response.StatusCode = 503;
                    response.ContentType = "application/json; charset=utf-8";
                    bytes = Encoding.UTF8.GetBytes("{\"error\":\"Источник контуров OSM недоступен. Повторите позже.\"}");
                    response.ContentLength64 = bytes.Length;
                    await response.OutputStream.WriteAsync(bytes);
                    return;
                }
                finally { _buildingGate.Release(); }
            }
            if (path.StartsWith("/geocode"))
            {
                string q = request.QueryString["q"] ?? "";
                if (string.IsNullOrWhiteSpace(q) && path.Length > 9) {
                    try {
                        string segment = path.Substring(9).Trim('/');
                        if (!string.IsNullOrEmpty(segment))
                            q = Encoding.UTF8.GetString(Convert.FromBase64String(segment));
                    } catch {}
                }
                
                if (string.IsNullOrWhiteSpace(q)) { response.StatusCode = 400; return; }

                using var req = new HttpRequestMessage(HttpMethod.Get, "https://nominatim.openstreetmap.org/search?format=json&limit=1&q=" + Uri.EscapeDataString(q));
                req.Headers.TryAddWithoutValidation("User-Agent", "QTV-GodsEye/0.2");
                req.Headers.TryAddWithoutValidation("Accept", "application/json");
                using var resp = await _http.SendAsync(req);
                if (!resp.IsSuccessStatusCode) { response.StatusCode = 502; return; }
                bytes = await resp.Content.ReadAsByteArrayAsync();
                response.ContentType = "application/json; charset=utf-8";
            }
            else
            {
                response.ContentType = "application/json; charset=utf-8";
            }
        }
        else if (path is "/" or "/app.js")
        {
            string resource = path == "/" ? "index.html" : "app.js";
            using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(
                "TileMap.Avalonia.Globe." + resource)
                ?? throw new FileNotFoundException("Ресурс 3D-модуля не найден.");
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory);
            bytes = memory.ToArray();
            response.ContentType = path == "/" ? "text/html; charset=utf-8" : "text/javascript; charset=utf-8";
        }
        else { response.StatusCode = 404; return; }
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
    }

    public void Dispose()
    {
        _disposed = true;
        _listener.Close();
    }
}
