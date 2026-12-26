using System.Text.Json.Serialization;

namespace StudentVpn.Models;

public enum ProxyProtocol
{
    Vless,
    Vmess,
    Trojan,
    Shadowsocks,
    AmneziaWireGuard,
    Sstp,
    OpenConnect
}

public sealed class VpnProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Новый профиль";
    public ProxyProtocol Protocol { get; set; } = ProxyProtocol.Vless;
    public string Server { get; set; } = "";
    public int Port { get; set; } = 443;
    public string? UserId { get; set; }
    public string? Password { get; set; }
    public string? Configuration { get; set; }
    public bool IsEnabled { get; set; } = true;

    [JsonIgnore]
    public string DisplayAddress => string.IsNullOrWhiteSpace(Server)
        ? "Сервер не задан"
        : $"{Server}:{Port}";
}
