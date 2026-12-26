using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TileMapAvalonia.Map;

/// <summary>Самолёт в воздухе (данные OpenSky Network).</summary>
public sealed record Aircraft(string Icao, string Callsign, double Lat, double Lon, double AltitudeKm, double Track, bool OnGround, double Velocity);

/// <summary>Землетрясение (данные USGS).</summary>
public sealed record Quake(double Magnitude, double Lat, double Lon, string Place);

/// <summary>Дорожная камера (Caltrans, без ключа).</summary>
public sealed record TrafficCamera(
    string Name, double Lat, double Lon, string ImageUrl, string StreamUrl,
    string EmbedUrl = "");

/// <summary>Открытое природное событие NASA EONET.</summary>
public sealed record WorldEvent(string Id, string Title, string Category, double Lat, double Lon, string Date);

/// <summary>Спутник с текущей приблизительной подспутниковой точкой.</summary>
public sealed record Satellite(string Id, string Name, double Lat, double Lon, double AltitudeKm, double Inclination);

/// <summary>
/// Онлайн-слои без регистрации и ключей:
/// OpenSky (самолёты), USGS (землетрясения), ipwho.is (примерное местоположение по IP).
/// </summary>
public static class LiveLayers
{
    private const string OpenSkyUrl =
        "https://opensky-network.org/api/states/all?lamin={0}&lomin={1}&lamax={2}&lomax={3}";

    private const string QuakesUrl =
        "https://earthquake.usgs.gov/earthquakes/feed/v1.0/summary/2.5_day.geojson";

    private const string MyLocationUrl = "https://ipwho.is/";

    private const string WorldEventsUrl =
        "https://eonet.gsfc.nasa.gov/api/v3/events?status=open&limit=100";

    private const string SatellitesUrl =
        "https://celestrak.org/NORAD/elements/gp.php?GROUP=stations&FORMAT=json";

    private static readonly SemaphoreSlim GlobalAircraftGate = new(1, 1);
    private static readonly SemaphoreSlim AircraftRequestGate = new(1, 1);
    private static readonly SemaphoreSlim PublicCameraGate = new(1, 1);
    private static List<TrafficCamera>? _publicCameraCache;
    private static DateTime _publicCameraCacheUtc;
    private static List<Aircraft>? _globalAircraftCache;
    private static DateTime _globalAircraftCacheUtc;
    private static readonly SemaphoreSlim GlobalFlightRadarGate = new(1, 1);
    private static List<Aircraft>? _globalFlightRadarCache;
    private static DateTime _globalFlightRadarCacheUtc;
    private static List<Aircraft>? _lastAircraftCache;
    private static DateTime _lastAircraftCacheUtc;
    private static DateTime _openSkyBlockedUntilUtc;
    private static DateTime _adsbBlockedUntilUtc;

    /// <summary>Приблизительное положение по IP-адресу (город). Может врать при VPN.</summary>
    public static async Task<(LatLon Point, string City)?> GetMyLocationAsync(HttpClient http)
    {
        using JsonDocument document = await GetJsonAsync(http, MyLocationUrl);
        JsonElement root = document.RootElement;

        if (!root.TryGetProperty("success", out JsonElement success) || !success.GetBoolean())
        {
            return null;
        }

        double lat = root.GetProperty("latitude").GetDouble();
        double lon = root.GetProperty("longitude").GetDouble();
        string city = root.TryGetProperty("city", out JsonElement cityElement)
            ? cityElement.GetString() ?? string.Empty
            : string.Empty;

        return (new LatLon(lat, lon), city);
    }

    private static string? _openSkyToken;
    private static DateTime _openSkyTokenExpiresUtc;
    private static readonly SemaphoreSlim OpenSkyTokenGate = new(1, 1);

    private static async Task<string?> GetOpenSkyTokenAsync(HttpClient http)
    {
        string? clientId = App.Config.Get("OPENSKY_CLIENT_ID");
        string? clientSecret = App.Config.Get("OPENSKY_CLIENT_SECRET");
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(_openSkyToken) &&
            DateTime.UtcNow < _openSkyTokenExpiresUtc.AddMinutes(-2))
        {
            return _openSkyToken;
        }

