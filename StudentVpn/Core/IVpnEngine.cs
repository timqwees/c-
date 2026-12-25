using StudentVpn.Models;

namespace StudentVpn.Core;

public interface IVpnEngine : IAsyncDisposable
{
    VpnStatus Status { get; }
    Task StartAsync(VpnProfile profile, CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
    event EventHandler<VpnStatus>? StatusChanged;
}
