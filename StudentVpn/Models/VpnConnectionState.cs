namespace StudentVpn.Models;

public enum VpnConnectionState
{
    Disconnected,
    Preparing,
    Connecting,
    Connected,
    Disconnecting,
    Failed
}

public sealed record VpnStatus(
    VpnConnectionState State,
    string? Message = null,
    long BytesIn = 0,
    long BytesOut = 0);
