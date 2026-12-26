using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace StudentVpn.Core;

/// <summary>
/// Converts the formats commonly returned by VPN providers into the JSON
/// expected by the bundled Xray/Ferrum engine.
/// </summary>
public static class SubscriptionImporter
{
    // Bootstrap addresses are used only when Android DNS is unavailable.
    // The original hostname is still kept for HTTPS SNI/Host routing.
    static readonly IReadOnlyDictionary<string, string> BootstrapAddresses =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["nl.qweesvpn.online"] = "89.125.42.168"
        };

    static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(20)
    };
    const int MaxSubscriptionBytes = 2 * 1024 * 1024;

    public sealed record ImportedEndpoint(string Name, string Configuration);

    public static async Task<IReadOnlyList<ImportedEndpoint>> ImportAsync(
        string input,
        CancellationToken cancellationToken = default)
    {
        var value = input.Trim();
        if (value.StartsWith('{'))
            return [new ImportedEndpoint("JSON-конфигурация", ValidateJson(value))];

        var content = value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                      value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? await DownloadSubscriptionAsync(value, cancellationToken)
            : value;

        content = DecodeSubscription(content);
        if (content.TrimStart().StartsWith('{'))
            return [new ImportedEndpoint("JSON-конфигурация", ValidateJson(content))];

        var endpoints = ExtractUris(content)
            .Select(uri => new ImportedEndpoint(DisplayName(uri), uri))
            .ToList();

        if (endpoints.Count == 0 && IsSupportedUri(content))
            endpoints.Add(new ImportedEndpoint(DisplayName(content), content));

        if (endpoints.Count == 0)
            throw new FormatException(
                "Подписка не содержит VLESS, VMess, Trojan или Shadowsocks-конфигурацию.");
        return endpoints;
    }

    static async Task<string> DownloadSubscriptionAsync(
        string address,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await Http.GetAsync(
                address, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            return await ReadLimitedAsync(response, cancellationToken);
        }
        catch (HttpRequestException)
        {
            // Some Android emulators expose a broken DNS resolver. Resolve the
            // subscription host through Cloudflare DoH and reconnect by IP while
            // retaining the original URI (Host/SNI).
            var uri = new Uri(address);
            var ip = await ResolveWithDohAsync(uri.Host, cancellationToken);
            if (string.IsNullOrWhiteSpace(ip))
                throw new HttpRequestException(
                    $"Не удалось определить IP-адрес сервера подписки: {uri.Host}");

            var handler = new SocketsHttpHandler
            {
                ConnectCallback = async (_, token) =>
                {
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                    await socket.ConnectAsync(ip, uri.Port, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
            };

            using var fallback = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(20)
            };
            using var response = await fallback.GetAsync(
                uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            return await ReadLimitedAsync(response, cancellationToken);
        }
    }

    static async Task<string> ReadLimitedAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        var total = 0;
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            total += read;
            if (total > MaxSubscriptionBytes)
                throw new FormatException("Подписка слишком большая (лимит 2 МБ).");
            buffer.Write(chunk, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.ToArray()).Trim('\uFEFF');
    }

    static async Task<string?> ResolveWithDohAsync(
        string host,
        CancellationToken cancellationToken)
    {
        if (BootstrapAddresses.TryGetValue(host, out var bootstrapAddress))
            return bootstrapAddress;

        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback =
                HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        };
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"https://1.1.1.1/dns-query?name={Uri.EscapeDataString(host)}&type=A");
        request.Headers.TryAddWithoutValidation("Accept", "application/dns-json");
        request.Headers.Host = "cloudflare-dns.com";

        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(cancellationToken));
        if (!document.RootElement.TryGetProperty("Answer", out var answers))
            return null;

        foreach (var answer in answers.EnumerateArray())
        {
            if (answer.TryGetProperty("type", out var type) &&
                type.GetInt32() == 1 &&
                answer.TryGetProperty("data", out var data))
                return data.GetString();
        }
        return null;
    }

    public static async Task<string> ToXrayJsonAsync(
        string input,
        CancellationToken cancellationToken = default)
    {
        var endpoint = (await ImportAsync(input, cancellationToken))[0];
        return BuildConfig(endpoint.Configuration);
    }

    // Incy's native ping runs as a standalone outbound test and rejects the
    // Android TUN inbound. The long-lived startXrayWithTunFd call receives the
    // full config; pingConfig receives this stripped variant, matching
    // Hiddify's config preparation path.
    public static string WithoutTunInbound(string configurationJson)
    {
        var root = JsonNode.Parse(configurationJson)?.AsObject()
            ?? throw new FormatException("Некорректный Xray JSON.");
        if (root["inbounds"] is JsonArray inbounds)
        {
            for (var index = inbounds.Count - 1; index >= 0; index--)
            {
                if (inbounds[index] is JsonObject inbound &&
                    string.Equals(inbound["protocol"]?.GetValue<string>(),
                        "tun", StringComparison.OrdinalIgnoreCase))
                    inbounds.RemoveAt(index);
            }
        }
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    static string ValidateJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new FormatException("Конфигурация должна быть JSON-объектом.");
        return json;
    }

    static string DecodeSubscription(string content)
    {
        var value = content.Trim().Trim('\uFEFF');
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (value.StartsWith('{') || ExtractUris(value).Count > 0)
                return value;

            var compact = value.Replace("\r", "").Replace("\n", "").Replace(" ", "");
            var normalized = compact.Replace('-', '+').Replace('_', '/');
            normalized += new string('=', (4 - normalized.Length % 4) % 4);
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(normalized)).Trim('\uFEFF');
                if (decoded == value)
                    break;
                value = decoded;
            }
            catch (FormatException)
            {
                break;
            }
        }
        return value;
    }

    static IReadOnlyList<string> ExtractUris(string content)
    {
        var matches = Regex.Matches(
            content,
            @"(?i)(?:vless|vmess|trojan|ss)://[^\s]+",
            RegexOptions.CultureInvariant);
        return matches
            .Select(match => match.Value.Trim().TrimEnd(',', ';'))
            .Where(IsSupportedUri)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    static bool IsSupportedUri(string value) =>
        value.StartsWith("vless://", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("trojan://", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("ss://", StringComparison.OrdinalIgnoreCase);

    static string DisplayName(string value)
    {
        var fragment = value.Split('#', 2).ElementAtOrDefault(1);
        if (!string.IsNullOrWhiteSpace(fragment))
            return Uri.UnescapeDataString(fragment);

        if (value.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var json = Encoding.UTF8.GetString(Convert.FromBase64String(
                    PadBase64(value["vmess://".Length..])));
                return JsonNode.Parse(json)?["ps"]?.GetValue<string>() ?? "VMess-сервер";
            }
            catch
            {
                return "VMess-сервер";
            }
        }

        return value.Split(new[] { "://", "@" }, StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault()?.Split(':').FirstOrDefault() ?? "VPN-сервер";
    }

    static string BuildConfig(string uri)
    {
        var outbound = uri.StartsWith("vless://", StringComparison.OrdinalIgnoreCase)
            ? ParseVless(uri)
            : uri.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase)
                ? ParseVmess(uri)
                : uri.StartsWith("trojan://", StringComparison.OrdinalIgnoreCase)
                    ? ParseTrojan(uri)
                    : ParseShadowsocks(uri);

        var root = new JsonObject
        {
            ["log"] = new JsonObject { ["loglevel"] = "warning" },
            ["dns"] = new JsonObject
            {
                ["servers"] = new JsonArray
                {
                    "1.1.1.1",
                    "8.8.8.8"
                },
                ["queryStrategy"] = "UseIPv4"
            },
            ["inbounds"] = new JsonArray
            {
                new JsonObject
                {
                    ["protocol"] = "tun",
                    ["tag"] = "incy-native-tun",
                    ["settings"] = new JsonObject
                    {
                        ["name"] = "incy0",
                        ["mtu"] = 1500,
                        ["gateway"] = new JsonArray
                        {
                            "198.18.0.1/16",
                            "fd6e:a81b:704f:1211::1/64"
                        },
                        ["mapDns"] = new JsonObject
                        {
                            ["address"] = "198.18.0.2",
                            ["port"] = 53,
                            ["network"] = "240.0.0.0",
                            ["netmask"] = "240.0.0.0",
                            ["cacheSize"] = 1000
                        }
                    }
                }
            },
            ["outbounds"] = new JsonArray
            {
                outbound,
                new JsonObject
                {
                    ["protocol"] = "freedom",
                    ["tag"] = "direct"
                },
                new JsonObject
                {
                    ["protocol"] = "blackhole",
                    ["tag"] = "block"
                }
            },
            ["routing"] = new JsonObject
            {
                ["domainStrategy"] = "AsIs",
                ["rules"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "field",
                        ["network"] = "udp",
                        ["port"] = "443",
                        ["outboundTag"] = "block"
                    }
                }
            }
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    static JsonObject ParseVless(string value)
    {
        var uri = new Uri(value);
        var query = Query(uri);
        var stream = StreamSettings(query);
        return new JsonObject
        {
            ["tag"] = "proxy",
            ["protocol"] = "vless",
            ["settings"] = new JsonObject
            {
                ["vnext"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["address"] = uri.Host,
                        ["port"] = Port(uri),
                        ["users"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["id"] = Uri.UnescapeDataString(uri.UserInfo),
                                ["encryption"] = query.GetValueOrDefault("encryption", "none"),
                                ["flow"] = query.GetValueOrDefault("flow", "")
                            }
                        }
                    }
                }
            },
            ["streamSettings"] = stream
        };
    }

    static JsonObject ParseVmess(string value)
    {
        var encoded = value["vmess://".Length..];
        var json = Encoding.UTF8.GetString(Convert.FromBase64String(PadBase64(encoded)));
        var source = JsonNode.Parse(json)?.AsObject()
            ?? throw new FormatException("Некорректная VMess-конфигурация.");
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = source["net"]?.GetValue<string>() ?? "tcp",
            ["security"] = source["tls"]?.GetValue<string>() ?? "",
            ["sni"] = source["sni"]?.GetValue<string>() ?? source["host"]?.GetValue<string>() ?? "",
            ["path"] = source["path"]?.GetValue<string>() ?? "",
            ["host"] = source["host"]?.GetValue<string>() ?? ""
        };
        return new JsonObject
        {
            ["tag"] = "proxy",
            ["protocol"] = "vmess",
            ["settings"] = new JsonObject
            {
                ["vnext"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["address"] = source["add"]?.GetValue<string>() ?? "",
                        ["port"] = Number(source["port"]?.ToString(), 443),
                        ["users"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["id"] = source["id"]?.GetValue<string>() ?? "",
                                ["alterId"] = Number(source["aid"]?.ToString(), 0),
                                ["security"] = source["scy"]?.GetValue<string>() ?? "auto"
                            }
                        }
                    }
                }
            },
            ["streamSettings"] = StreamSettings(query)
        };
    }

    static JsonObject ParseTrojan(string value)
    {
        var uri = new Uri(value);
        var query = Query(uri);
        return new JsonObject
        {
            ["tag"] = "proxy",
            ["protocol"] = "trojan",
            ["settings"] = new JsonObject
            {
                ["servers"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["address"] = uri.Host,
                        ["port"] = Port(uri),
                        ["password"] = Uri.UnescapeDataString(uri.UserInfo)
                    }
                }
            },
            ["streamSettings"] = StreamSettings(query)
        };
    }

    static JsonObject ParseShadowsocks(string value)
    {
        var raw = value["ss://".Length..].Split('#')[0];
        string method;
        string password;
        string host;
        int port;
        if (raw.Contains('@'))
        {
            var parts = raw.Split('@', 2);
            var auth = parts[0].Contains(':')
                ? parts[0]
                : Encoding.UTF8.GetString(Convert.FromBase64String(PadBase64(parts[0])));
            var authParts = auth.Split(':', 2);
            if (authParts.Length != 2)
                throw new FormatException("Некорректная Shadowsocks-конфигурация.");
            method = authParts[0];
            password = authParts[1];
            var endpoint = parts[1].Split(':', 2);
            host = endpoint[0];
            port = Number(endpoint.ElementAtOrDefault(1), 443);
        }
        else
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(PadBase64(raw)));
            var parts = decoded.Split('@', 2);
            var auth = parts[0].Split(':', 2);
            method = auth[0];
            password = auth[1];
            var endpoint = parts[1].Split(':', 2);
            host = endpoint[0];
            port = Number(endpoint.ElementAtOrDefault(1), 443);
        }

        return new JsonObject
        {
            ["tag"] = "proxy",
            ["protocol"] = "shadowsocks",
            ["settings"] = new JsonObject
            {
                ["servers"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["address"] = host,
                        ["port"] = port,
                        ["method"] = method,
                        ["password"] = password
                    }
                }
            }
        };
    }

    static Dictionary<string, string> Query(Uri uri)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = item.Split('=', 2);
            result[Uri.UnescapeDataString(pair[0])] =
                pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : "";
        }
        return result;
    }

    static JsonObject StreamSettings(IReadOnlyDictionary<string, string> query)
    {
        var network = query.GetValueOrDefault("type", "tcp").ToLowerInvariant();
        var result = new JsonObject { ["network"] = network };
        var security = query.GetValueOrDefault("security", "");
        if (security == "reality")
        {
            result["security"] = "reality";
            result["realitySettings"] = new JsonObject
            {
                ["serverName"] = query.GetValueOrDefault("sni",
                    query.GetValueOrDefault("host", "")),
                ["fingerprint"] = query.GetValueOrDefault("fp", "chrome"),
                ["publicKey"] = query.GetValueOrDefault("pbk",
                    query.GetValueOrDefault("publicKey", "")),
                ["shortId"] = query.GetValueOrDefault("sid",
                    query.GetValueOrDefault("shortId", "")),
                ["spiderX"] = "/",
                ["show"] = false
            };
        }
        else if (security == "tls")
        {
            result["security"] = "tls";
            var tls = new JsonObject
            {
                ["serverName"] = query.GetValueOrDefault("sni",
                    query.GetValueOrDefault("host", "")),
                ["allowInsecure"] = false,
                ["fingerprint"] = query.GetValueOrDefault("fp", "chrome")
            };
            if (query.TryGetValue("alpn", out var alpn) &&
                !string.IsNullOrWhiteSpace(alpn))
            {
                tls["alpn"] = new JsonArray(
                    alpn.Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(item => JsonValue.Create(item.Trim()))
                        .ToArray());
            }

            result["tlsSettings"] = tls;
        }
        if (network == "ws")
        {
            result["wsSettings"] = new JsonObject
            {
                ["path"] = query.GetValueOrDefault("path", "/"),
                ["headers"] = new JsonObject
                {
                    ["Host"] = query.GetValueOrDefault("host",
                        query.GetValueOrDefault("sni", ""))
                }
            };
        }
        else if (network is "http" or "h2")
        {
            result["httpSettings"] = new JsonObject
            {
                ["path"] = query.GetValueOrDefault("path", "/"),
                ["host"] = new JsonArray(
                    query.GetValueOrDefault("host", "")
                        .Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(item => JsonValue.Create(item.Trim()))
                        .ToArray())
            };
        }
        else if (network == "grpc")
        {
            result["grpcSettings"] = new JsonObject
            {
                ["serviceName"] = query.GetValueOrDefault("serviceName",
                    query.GetValueOrDefault("path", "")),
                ["multiMode"] = query.GetValueOrDefault("mode", "") == "multi"
            };
        }

        if (network == "tcp" &&
            query.TryGetValue("headerType", out var headerType) &&
            headerType == "http")
        {
            result["tcpSettings"] = new JsonObject
            {
                ["header"] = new JsonObject
                {
                    ["type"] = "http",
                    ["request"] = new JsonObject
                    {
                        ["path"] = new JsonArray(
                            query.GetValueOrDefault("path", "/")
                                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                                .Select(item => JsonValue.Create(item.Trim()))
                                .ToArray()),
                        ["headers"] = new JsonObject
                        {
                            ["Host"] = new JsonArray(
                                query.GetValueOrDefault("host", "")
                                    .Split(',', StringSplitOptions.RemoveEmptyEntries)
                                    .Select(item => JsonValue.Create(item.Trim()))
                                    .ToArray())
                        }
                    }
                }
            };
        }

        return result;
    }

    static int Port(Uri uri) => uri.Port > 0 ? uri.Port : 443;

    static int Number(string? value, int fallback) =>
        int.TryParse(value, out var number) ? number : fallback;

    static string PadBase64(string value)
    {
        var normalized = value.Replace('-', '+').Replace('_', '/');
        return normalized + new string('=', (4 - normalized.Length % 4) % 4);
    }
}