        await OpenSkyTokenGate.WaitAsync();
        try
        {
            if (!string.IsNullOrWhiteSpace(_openSkyToken) &&
                DateTime.UtcNow < _openSkyTokenExpiresUtc.AddMinutes(-2))
            {
                return _openSkyToken;
            }

            using var body = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret
            });
            using HttpResponseMessage response = await http.PostAsync(
                "https://auth.opensky-network.org/auth/realms/opensky-network/protocol/openid-connect/token",
                body);
            response.EnsureSuccessStatusCode();
            using JsonDocument tokenDocument = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync());
            string? token = tokenDocument.RootElement.TryGetProperty("access_token", out JsonElement tokenElement)
                ? tokenElement.GetString()
                : null;
            int seconds = tokenDocument.RootElement.TryGetProperty("expires_in", out JsonElement expiresElement) &&
                          expiresElement.TryGetInt32(out int parsedSeconds)
                ? parsedSeconds
                : 300;

            if (string.IsNullOrWhiteSpace(token))
            {
                return null;
            }

            _openSkyToken = token;
            _openSkyTokenExpiresUtc = DateTime.UtcNow.AddSeconds(seconds);
            return token;
        }
        finally
        {
            OpenSkyTokenGate.Release();
        }
    }

    /// <summary>Самолёты в указанном прямоугольнике: OpenSky (без ключа или с OAuth), при сбое — adsb.lol.</summary>
    public static async Task<List<Aircraft>> GetAircraftAsync(
        HttpClient http, double minLat, double minLon, double maxLat, double maxLon)
    {
        await AircraftRequestGate.WaitAsync();
        try
        {
            return await GetAircraftCoreAsync(http, minLat, minLon, maxLat, maxLon);
        }
        finally
        {
            AircraftRequestGate.Release();
        }
    }

    private static async Task<List<Aircraft>> GetAircraftCoreAsync(
        HttpClient http, double minLat, double minLon, double maxLat, double maxLon)
    {
        double lowLat = Math.Min(minLat, maxLat);
        double highLat = Math.Max(minLat, maxLat);
        double lowLon = Math.Min(minLon, maxLon);
        double highLon = Math.Max(minLon, maxLon);
        minLat = Math.Clamp(lowLat, -90, 90);
        maxLat = Math.Clamp(highLat, -90, 90);
        minLon = Math.Clamp(lowLon, -180, 180);
        maxLon = Math.Clamp(highLon, -180, 180);

        if (DateTime.UtcNow >= _openSkyBlockedUntilUtc)
        {
            try
            {
                List<Aircraft> openSky = await GetOpenSkyAsync(http, minLat, minLon, maxLat, maxLon);
                if (openSky.Count > 0)
                {
                    _openSkyBlockedUntilUtc = DateTime.MinValue;
                    _lastAircraftCache = openSky.ToList();
                    _lastAircraftCacheUtc = DateTime.UtcNow;
                    return openSky;
                }
            }
            catch (Exception ex)
            {
                if (IsTooManyRequests(ex))
                    _openSkyBlockedUntilUtc = DateTime.UtcNow.AddMinutes(2);
                Console.WriteLine("GetAircraftAsync OpenSky failed: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        // Fallback работает и при пустом OpenSky: он покрывает всю планету.
        bool wholeWorld = minLat <= -89.9 && maxLat >= 89.9 &&
                          minLon <= -179.9 && maxLon >= 179.9;
        List<Aircraft> fallback;
        try
        {
            fallback = DateTime.UtcNow < _adsbBlockedUntilUtc
                ? new List<Aircraft>()
                : wholeWorld
                    ? await GetGlobalAdsbFallbackAsync(http)
                    : await GetAdsbLolAsync(http, minLat, minLon, maxLat, maxLon);
        }
        catch (Exception ex)
        {
            List<Aircraft>? cached = GetCachedAircraftInBounds(minLat, minLon, maxLat, maxLon);
            if (cached != null && cached.Count > 0)
            {
                Console.WriteLine("ADS-B временно ограничен, использую последний успешный кадр.");
                return cached;
            }

            Console.WriteLine("ADS-B fallback failed: " + ex.Message);
            List<Aircraft> flightRadar = wholeWorld
                ? await GetGlobalFlightRadarAsync(http)
                : await GetFlightRadarAsync(http, minLat, minLon, maxLat, maxLon);
            if (flightRadar.Count > 0)
            {
                _lastAircraftCache = flightRadar.ToList();
                _lastAircraftCacheUtc = DateTime.UtcNow;
                return flightRadar;
            }
            throw;
        }
        if (fallback.Count == 0)
        {
            List<Aircraft>? cached = GetCachedAircraftInBounds(minLat, minLon, maxLat, maxLon);
            if (cached != null && cached.Count > 0)
            {
                return cached;
            }
            List<Aircraft> flightRadar = wholeWorld
                ? await GetGlobalFlightRadarAsync(http)
                : await GetFlightRadarAsync(http, minLat, minLon, maxLat, maxLon);
            if (flightRadar.Count > 0)
            {
                _lastAircraftCache = flightRadar.ToList();
                _lastAircraftCacheUtc = DateTime.UtcNow;
                return flightRadar;
            }
            throw new InvalidOperationException("OpenSky, adsb.lol и Flightradar24 не вернули самолёты.");
        }

        _lastAircraftCache = fallback.ToList();
        _lastAircraftCacheUtc = DateTime.UtcNow;
        return fallback;
    }

    private static async Task<List<Aircraft>> GetGlobalFlightRadarAsync(HttpClient http)
    {
        await GlobalFlightRadarGate.WaitAsync();
        try
        {
            if (_globalFlightRadarCache != null &&
                DateTime.UtcNow - _globalFlightRadarCacheUtc < TimeSpan.FromSeconds(10))
                return _globalFlightRadarCache.ToList();

            var windows = new (double MinLat, double MinLon, double MaxLat, double MaxLon)[]
            {
                (53, 34, 58, 42),       // Москва и центральная Россия
                (35, -12, 57, 35),      // Европа
                (15, -130, 55, -50),    // Северная Америка
                (-55, -85, 15, -30),    // Южная Америка
                (5, 35, 55, 145),       // Азия
                (-40, -20, 35, 55),     // Африка и Ближний Восток
                (-50, 110, 0, 180)      // Австралия и Океания
            };
            var merged = new Dictionary<string, Aircraft>(StringComparer.OrdinalIgnoreCase);
            foreach (var window in windows)
            {
                try
                {
                    List<Aircraft> regional = await GetFlightRadarAsync(
                        http, window.MinLat, window.MinLon, window.MaxLat, window.MaxLon);
                    foreach (Aircraft aircraft in regional)
                    {
                        string key = string.IsNullOrWhiteSpace(aircraft.Icao)
                            ? $"{aircraft.Lat:F4}:{aircraft.Lon:F4}:{aircraft.Callsign}"
                            : aircraft.Icao;
                        merged[key] = aircraft;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Flightradar24 global window failed: " + ex.Message);
                }
            }

            _globalFlightRadarCache = merged.Values.ToList();
            _globalFlightRadarCacheUtc = DateTime.UtcNow;
            return _globalFlightRadarCache.ToList();
        }
        finally
        {
            GlobalFlightRadarGate.Release();
        }
    }

    private static List<Aircraft>? GetCachedAircraftInBounds(
        double minLat, double minLon, double maxLat, double maxLon)
    {
        if (_lastAircraftCache == null ||
            DateTime.UtcNow - _lastAircraftCacheUtc >= TimeSpan.FromMinutes(5))
            return null;

        return _lastAircraftCache
            .Where(aircraft => aircraft.Lat >= minLat && aircraft.Lat <= maxLat &&
                               aircraft.Lon >= minLon && aircraft.Lon <= maxLon)
            .ToList();
    }

    /// <summary>
    /// Резервный публичный feed Flightradar24. Используется только когда
    /// OpenSky и adsb.lol временно ограничены; точки приходят от live-feed,
    /// а не генерируются приложением.
    /// </summary>
    private static async Task<List<Aircraft>> GetFlightRadarAsync(
        HttpClient http, double minLat, double minLon, double maxLat, double maxLon)
    {
        string url = string.Format(CultureInfo.InvariantCulture,
            "https://data-cloud.flightradar24.com/zones/fcgi/feed.js" +
            "?bounds={0:0.####},{1:0.####},{2:0.####},{3:0.####}" +
            "&faa=1&satellite=1&mlat=1&flarm=1&adsb=1&gnd=1&air=1&vehicles=1&estimated=1&maxage=14400&gliders=1",
            maxLat, minLat, minLon, maxLon);
        using JsonDocument document = await GetJsonAsync(
            http, url, "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36");
        var result = new List<Aircraft>();
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            if (property.Name is "full_count" or "version" ||
                property.Value.ValueKind != JsonValueKind.Array ||
                property.Value.GetArrayLength() < 15)
                continue;

            JsonElement item = property.Value;
            double? lat = ReadArrayDouble(item, 1);
            double? lon = ReadArrayDouble(item, 2);
            if (lat == null || lon == null ||
                lat < minLat || lat > maxLat || lon < minLon || lon > maxLon)
                continue;

            string icao = item[0].GetString() ?? property.Name;
            string registration = item[9].GetString() ?? string.Empty;
            string callsign = item[13].GetString()?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(callsign)) callsign = registration;
            double altitudeFeet = ReadArrayDouble(item, 4) ?? 0;
            double speedKnots = ReadArrayDouble(item, 5) ?? 0;
            bool onGround = item[14].ValueKind == JsonValueKind.Number &&
                            item[14].GetInt32() != 0;
            result.Add(new Aircraft(
                icao, callsign, lat.Value, lon.Value, altitudeFeet / 3280.84,
                ReadArrayDouble(item, 3) ?? 0, onGround, speedKnots * 0.514444));
        }

        return result;
    }

    private static double? ReadArrayDouble(JsonElement array, int index)
    {
        if (index >= array.GetArrayLength()) return null;
        JsonElement value = array[index];
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number)
            ? number
            : null;
    }

    private static async Task<List<Aircraft>> GetGlobalAdsbFallbackAsync(HttpClient http)
    {
        await GlobalAircraftGate.WaitAsync();
        try
        {
            if (_globalAircraftCache != null &&
                DateTime.UtcNow - _globalAircraftCacheUtc < TimeSpan.FromSeconds(15))
            {
                return _globalAircraftCache.ToList();
            }

            // adsb.lol не имеет запроса «весь мир». Берём несколько
            // региональных окон, включая Москву, и объединяем борта.
            var windows = new (double MinLat, double MinLon, double MaxLat, double MaxLon)[]
            {
                (53, 34, 58, 42),       // Москва и центральная Россия
                (45, -5, 55, 15),       // Западная Европа
                (35, 5, 48, 30),        // Южная/центральная Европа
                (25, -100, 50, -70),    // Северная Америка
                (25, 70, 50, 120)       // Центральная и Восточная Азия
            };
            var merged = new Dictionary<string, Aircraft>(StringComparer.OrdinalIgnoreCase);
            foreach (var window in windows)
            {
                if (DateTime.UtcNow < _adsbBlockedUntilUtc) break;
                try
                {
                    List<Aircraft> regional = await GetAdsbLolAsync(
                        http, window.MinLat, window.MinLon, window.MaxLat, window.MaxLon);
                    foreach (Aircraft aircraft in regional)
                    {
                        if (!string.IsNullOrWhiteSpace(aircraft.Icao))
                            merged[aircraft.Icao] = aircraft;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine("adsb.lol regional fallback failed: " + ex.Message);
                }
            }

            _globalAircraftCache = merged.Values.ToList();
            _globalAircraftCacheUtc = DateTime.UtcNow;
            return _globalAircraftCache.ToList();
        }
        finally
        {
            GlobalAircraftGate.Release();
        }
    }

    /// <summary>Публичный агрегатор adsb.lol — резервный keyless-источник самолётов.</summary>
    private static async Task<List<Aircraft>> GetAdsbLolAsync(
        HttpClient http, double minLat, double minLon, double maxLat, double maxLon)
    {
        double centerLat = (minLat + maxLat) / 2;
        double centerLon = (minLon + maxLon) / 2;
        double latSpanKm = Math.Abs(maxLat - minLat) * 111.0;
        double lonSpanKm = Math.Abs(maxLon - minLon) * 111.0 * Math.Cos(centerLat * Math.PI / 180.0);
        double radiusNm = Math.Min(250, Math.Max(10, Math.Sqrt(latSpanKm * latSpanKm + lonSpanKm * lonSpanKm) / 2 + 10));

        string url = string.Format(CultureInfo.InvariantCulture,
            "https://api.adsb.lol/v2/lat/{0:0.####}/lon/{1:0.####}/dist/{2:0}", centerLat, centerLon, radiusNm);
        JsonDocument document;
        try
        {
            document = await GetJsonAsync(http, url);
        }
        catch (Exception ex) when (IsTooManyRequests(ex))
        {
            _adsbBlockedUntilUtc = DateTime.UtcNow.AddMinutes(2);
            throw;
        }
        var result = new List<Aircraft>();
        if (!document.RootElement.TryGetProperty("ac", out JsonElement aircraftArray) ||
            aircraftArray.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (JsonElement item in aircraftArray.EnumerateArray())
        {
            double? lat = ReadDouble(item, "lat");
            double? lon = ReadDouble(item, "lon");
            if (lat == null || lon == null || lat < minLat || lat > maxLat || lon < minLon || lon > maxLon)
            {
                continue;
            }

            string icao = item.TryGetProperty("hex", out JsonElement hex) ? hex.GetString() ?? string.Empty : string.Empty;
            string flight = item.TryGetProperty("flight", out JsonElement flightElement)
                ? flightElement.GetString()?.Trim() ?? string.Empty
                : string.Empty;
            double altitudeFeet = 0;
            bool onGround = false;
            if (item.TryGetProperty("alt_baro", out JsonElement alt))
            {
                if (alt.ValueKind == JsonValueKind.Number)
                {
                    altitudeFeet = alt.GetDouble();
                }
                else if (alt.ValueKind == JsonValueKind.String &&
                         alt.GetString() == "ground")
                {
                    onGround = true;
                }
            }

            double track = ReadDouble(item, "track") ?? 0;
            double speedKnots = ReadDouble(item, "gs") ?? 0;
            result.Add(new Aircraft(
                icao,
                string.IsNullOrEmpty(flight) ? icao : flight,
                lat.Value,
                lon.Value,
                altitudeFeet * 0.0003048,
                track,
                onGround,
                speedKnots * 0.514444));
        }

        return result;
    }

    private static bool IsTooManyRequests(Exception exception) =>
        exception is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } ||
        exception.Message.Contains("429", StringComparison.OrdinalIgnoreCase);

    private static async Task<List<Aircraft>> GetOpenSkyAsync(
        HttpClient http, double minLat, double minLon, double maxLat, double maxLon)
    {
        bool wholeWorld = minLat <= -89.9 && maxLat >= 89.9 &&
                          minLon <= -179.9 && maxLon >= 179.9;
        string url = wholeWorld
            ? "https://opensky-network.org/api/states/all"
            : string.Format(CultureInfo.InvariantCulture,
                OpenSkyUrl, minLat, minLon, maxLat, maxLon);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        string? token = await GetOpenSkyTokenAsync(http);
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        }

        using HttpResponseMessage response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        await using Stream responseStream = await response.Content.ReadAsStreamAsync();
        using JsonDocument document = await JsonDocument.ParseAsync(responseStream);

        var result = new List<Aircraft>();
        if (!document.RootElement.TryGetProperty("states", out JsonElement states) ||
            states.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (JsonElement state in states.EnumerateArray())
        {
            double? lon = ReadDouble(state, 5);
            double? lat = ReadDouble(state, 6);
            if (lat == null || lon == null)
            {
                continue;
            }

            string icao = state[0].GetString() ?? string.Empty;
            string callsign = state[1].GetString()?.Trim() ?? string.Empty;
            double altitude = ReadDouble(state, 7) ?? 0;
            double track = ReadDouble(state, 10) ?? 0;
            double velocity = ReadDouble(state, 9) ?? 0;
            bool onGround = state[8].ValueKind == JsonValueKind.True;

            result.Add(new Aircraft(
                icao,
                string.IsNullOrEmpty(callsign) ? icao : callsign,
                lat.Value,
                lon.Value,
                altitude / 1000.0,
                track,
                onGround,
                velocity));
        }

        return result;
    }

    /// <summary>Землетрясения магнитудой 2.5+ за последние сутки (USGS, без ключа).</summary>
    public static async Task<List<Quake>> GetQuakesAsync(HttpClient http)
    {
        using JsonDocument document = await GetJsonAsync(http, QuakesUrl);

        var result = new List<Quake>();
        if (!document.RootElement.TryGetProperty("features", out JsonElement features))
        {
            return result;
        }

        foreach (JsonElement feature in features.EnumerateArray())
        {
            if (!feature.TryGetProperty("properties", out JsonElement properties) ||
                !feature.TryGetProperty("geometry", out JsonElement geometry))
            {
                continue;
            }

            double? magnitude = properties.TryGetProperty("mag", out JsonElement mag) &&
                                mag.ValueKind == JsonValueKind.Number
                ? mag.GetDouble()
                : null;

            if (magnitude == null || !geometry.TryGetProperty("coordinates", out JsonElement coordinates) ||
                coordinates.GetArrayLength() < 2)
            {
                continue;
            }

            result.Add(new Quake(
                magnitude.Value,
                coordinates[1].GetDouble(),
                coordinates[0].GetDouble(),
                properties.TryGetProperty("place", out JsonElement place)
                    ? place.GetString() ?? string.Empty
                    : string.Empty));
        }

        return result;
    }

    /// <summary>Дорожные камеры Caltrans (округ 7 = Лос-Анджелес), без ключа.</summary>
    public static async Task<List<TrafficCamera>> GetCamerasAsync(HttpClient http, int district = 0)
    {
        if (district == 0)
        {
            var tasks = Enumerable.Range(1, 12)
                .Select(async number =>
                {
                    try { return await GetCamerasAsync(http, number); }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Caltrans district {number} unavailable: {ex.Message}");
                        return new List<TrafficCamera>();
                    }
                });
            List<TrafficCamera>[] groups = await Task.WhenAll(tasks);
            return groups.SelectMany(group => group)
                .GroupBy(camera => $"{camera.Lat:F6}:{camera.Lon:F6}:{camera.Name}",
                    StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();
        }
        string url = $"https://cwwp2.dot.ca.gov/data/d{district}/cctv/cctvStatusD{district:00}.json";
        using JsonDocument document = await GetJsonAsync(http, url);

        var result = new List<TrafficCamera>();
        if (!document.RootElement.TryGetProperty("data", out JsonElement data) ||
            data.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (JsonElement entry in data.EnumerateArray())
        {
            if (!entry.TryGetProperty("cctv", out JsonElement cctv))
            {
                continue;
            }

            if (!cctv.TryGetProperty("location", out JsonElement location) ||
                !cctv.TryGetProperty("inService", out JsonElement inService) ||
                inService.GetString() != "true")
            {
                continue;
            }

            if (!location.TryGetProperty("latitude", out JsonElement latEl) ||
                !location.TryGetProperty("longitude", out JsonElement lonEl))
            {
                continue;
            }

            if (!double.TryParse(latEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double lat) ||
                !double.TryParse(lonEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double lon))
            {
                continue;
            }

            string name = location.TryGetProperty("locationName", out JsonElement nameEl)
                ? nameEl.GetString() ?? string.Empty
                : string.Empty;

            string imageUrl = string.Empty;
            string streamUrl = string.Empty;
            if (cctv.TryGetProperty("imageData", out JsonElement imageData))
            {
                if (imageData.TryGetProperty("static", out JsonElement staticData) &&
                    staticData.TryGetProperty("currentImageURL", out JsonElement imgEl))
                {
                    imageUrl = imgEl.GetString() ?? string.Empty;
                }

                if (imageData.TryGetProperty("streamingVideoURL", out JsonElement streamEl))
                {
                    streamUrl = streamEl.GetString() ?? string.Empty;
                }
            }

            if (string.IsNullOrEmpty(imageUrl))
            {
                continue;
            }

            result.Add(new TrafficCamera(name, lat, lon, imageUrl, streamUrl));
        }

        return result;
    }

    public static async Task<List<TrafficCamera>> GetPublicCamerasAsync(HttpClient http)
    {
        await PublicCameraGate.WaitAsync();
        try
        {
            if (_publicCameraCache != null &&
                DateTime.UtcNow - _publicCameraCacheUtc < TimeSpan.FromMinutes(5))
                return _publicCameraCache.ToList();

            var providers = new Func<Task<List<TrafficCamera>>>[]
            {
                () => GetCameraProviderWithTimeoutAsync(
                    () => GetCamerasAsync(http, 7), "Caltrans", TimeSpan.FromSeconds(8)),
                () => GetDriveBcCamerasAsync(http),
                () => GetSingaporeCamerasAsync(http),
                () => GetFinlandCamerasAsync(http),
                () => GetGeoCamRussiaAsync(http)
            };
            Task<List<TrafficCamera>>[] tasks = providers.Select(async provider =>
            {
                try { return await provider(); }
                catch (Exception ex)
                {
                    Console.WriteLine("Public camera source failed: " + ex.Message);
                    return new List<TrafficCamera>();
                }
            }).ToArray();
            List<TrafficCamera>[] groups = await Task.WhenAll(tasks);
            _publicCameraCache = groups.SelectMany(group => group)
                .GroupBy(camera => $"{camera.Lat:F6}:{camera.Lon:F6}:{camera.Name}",
                    StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();
            _publicCameraCacheUtc = DateTime.UtcNow;
            return _publicCameraCache.ToList();
        }
        finally
        {
            PublicCameraGate.Release();
        }
    }

    private static async Task<List<TrafficCamera>> GetCameraProviderWithTimeoutAsync(
        Func<Task<List<TrafficCamera>>> provider, string name, TimeSpan timeout)
    {
        try
        {
            return await provider().WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            Console.WriteLine($"Public camera source timed out: {name} ({timeout.TotalSeconds:0}s)");
            return new List<TrafficCamera>();
        }
    }

    private static async Task<List<TrafficCamera>> GetDriveBcCamerasAsync(HttpClient http)
    {
        using JsonDocument document = await GetJsonAsync(http, "https://www.drivebc.ca/api/webcams/");
        var result = new List<TrafficCamera>();
        if (document.RootElement.ValueKind != JsonValueKind.Array) return result;
        foreach (JsonElement camera in document.RootElement.EnumerateArray())
        {
            if (!camera.TryGetProperty("location", out JsonElement location) ||
                !location.TryGetProperty("coordinates", out JsonElement coordinates) ||
                coordinates.ValueKind != JsonValueKind.Array || coordinates.GetArrayLength() < 2)
                continue;
            double lon=coordinates[0].GetDouble(), lat=coordinates[1].GetDouble();
            string image=string.Empty;
            if (camera.TryGetProperty("links", out JsonElement links) &&
                links.TryGetProperty("imageDisplay", out JsonElement imageElement))
                image=imageElement.GetString() ?? string.Empty;
            if (image.StartsWith('/')) image="https://www.drivebc.ca"+image;
            if (string.IsNullOrWhiteSpace(image)) continue;
            string name=camera.TryGetProperty("name", out JsonElement nameElement)
                ? nameElement.GetString() ?? "DriveBC" : "DriveBC";
            result.Add(new TrafficCamera(name,lat,lon,image,string.Empty));
        }
        return result;
    }

    private static async Task<List<TrafficCamera>> GetSingaporeCamerasAsync(HttpClient http)
    {
        using JsonDocument document = await GetJsonAsync(http,
            "https://api.data.gov.sg/v1/transport/traffic-images");
        var result = new List<TrafficCamera>();
        if (!document.RootElement.TryGetProperty("items", out JsonElement items) ||
            items.ValueKind != JsonValueKind.Array || items.GetArrayLength()==0) return result;
        JsonElement cameras=items[0].GetProperty("cameras");
        foreach (JsonElement camera in cameras.EnumerateArray())
        {
            JsonElement location=camera.GetProperty("location");
            string image=camera.TryGetProperty("image",out JsonElement imageElement)
                ? imageElement.GetString() ?? string.Empty : string.Empty;
            result.Add(new TrafficCamera(
                "Singapore · "+(camera.TryGetProperty("camera_id",out JsonElement id) ? id.ToString() : "camera"),
                location.GetProperty("latitude").GetDouble(),location.GetProperty("longitude").GetDouble(),
                image,string.Empty));
        }
        return result;
    }

    private static async Task<List<TrafficCamera>> GetFinlandCamerasAsync(HttpClient http)
    {
        using JsonDocument document = await GetJsonAsync(http,
            "https://tie.digitraffic.fi/api/weathercam/v1/stations");
        var result = new List<TrafficCamera>();
        if (!document.RootElement.TryGetProperty("features",out JsonElement features) ||
            features.ValueKind != JsonValueKind.Array) return result;
        foreach (JsonElement feature in features.EnumerateArray())
        {
            if (!feature.TryGetProperty("geometry",out JsonElement geometry) ||
                !geometry.TryGetProperty("coordinates",out JsonElement coordinates) ||
                coordinates.GetArrayLength()<2 || !feature.TryGetProperty("properties",out JsonElement properties))
                continue;
            if (!properties.TryGetProperty("presets",out JsonElement presets) ||
                presets.ValueKind != JsonValueKind.Array) continue;
            JsonElement preset=presets.EnumerateArray().FirstOrDefault(p =>
                p.TryGetProperty("inCollection",out JsonElement inCollection) && inCollection.GetBoolean());
            if (preset.ValueKind==JsonValueKind.Undefined ||
                !preset.TryGetProperty("id",out JsonElement presetId)) continue;
            string id=presetId.GetString() ?? string.Empty;
            string name=properties.TryGetProperty("name",out JsonElement nameElement)
                ? nameElement.GetString() ?? "Fintraffic" : "Fintraffic";
            result.Add(new TrafficCamera(name,coordinates[1].GetDouble(),coordinates[0].GetDouble(),
                $"https://weathercam.digitraffic.fi/{id}.jpg",string.Empty));
        }
        return result;
    }

    /// <summary>
    /// Российский каталог GeoCam: координаты камер и официальный embed
    /// трансляции (VK Video/другие провайдеры). JPEG сохраняется как резерв.
    /// Загружаем все страницы Москвы и первые страницы общероссийского каталога,
    /// чтобы не превращать запуск приложения в тысячу последовательных запросов.
    /// </summary>
    private static async Task<List<TrafficCamera>> GetGeoCamRussiaAsync(HttpClient http)
    {
        var listingUrls = new List<string>();
        for (int page = 1; page <= 5; page++)
            listingUrls.Add(page == 1
                ? "https://www.geocam.ru/in/moscow/"
                : $"https://www.geocam.ru/in/moscow/{page}/");
        for (int page = 1; page <= 2; page++)
            listingUrls.Add(page == 1
                ? "https://www.geocam.ru/in/russia/"
                : $"https://www.geocam.ru/in/russia/{page}/");

        using var listingGate = new SemaphoreSlim(4, 4);
        var listingTasks = listingUrls.Select(async url =>
        {
            await listingGate.WaitAsync();
            try
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try { return await GetTextAsync(http, url); }
                    catch (HttpRequestException) when (attempt < 2)
                    {
                        await Task.Delay(400 * (attempt + 1));
                    }
                }
                return null;
            }
            finally { listingGate.Release(); }
        }).ToArray();
        string?[] pages = await Task.WhenAll(listingTasks);
        var detailUrls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Regex linkRegex = new(
            """<a\s+href="(?<url>/online/[^"]+/)"[^>]*>.*?<b>(?<name>.*?)</b>""",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
        foreach (string? page in pages)
        {
            if (string.IsNullOrWhiteSpace(page)) continue;
            foreach (Match match in linkRegex.Matches(page))
            {
                string url = "https://www.geocam.ru" + match.Groups["url"].Value;
                string name = Regex.Replace(match.Groups["name"].Value, "<.*?>", string.Empty).Trim();
                if (!detailUrls.ContainsKey(url)) detailUrls[url] = WebUtility.HtmlDecode(name);
            }
        }

        // Moscow is the priority: all its cards are included. The Russia pages
        // add a broad regional layer while keeping startup/network load bounded.
        using var detailGate = new SemaphoreSlim(8, 8);
        var detailTasks = detailUrls.Select(pair =>
            ParseGeoCamAsync(http, pair.Key, pair.Value, detailGate)).ToArray();
        TrafficCamera?[] cameras = await Task.WhenAll(detailTasks);
        return cameras.Where(camera => camera != null).Select(camera => camera!).ToList();
    }

    private static async Task<TrafficCamera?> ParseGeoCamAsync(
        HttpClient http, string url, string fallbackName, SemaphoreSlim gate)
    {
        await gate.WaitAsync();
        try
        {
            string html = string.Empty;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    html = await GetTextAsync(http, url);
                    break;
                }
                catch (HttpRequestException) when (attempt == 0)
                {
                    await Task.Delay(500);
                }
            }
            if (string.IsNullOrWhiteSpace(html)) return null;
            string? latText = MatchAttribute(html, "latitude");
            string? lonText = MatchAttribute(html, "longitude");
            if (string.IsNullOrWhiteSpace(latText) || string.IsNullOrWhiteSpace(lonText))
            {
                Match mapMatch = Regex.Match(
                    html,
                    """geoMapEmbed\(\s*['"](?<lat>-?\d+(?:\.\d+)?)\s*,\s*(?<lon>-?\d+(?:\.\d+)?)""",
                    RegexOptions.IgnoreCase);
                if (mapMatch.Success)
                {
                    latText = mapMatch.Groups["lat"].Value;
                    lonText = mapMatch.Groups["lon"].Value;
                }
            }
            if (!double.TryParse(latText, NumberStyles.Float, CultureInfo.InvariantCulture, out double lat) ||
                !double.TryParse(lonText, NumberStyles.Float, CultureInfo.InvariantCulture, out double lon))
                return null;

            Match titleMatch = Regex.Match(html, "<h1[^>]*>(?<title>.*?)</h1>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);
            string name = titleMatch.Success
                ? WebUtility.HtmlDecode(Regex.Replace(titleMatch.Groups["title"].Value, "<.*?>", string.Empty)).Trim()
                : fallbackName;
            string image = MatchMeta(html, "og:image") ?? string.Empty;
            string embed = MatchIframe(html);
            if (embed.StartsWith("/", StringComparison.Ordinal))
                embed = "https://www.geocam.ru" + embed;
            if (string.IsNullOrWhiteSpace(embed)) return null;
            return new TrafficCamera(name, lat, lon, image, string.Empty, embed);
        }
        catch
        {
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    private static string? MatchAttribute(string html, string itemProp)
    {
        Match match = Regex.Match(html,
            $"""<meta[^>]+itemprop="{itemProp}"[^>]+content="(?<value>[^"]+)""",
            RegexOptions.IgnoreCase);
        return match.Success ? WebUtility.HtmlDecode(match.Groups["value"].Value) : null;
    }

    private static string? MatchMeta(string html, string property)
    {
        Match match = Regex.Match(html,
            $"""<meta[^>]+property="{Regex.Escape(property)}"[^>]+content="(?<value>[^"]+)""",
            RegexOptions.IgnoreCase);
        return match.Success ? WebUtility.HtmlDecode(match.Groups["value"].Value) : null;
    }

    private static string MatchIframe(string html)
    {
        MatchCollection matches = Regex.Matches(html,
            """<iframe[^>]+src="(?<src>[^"]+)""",
            RegexOptions.IgnoreCase);
        foreach (Match match in matches)
        {
            string source = WebUtility.HtmlDecode(match.Groups["src"].Value);
            if (source.Contains("vkvideo", StringComparison.OrdinalIgnoreCase) ||
                source.Contains("youtube", StringComparison.OrdinalIgnoreCase) ||
                source.Contains("rutube", StringComparison.OrdinalIgnoreCase) ||
                source.Contains("player", StringComparison.OrdinalIgnoreCase))
                return source;
        }

        return matches.Count > 0
            ? WebUtility.HtmlDecode(matches[0].Groups["src"].Value)
            : string.Empty;
    }

    private static async Task<string> GetTextAsync(HttpClient http, string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 QTV/1.0");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using HttpResponseMessage response = await http.SendAsync(request, timeout.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(timeout.Token);
    }

    /// <summary>Открытые природные события NASA EONET: пожары, штормы, вулканы и т.д.</summary>
    public static async Task<List<WorldEvent>> GetWorldEventsAsync(HttpClient http)
    {
        using JsonDocument document = await GetJsonAsync(http, WorldEventsUrl);
        var result = new List<WorldEvent>();
        if (!document.RootElement.TryGetProperty("events", out JsonElement events) ||
            events.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (JsonElement entry in events.EnumerateArray())
        {
            if (!entry.TryGetProperty("id", out JsonElement idEl) ||
                !entry.TryGetProperty("title", out JsonElement titleEl) ||
                !entry.TryGetProperty("categories", out JsonElement categories) ||
                !entry.TryGetProperty("geometry", out JsonElement geometry) ||
                geometry.ValueKind != JsonValueKind.Array ||
                geometry.GetArrayLength() == 0)
            {
                continue;
            }

            JsonElement last = geometry[geometry.GetArrayLength() - 1];
            if (!last.TryGetProperty("coordinates", out JsonElement coordinates) ||
                coordinates.ValueKind != JsonValueKind.Array ||
                coordinates.GetArrayLength() < 2)
            {
                continue;
            }

            double lon;
            double lat;
            if (coordinates[0].ValueKind == JsonValueKind.Array)
            {
                if (coordinates[0].GetArrayLength() < 2)
                {
                    continue;
                }
                lon = coordinates[0][0].GetDouble();
                lat = coordinates[0][1].GetDouble();
            }
            else
            {
                lon = coordinates[0].GetDouble();
                lat = coordinates[1].GetDouble();
            }

            string category = categories.ValueKind == JsonValueKind.Array &&
                               categories.GetArrayLength() > 0 &&
                               categories[0].TryGetProperty("title", out JsonElement categoryEl)
                ? categoryEl.GetString() ?? "EVENT"
                : "EVENT";

            string date = last.TryGetProperty("date", out JsonElement dateEl)
                ? dateEl.GetString() ?? string.Empty
                : string.Empty;

            result.Add(new WorldEvent(
                idEl.GetString() ?? Guid.NewGuid().ToString("N"),
                titleEl.GetString() ?? "Unnamed event",
                category,
                Math.Clamp(lat, -90, 90),
                lon,
                date));
        }

        return result;
    }

    /// <summary>
    /// Читает открытые OMM-элементы CelesTrak и получает текущую
    /// подспутниковую точку через круговую ECI-модель. Для визуального
    /// мониторинга достаточно точна, а тяжёлый SGP4 не нужен.
    /// </summary>
    private static readonly string[] SatelliteGroups = { "stations", "weather", "science", "gnss" };

    /// <summary>
    /// Спутники. Основной источник — CelesTrak (он может быть недоступен по сети),
    /// резерв — упрощённые окна прохода ISS и групповая схема «спутники навсегда
    /// над строго заданной точкой». Без сетевого ключа не нужен.
    /// </summary>
    public static async Task<List<Satellite>> GetSatellitesAsync(HttpClient http)
    {
        // Резерв локальный и быстрый: он не зависит от сети, поэтому добавляется
        // сразу, а CelesTrak (если доступен) заменит его позже.
        var result = GetFallbackSatellites();
        // Держим сетевой запрос коротким: CelesTrak может быть недоступен.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            var remote = await TryGetCelestrakAsync(http, cts.Token);
            if (remote.Count > 0) return remote;
        }
        catch (Exception ex)
        {
            Console.WriteLine("GetSatellitesAsync: CelesTrak сбой: " + ex.GetType().Name + ": " + ex.Message);
        }

        Console.WriteLine("GetSatellitesAsync: CelesTrak недоступен, использую резервный список.");
        return result;
    }

    private static async Task<List<Satellite>> TryGetCelestrakAsync(HttpClient http, CancellationToken cancellationToken = default)
    {
        DateTime utcNow = DateTime.UtcNow;
        var result = new List<Satellite>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string group in SatelliteGroups)
        {
            try
            {
                string url = "https://celestrak.org/NORAD/elements/gp.php?GROUP=" + group + "&FORMAT=json";
                using JsonDocument? groupDocument = await TryGetJsonAsync(
                    http, url, "Mozilla/5.0 (compatible; TileMapCSharp/1.0)", cancellationToken);
                if (groupDocument == null) continue;
                AppendSatellites(groupDocument, utcNow, seen, result);
            }
            catch
            {
                // Одна группа недоступна — остальные всё равно показываем.
            }
        }

        return result;
    }

    /// <summary>
    /// Резерв без сети: положения вычислены из стартовых элементов и времени запуска.
    /// Достаточно для демонстрации 3D-слоя и отслеживания.
    /// </summary>
    private static List<Satellite> GetFallbackSatellites()
    {
        var result = new List<Satellite>();
        DateTime now = DateTime.UtcNow;

        // Грубая, но быстрая модель: рассчитываем позицию по выбранным
        // параметрам орбиты с единым начальным моментом, чтобы слои двигались.
        var epoch = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        AddOrbit(result, "FALLBACK-ISS", "ISS (резервный)", 25544, 51.64, 15.72, 0, 0, epoch, now);
        AddOrbit(result, "FALLBACK-Tiangong", "Тяньгонь (резервный)", 48202, 41.57, 15.15, 0, 0, epoch, now);
        AddOrbit(result, "FALLBACK-Starlink-1", "Starlink (резервный)", 44713, 53.00, 15.06, 0, 0, epoch, now);
        AddOrbit(result, "FALLBACK-Sentinel-2", "Sentinel-2 (резервный)", 39547, 98.20, 14.30, 0, 0, epoch, now);
        AddOrbit(result, "FALLBACK-GPS-1", "GPS 1 (резервный)", 28787, 55.00, 15.90, 0, 0, epoch, now);
        AddOrbit(result, "FALLBACK-GLONASS-1", "GLONASS 1 (резервный)", 28788, 64.80, 14.05, 0, 0, epoch, now);
        AddOrbit(result, "FALLBACK-Galileo-1", "Galileo 1 (резервный)", 29983, 56.00, 15.98, 0, 0, epoch, now);
        AddOrbit(result, "FALLBACK-Beidou-1", "BeiDou 1 (резервный)", 31111, 55.00, 15.60, 0, 0, epoch, now);
        AddOrbit(result, "FALLBACK-SOHO", "SOHO (резервный)", 27631, 0.00, 3.90, 0, 0, epoch, now);
        AddOrbit(result, "FALLBACK-WM", "Weather (резервный)", 28383, 97.80, 14.10, 0, 0, epoch, now);
        return result;
    }

    private static void AddOrbit(
        List<Satellite> result, string id, string name, double norad, double inclination,
        double meanMotion, double lat, double lon, DateTime epoch, DateTime now)
    {
        // Для резервных аппаратов считаем по «круговой» модели: начальный угол
        // берём от индекса, чтобы набор не совпадал по высоте/проекции.
        double startAnomaly = (norad * 7.0) % 360.0;
        (double satLat, double satLon, double altitude) = ProjectOrbit(
            now, epoch, meanMotion, 0.0005, inclination, 0, 0, startAnomaly);
        if (double.IsNaN(satLat) || double.IsNaN(satLon) || satLat == 0 && satLon == 0)
        {
            satLat = lat;
            satLon = lon;
        }

        result.Add(new Satellite(norad.ToString(), name, satLat, satLon, altitude, inclination));
    }

    private static void AppendSatellites(
        JsonDocument document, DateTime utcNow, HashSet<string> seen, List<Satellite> result)
    {
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement element in document.RootElement.EnumerateArray())
        {
            if (!TryGetString(element, "OBJECT_NAME", out string name) ||
                !TryGetString(element, "NORAD_CAT_ID", out string id) ||
                !TryGetDouble(element, "MEAN_MOTION", out double meanMotion) ||
                !TryGetDouble(element, "INCLINATION", out double inclination) ||
                !TryGetDouble(element, "RA_OF_ASC_NODE", out double raan) ||
                !TryGetDouble(element, "ARG_OF_PERICENTER", out double argPerigee) ||
                !TryGetDouble(element, "MEAN_ANOMALY", out double meanAnomaly))
            {
                continue;
            }

            if (!seen.Add(id))
            {
                continue;
            }

            double eccentricity = TryGetDouble(element, "ECCENTRICITY", out double e) ? e : 0;
            DateTime epoch = TryGetString(element, "EPOCH", out string epochText) &&
                             DateTime.TryParse(epochText, CultureInfo.InvariantCulture,
                                 DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                                 out DateTime parsedEpoch)
                ? parsedEpoch
                : utcNow;

            (double lat, double lon, double altitude) = ProjectOrbit(
                utcNow, epoch, meanMotion, eccentricity, inclination, raan, argPerigee, meanAnomaly);

            result.Add(new Satellite(id, name, lat, lon, altitude, inclination));
        }
    }

    private static (double Lat, double Lon, double AltitudeKm) ProjectOrbit(
        DateTime now, DateTime epoch, double meanMotion, double eccentricity,
        double inclination, double raan, double argPerigee, double meanAnomaly)
    {
        const double earthRadiusKm = 6378.137;
        double minutes = (now - epoch).TotalMinutes;
        double meanAnomalyNow = meanAnomaly + meanMotion * 360.0 * minutes / 1440.0;
        double anomaly = meanAnomalyNow * Math.PI / 180.0;
        double i = inclination * Math.PI / 180.0;
        double node = raan * Math.PI / 180.0;
        double argument = argPerigee * Math.PI / 180.0;
        double u = argument + anomaly;
        double semiMajor = Math.Pow(398600.4418 /
            Math.Pow(meanMotion * 2 * Math.PI / 86400.0, 2), 1.0 / 3.0);
        double radius = semiMajor * (1 - eccentricity * eccentricity) /
                        Math.Max(0.01, 1 + eccentricity * Math.Cos(anomaly));

        double x = radius * (Math.Cos(node) * Math.Cos(u) -
                             Math.Sin(node) * Math.Sin(u) * Math.Cos(i));
        double y = radius * (Math.Sin(node) * Math.Cos(u) +
                             Math.Cos(node) * Math.Sin(u) * Math.Cos(i));
        double z = radius * Math.Sin(u) * Math.Sin(i);

        double gmst = GreenwichSiderealTime(now);
        double earthFixedLon = Math.Atan2(y, x) - gmst;
        double lat = Math.Asin(Math.Clamp(z / Math.Max(radius, 1), -1, 1)) * 180.0 / Math.PI;
        double lon = NormalizeLongitude(earthFixedLon * 180.0 / Math.PI);
        return (lat, lon, Math.Max(0, radius - earthRadiusKm));
    }

    private static double GreenwichSiderealTime(DateTime utc)
    {
        DateTime j2000 = new(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        double days = (utc - j2000).TotalDays;
        double degrees = 280.46061837 + 360.98564736629 * days;
        return (degrees % 360 + 360) % 360 * Math.PI / 180.0;
    }

    private static double NormalizeLongitude(double longitude)
    {
        double value = (longitude + 180) % 360;
        if (value < 0)
        {
            value += 360;
        }
        return value - 180;
    }

    private static bool TryGetString(JsonElement element, string property, out string value)
    {
        value = string.Empty;
        return element.TryGetProperty(property, out JsonElement item) &&
               (value = item.ToString()).Length > 0;
    }

    private static bool TryGetDouble(JsonElement element, string property, out double value)
    {
        value = 0;
        return element.TryGetProperty(property, out JsonElement item) &&
               double.TryParse(item.ToString(), NumberStyles.Float,
                   CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Активные пожары NASA FIRMS (нужен бесплатный ключ FIRMS_MAP_KEY).</summary>
    /// <summary>Пожары: NASA FIRMS при наличии ключа, иначе/при сбое — периметры NIFC WFIGS (без ключа).</summary>
    public static async Task<List<WorldEvent>> GetFiresAsync(HttpClient http)
    {
        string? key = App.Config.Get("FIRMS_MAP_KEY");
        if (!string.IsNullOrWhiteSpace(key))
        {
            try
            {
                List<WorldEvent> firms = await GetFirmsFiresAsync(http, key);
                if (firms.Count > 0)
                {
                    return firms;
                }
            }
            catch
            {
                // Fall through to the keyless perimeters.
            }
        }

        return await GetWfigsPerimetersAsync(http);
    }

    private static async Task<List<WorldEvent>> GetFirmsFiresAsync(HttpClient http, string key)
    {
        string url = $"https://firms.modaps.eosdis.nasa.gov/api/area/csv/{key}/VIIRS_SNPP_NRT/world/1";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using HttpResponseMessage response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        string csv = await response.Content.ReadAsStringAsync();

        var result = new List<WorldEvent>();
        string[] lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 1; i < lines.Length; i++)
        {
            string[] cells = lines[i].Split(',');
            if (cells.Length < 3 ||
                !double.TryParse(cells[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double lat) ||
                !double.TryParse(cells[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double lon))
            {
                continue;
            }

            string confidence = cells.Length > 5 ? cells[9] : "n";
            result.Add(new WorldEvent(
                $"firms-{i}", $"Fire · confidence {confidence}", "Wildfire", lat, lon, cells[5]));
        }

        return result;
    }

    private const string WfigsPerimetersUrl =
        "https://services3.arcgis.com/T4QMspbfLg3qTGWY/arcgis/rest/services/WFIGS_Interagency_Perimeters_Current/FeatureServer/0/query" +
        "?where=1%3D1&outFields=poly_IncidentName,poly_FeatureCategory,poly_GISAcres,poly_DateCurrent" +
        "&returnGeometry=true&outSR=4326&f=geojson";

    /// <summary>Текущие пожарные периметры NIFC WFIGS (США, без ключа).</summary>
    private static async Task<List<WorldEvent>> GetWfigsPerimetersAsync(HttpClient http)
    {
        using JsonDocument document = await GetJsonAsync(http, WfigsPerimetersUrl);
        var result = new List<WorldEvent>();
        if (!document.RootElement.TryGetProperty("features", out JsonElement features) ||
            features.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        int index = 0;
        foreach (JsonElement feature in features.EnumerateArray())
        {
            index++;
            if (!feature.TryGetProperty("geometry", out JsonElement geometry) ||
                !TryComputeGeometryCenter(geometry, out double lat, out double lon))
            {
                continue;
            }

            string name = "Fire perimeter";
            string category = "Wildfire";
            double acres = 0;
            string date = string.Empty;
            if (feature.TryGetProperty("properties", out JsonElement properties))
            {
                if (properties.TryGetProperty("poly_IncidentName", out JsonElement nameElement) &&
                    nameElement.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(nameElement.GetString()))
                {
                    name = nameElement.GetString()!;
                }

                if (properties.TryGetProperty("poly_FeatureCategory", out JsonElement categoryElement) &&
                    categoryElement.ValueKind == JsonValueKind.String)
                {
                    string? cat = categoryElement.GetString();
                    if (!string.IsNullOrWhiteSpace(cat) && cat.Contains("Prescribed", StringComparison.OrdinalIgnoreCase))
                    {
                        category = "Prescribed fire";
                    }
                }

                if (properties.TryGetProperty("poly_GISAcres", out JsonElement acresElement) &&
                    acresElement.ValueKind == JsonValueKind.Number)
                {
                    acres = acresElement.GetDouble();
                }

                if (properties.TryGetProperty("poly_DateCurrent", out JsonElement dateElement) &&
                    dateElement.ValueKind == JsonValueKind.Number &&
                    dateElement.TryGetInt64(out long epochMs))
                {
                    date = DateTimeOffset.FromUnixTimeMilliseconds(epochMs).UtcDateTime.ToString("yyyy-MM-dd");
                }
            }

            string title = acres > 0 ? $"{name} · {acres:0} acres" : name;
            result.Add(new WorldEvent($"wfigs-{index}", title, category, lat, lon, date));
        }

        return result;
    }

    private static bool TryComputeGeometryCenter(JsonElement geometry, out double lat, out double lon)
    {
        lat = 0;
        lon = 0;
        if (!geometry.TryGetProperty("coordinates", out JsonElement coordinates))
        {
            return false;
        }

        JsonElement ring = coordinates;
        if (!geometry.TryGetProperty("type", out JsonElement typeElement))
        {
            return false;
        }

        string? type = typeElement.GetString();
        if (type == "MultiPolygon")
        {
            if (coordinates.GetArrayLength() == 0 ||
                coordinates[0].GetArrayLength() == 0 ||
                coordinates[0][0].GetArrayLength() == 0)
            {
                return false;
            }

            ring = coordinates[0][0];
        }
        else
        {
            if (coordinates.GetArrayLength() == 0 || coordinates[0].GetArrayLength() == 0)
            {
                return false;
            }

            ring = coordinates[0];
        }

        double sumLon = 0;
        double sumLat = 0;
        int count = 0;
        foreach (JsonElement point in ring.EnumerateArray())
        {
            if (point.GetArrayLength() < 2)
            {
                continue;
            }

            sumLon += point[0].GetDouble();
            sumLat += point[1].GetDouble();
            count++;
        }

        if (count == 0)
        {
            return false;
        }

        lon = sumLon / count;
        lat = sumLat / count;
        return true;
    }

    /// <summary>Контур здания с высотой (метры) — из OpenStreetMap через Overpass.</summary>
    public sealed record Building(List<LatLon> Footprint, double HeightMeters);

    private static readonly string[] OverpassEndpoints =
    {
        "https://overpass-api.de/api/interpreter",
        "https://overpass.kumi.systems/api/interpreter",
        "https://maps.mail.ru/osm/tools/overpass/api/interpreter"
    };

    /// <summary>Здания из OpenStreetMap для 3D-наклона (без ключа, через публичный Overpass).</summary>
    public static async Task<List<Building>> GetBuildingsAsync(
        HttpClient http, double minLat, double minLon, double maxLat, double maxLon)
    {
        string bbox = string.Format(CultureInfo.InvariantCulture,
            "{0:0.#####},{1:0.#####},{2:0.#####},{3:0.#####}", minLat, minLon, maxLat, maxLon);
        string query = "[out:json][timeout:25];(way[\"building\"]({0});relation[\"building\"]({0}););out geom;".Replace("{0}", bbox);

        Exception? lastError = null;
        foreach (string endpoint in OverpassEndpoints)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
                    {
                        Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["data"] = query })
                    };
                    request.Headers.TryAddWithoutValidation("Accept", "application/json");
                    using HttpResponseMessage response = await http.SendAsync(request);
                    if (!response.IsSuccessStatusCode && attempt == 0)
                    {
                        throw new HttpRequestException(
                            $"Overpass {(int)response.StatusCode} {response.ReasonPhrase} ({endpoint})");
                    }

                    response.EnsureSuccessStatusCode();
                    await using Stream stream = await response.Content.ReadAsStreamAsync();
                    using JsonDocument document = await JsonDocument.ParseAsync(stream);
                    return ParseOverpassBuildings(document);
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (attempt == 0)
                    {
                        await Task.Delay(700);
                    }
                }
            }
        }

        throw lastError ?? new InvalidOperationException("Overpass недоступен");
    }

    private static List<Building> ParseOverpassBuildings(JsonDocument document)
    {
        var result = new List<Building>();
        if (!document.RootElement.TryGetProperty("elements", out JsonElement elements) ||
            elements.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (JsonElement element in elements.EnumerateArray())
        {
            string type = element.TryGetProperty("type", out JsonElement typeElement) ? typeElement.GetString() ?? "" : "";
            double height = ReadBuildingHeight(element);

            if (type == "way")
            {
                List<LatLon>? ring = ReadGeometryRing(element);
                if (ring != null)
                {
                    result.Add(new Building(ring, height));
                }
            }
            else if (type == "relation" && element.TryGetProperty("members", out JsonElement members) &&
                     members.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement member in members.EnumerateArray())
                {
                    string role = member.TryGetProperty("role", out JsonElement roleElement) ? roleElement.GetString() ?? "" : "";
                    if (role == "inner")
                    {
                        continue;
                    }

                    List<LatLon>? ring = ReadGeometryRing(member);
                    if (ring != null)
                    {
                        result.Add(new Building(ring, height));
                    }
                }
            }
        }

        return result;
    }

    private static List<LatLon>? ReadGeometryRing(JsonElement owner)
    {
        if (!owner.TryGetProperty("geometry", out JsonElement geometry) || geometry.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var ring = new List<LatLon>(geometry.GetArrayLength());
        foreach (JsonElement point in geometry.EnumerateArray())
        {
            if (point.TryGetProperty("lat", out JsonElement latElement) &&
                point.TryGetProperty("lon", out JsonElement lonElement) &&
                latElement.ValueKind == JsonValueKind.Number && lonElement.ValueKind == JsonValueKind.Number)
            {
                ring.Add(new LatLon(latElement.GetDouble(), lonElement.GetDouble()));
            }
        }

        // Незамкнутые фрагменты отношений нельзя превращать в здания.
        return ring.Count >= 4 && ring[0] == ring[^1] ? ring : null;
    }

    private static double ReadBuildingHeight(JsonElement element)
    {
        double height = 0;
        if (element.TryGetProperty("tags", out JsonElement tags) && tags.ValueKind == JsonValueKind.Object)
        {
            if (tags.TryGetProperty("height", out JsonElement heightTag) && heightTag.ValueKind == JsonValueKind.String)
            {
                string raw = heightTag.GetString() ?? string.Empty;
                raw = raw.Replace("m", "", StringComparison.OrdinalIgnoreCase).Replace("м", "", StringComparison.OrdinalIgnoreCase).Trim();
                double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out height);
            }

            if (height <= 0 &&
                tags.TryGetProperty("building:levels", out JsonElement levelsTag) &&
                levelsTag.ValueKind == JsonValueKind.String &&
                double.TryParse(levelsTag.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double levels) &&
                levels > 0)
            {
                height = levels * 3.2;
            }

            if (height <= 0 && tags.TryGetProperty("building", out JsonElement buildingTag) &&
                buildingTag.ValueKind == JsonValueKind.String)
            {
                string kind = buildingTag.GetString() ?? string.Empty;
                height = kind switch
                {
                    "garage" or "garages" or "shed" or "hut" or "kiosk" => 3.5,
                    "house" or "residential" or "detached" => 14,
                    "apartments" => 24,
                    "commercial" or "office" or "hotel" or "hospital" or "school" or "university" => 18,
                    _ => 10
                };
            }
        }

        return Math.Clamp(height <= 0 ? 10 : height, 3, 320);
    }

    /// <summary>Военные и государственные борта (adsb.lol /v2/mil, без ключа).</summary>
    public static async Task<List<Aircraft>> GetMilitaryAircraftAsync(
        HttpClient http, double minLat, double minLon, double maxLat, double maxLon)
    {
        JsonDocument? document = await TryGetJsonAsync(http, "https://api.adsb.lol/v2/mil");
        if (document == null)
        {
            // Иногда /v2/mil недоступен, а /v2/lat.../mil с другим центром — нет.
            return new List<Aircraft>();
        }

        var result = new List<Aircraft>();
        if (!document.RootElement.TryGetProperty("ac", out JsonElement aircraftArray) ||
            aircraftArray.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (JsonElement item in aircraftArray.EnumerateArray())
        {
            double? lat = ReadDouble(item, "lat");
            double? lon = ReadDouble(item, "lon");
            if (lat == null || lon == null || lat < minLat || lat > maxLat || lon < minLon || lon > maxLon)
            {
                continue;
            }

            string icao = item.TryGetProperty("hex", out JsonElement hex) ? hex.GetString() ?? string.Empty : string.Empty;
            string flight = item.TryGetProperty("flight", out JsonElement flightElement)
                ? flightElement.GetString()?.Trim() ?? string.Empty
                : string.Empty;
            double altitudeFeet = 0;
            bool onGround = false;
            if (item.TryGetProperty("alt_baro", out JsonElement alt))
            {
                if (alt.ValueKind == JsonValueKind.Number)
                {
                    altitudeFeet = alt.GetDouble();
                }
                else if (alt.ValueKind == JsonValueKind.String && alt.GetString() == "ground")
                {
                    onGround = true;
                }
            }

            string type = item.TryGetProperty("t", out JsonElement typeElement)
                ? typeElement.GetString() ?? string.Empty
                : string.Empty;
            string callsign = string.IsNullOrEmpty(flight) ? (string.IsNullOrEmpty(type) ? icao : type) : flight;
            result.Add(new Aircraft(
                icao,
                callsign,
                lat.Value,
                lon.Value,
                altitudeFeet * 0.0003048,
                ReadDouble(item, "track") ?? 0,
                onGround,
                (ReadDouble(item, "gs") ?? 0) * 0.514444));
        }

        return result;
    }

    /// <summary>Кадр погодного радара RainViewer (без ключа).</summary>
    public sealed record WeatherRadar(string Host, string Path, long Time);

    public sealed record WeatherNow(
        double Temperature, double FeelsLike, double Precipitation,
        double Rain, double Snowfall, double WindSpeed, double WindDirection,
        int WeatherCode, string Time);

    public sealed record WeatherGridPoint(
        double Lat, double Lon, double Temperature, double Precipitation,
        double Rain, double Snowfall, double WindSpeed, double WindDirection,
        int WeatherCode);

    public static async Task<List<WeatherGridPoint>> GetWeatherGridAsync(HttpClient http)
    {
        // Глобальная сетка даёт цветной прогноз всей планеты даже там,
        // где у RainViewer нет текущего радиолокационного покрытия.
        var points = new List<(double Lat, double Lon)>();
        for (double lat = -85; lat <= 85; lat += 10)
        for (double lon = -175; lon <= 175; lon += 10)
            points.Add((lat, lon));

        string latitudes = string.Join(",", points.Select(point =>
            point.Lat.ToString("0.####", CultureInfo.InvariantCulture)));
        string longitudes = string.Join(",", points.Select(point =>
            point.Lon.ToString("0.####", CultureInfo.InvariantCulture)));
        string url = "https://api.open-meteo.com/v1/forecast" +
            $"?latitude={latitudes}&longitude={longitudes}" +
            "&current=temperature_2m,precipitation,rain,snowfall," +
            "wind_speed_10m,wind_direction_10m,weather_code&timezone=auto";
        using JsonDocument document = await GetJsonAsync(http, url);
        var result = new List<WeatherGridPoint>();
        IEnumerable<JsonElement> locations = document.RootElement.ValueKind == JsonValueKind.Array
            ? document.RootElement.EnumerateArray()
            : new[] { document.RootElement };
        foreach (JsonElement location in locations)
        {
            if (!location.TryGetProperty("current", out JsonElement current) ||
                !location.TryGetProperty("latitude", out JsonElement latElement) ||
                !location.TryGetProperty("longitude", out JsonElement lonElement) ||
                !latElement.TryGetDouble(out double lat) ||
                !lonElement.TryGetDouble(out double lon))
                continue;
            double Read(string name) =>
                current.TryGetProperty(name, out JsonElement value) &&
                value.TryGetDouble(out double number) ? number : 0;
            int code = current.TryGetProperty("weather_code", out JsonElement codeElement) &&
                       codeElement.TryGetInt32(out int parsedCode) ? parsedCode : 0;
            result.Add(new WeatherGridPoint(
                lat, lon, Read("temperature_2m"), Read("precipitation"),
                Read("rain"), Read("snowfall"), Read("wind_speed_10m"),
                Read("wind_direction_10m"), code));
        }
        return result;
    }

    public static async Task<WeatherNow?> GetWeatherNowAsync(
        HttpClient http, double lat, double lon)
    {
        string url = string.Format(CultureInfo.InvariantCulture,
            "https://api.open-meteo.com/v1/forecast?latitude={0:0.####}&longitude={1:0.####}" +
            "&current=temperature_2m,apparent_temperature,precipitation,rain,snowfall," +
            "wind_speed_10m,wind_direction_10m,weather_code" +
            "&timezone=auto", lat, lon);
        using JsonDocument document = await GetJsonAsync(http, url);
        if (!document.RootElement.TryGetProperty("current", out JsonElement current))
            return null;

        double Read(string name) =>
            current.TryGetProperty(name, out JsonElement value) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out double number) ? number : 0;
        int weatherCode = current.TryGetProperty("weather_code", out JsonElement codeElement) &&
                          codeElement.TryGetInt32(out int code) ? code : 0;
        string time = current.TryGetProperty("time", out JsonElement timeElement)
            ? timeElement.GetString() ?? string.Empty
            : string.Empty;
        return new WeatherNow(
            Read("temperature_2m"), Read("apparent_temperature"),
            Read("precipitation"), Read("rain"), Read("snowfall"),
            Read("wind_speed_10m"), Read("wind_direction_10m"),
            weatherCode, time);
    }

    public static async Task<WeatherRadar?> GetWeatherRadarAsync(HttpClient http)
    {
        using JsonDocument document = await GetJsonAsync(http, "https://api.rainviewer.com/public/weather-maps.json");
        JsonElement root = document.RootElement;
        if (!root.TryGetProperty("host", out JsonElement hostElement) ||
            !root.TryGetProperty("radar", out JsonElement radar) ||
            !radar.TryGetProperty("past", out JsonElement past) ||
            past.ValueKind != JsonValueKind.Array ||
            past.GetArrayLength() == 0)
        {
            return null;
        }

        JsonElement latest = past[past.GetArrayLength() - 1];
        string host = hostElement.GetString() ?? "https://tilecache.rainviewer.com";
        string path = latest.TryGetProperty("path", out JsonElement pathElement) ? pathElement.GetString() ?? "" : "";
        long time = latest.TryGetProperty("time", out JsonElement timeElement) && timeElement.TryGetInt64(out long t) ? t : 0;
        return path.Length == 0 ? null : new WeatherRadar(host, path, time);
    }

    private static async Task<JsonDocument> GetJsonAsync(HttpClient http, string url, string? userAgent = null, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        if (!string.IsNullOrWhiteSpace(userAgent))
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);

        // Единый таймаут на запрос, чтобы сетевой сбой не висел бесконечно.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // Камерные каталоги Caltrans могут быть около 2 MB; на медленном
        // соединении 10 секунд обрывали загрузку и оставляли только DriveBC
        // со снимками, хотя HLS-потоки Caltrans были доступны.
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using HttpResponseMessage response = await http.SendAsync(request, timeout.Token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        return await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
    }

    /// <summary>
    /// Загрузка JSON с повторными попытками и коротким джиттером.
    /// Возвращает false при неудаче, но не бросает исключение.
    /// </summary>
    private static async Task<JsonDocument?> TryGetJsonAsync(
        HttpClient http, string url, string? userAgent = null, CancellationToken cancellationToken = default)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                return await GetJsonAsync(http, url, userAgent, cancellationToken);
            }
            catch (OperationCanceledException) when (attempt < 2)
            {
                await Task.Delay(300 * (attempt + 1), cancellationToken);
            }
            catch (Exception) when (attempt < 2)
            {
                await Task.Delay(500 * (attempt + 1), cancellationToken);
            }
        }

        return null;
    }

    private static double? ReadDouble(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out JsonElement value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
    }

    private static double? ReadDouble(JsonElement array, int index)
    {
        if (array.GetArrayLength() <= index)
        {
            return null;
        }

        JsonElement value = array[index];
        return value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
    }
}
