using StudentVpn.Models;

namespace StudentVpn.Core;

/// <summary>
/// Adapter boundary for the original Go/JNI engine.
/// The decompiled APK contains only a stripped JNI library, so the adapter
/// will be connected through an Android binding rather than unsafe guesses
/// about native symbols.
/// </summary>
public sealed class NativeIncyEngine : IVpnEngine
{
    VpnStatus status = new(VpnConnectionState.Disconnected);

    public VpnStatus Status => status;
    public event EventHandler<VpnStatus>? StatusChanged;

    public string GetEngineVersion() => IncyJniBridge.GetVersion();

    public Task StartAsync(VpnProfile profile, CancellationToken cancellationToken = default)
    {
        SetStatus(new(
            VpnConnectionState.Failed,
            "VPN-ядро ещё не подключено: требуется Android JNI binding для libgojni.so."));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        SetStatus(new(VpnConnectionState.Disconnected));
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    void SetStatus(VpnStatus value)
    {
        status = value;
        StatusChanged?.Invoke(this, value);
    }
}
