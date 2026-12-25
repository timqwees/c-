using Android.App;
using Android.Content;
using Android.Net;
using Android.OS;
using Android.Util;
using StudentVpn.Core;
using StudentVpn.Services;

namespace StudentVpn;

[Service(
    Name = "com.student.vpn.StudentVpnService",
    Exported = false,
    Permission = "android.permission.BIND_VPN_SERVICE",
    ForegroundServiceType = Android.Content.PM.ForegroundService.TypeSpecialUse)]
[IntentFilter(new[] { "android.net.VpnService" })]
public sealed class StudentVpnService : Android.Net.VpnService
{
    public const string StatusAction = "com.student.vpn.VPN_STATUS";
    public const string StatusExtra = "status";
    public const string MessageExtra = "message";
    public const string StopAction = "com.student.vpn.STOP_VPN";
    const string ChannelId = "qtv_vpn";
    const int NotificationId = 407;
    ParcelFileDescriptor? vpnInterface;
    PowerManager.WakeLock? wakeLock;
    int tunFd = -1;
    bool engineRunning;

    public override void OnCreate()
    {
        base.OnCreate();
        try
        {
            IncyJniBridge.Initialize();
            IncyJniBridge.RegisterVpnService(this);
            QtvLog.Info($"IncyCore initialized: {IncyJniBridge.GetVersion()}");
        }
        catch (Exception exception)
        {
            QtvLog.Error("Ошибка инициализации IncyCore", exception);
        }
    }

    public override StartCommandResult OnStartCommand(
        Intent? intent,
        StartCommandFlags flags,
        int startId)
    {
        try
        {
            if (intent?.Action == StopAction)
            {
                StopTunnel();
                StopSelf(startId);
                return StartCommandResult.NotSticky;
            }

            // Android may deliver a new start before the previous StopService
            // callback has completed. Hiddify tears down the old descriptor
            // before creating a new VPN interface; do the same here so a
            // reconnect never reuses a stale TUN fd.
            if (engineRunning || vpnInterface is not null || tunFd >= 0)
            {
                try
                {
                    if (engineRunning)
                        IncyJniBridge.StopXray();
                }
                catch (Exception exception)
                {
                    QtvLog.Info($"Старое ядро уже остановлено: {exception.Message}");
                }

                engineRunning = false;
                CloseDetachedTun();
                vpnInterface?.Close();
                vpnInterface = null;
            }

            StartForegroundServiceNotification("Подключение QTV…");
            AcquireTunnelWakeLock();

            if (vpnInterface is null && tunFd < 0)
            {
                var activeNetwork = GetSystemService(ConnectivityService) is ConnectivityManager
                    connectivity
                    ? connectivity.ActiveNetwork
                    : null;
                try
                {
                    SetUnderlyingNetworks(activeNetwork is null
                        ? null
                        : new[] { activeNetwork });
                }
                catch (Exception exception)
                {
                    QtvLog.Error("Не удалось назначить underlying network", exception);
                }

                var builder = new Builder(this)
                    .SetSession("QTV")
                    .SetMtu(1500)
                    .SetBlocking(true)
                    .AddAddress("172.19.0.1", 30)
                    .AddAddress("fdfe:dcba:9876::1", 126)
                    .AddRoute("0.0.0.0", 0)
                    .AddRoute("::", 0)
                    .AddDnsServer("198.18.0.2");
                // Match Hiddify's lifecycle: the VPN app itself must bypass
                // the TUN, while Incy protects the native engine sockets via
                // the registered DialerController.
                try
                {
                    builder.AddDisallowedApplication(PackageName);
                }
                catch (Android.Content.PM.PackageManager.NameNotFoundException)
                {
                    // The current package is always installed; keep startup
                    // resilient on unusual test containers.
                }
                if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
                    builder.SetMetered(false);

                var established = builder.Establish();

                if (established is null)
                    throw new InvalidOperationException(
                        "Android не выдал TUN-интерфейс. Проверьте разрешение VPN.");

                tunFd = established.DetachFd();
                established.Dispose();
                Log.Info("QTV-VPN", $"TUN established, fd={tunFd}");
            }
        }
        catch (Exception exception)
        {
            QtvLog.Error("Ошибка создания TUN", exception);
            Log.Error("QTV-VPN", exception.ToString());
            SendStatus("failed", exception.Message);
            Toast.MakeText(
                this,
                $"Не удалось создать TUN: {exception.Message}",
                ToastLength.Long)?.Show();
            StopSelf(startId);
            return StartCommandResult.NotSticky;
        }

        var rawConfiguration = intent?.GetStringExtra("configuration");
        if (!engineRunning && tunFd >= 0 &&
            !string.IsNullOrWhiteSpace(rawConfiguration))
        {
            try
            {
                using var importTimeout = new CancellationTokenSource(
                    TimeSpan.FromSeconds(25));
                var configuration = SubscriptionImporter
                    .ToXrayJsonAsync(rawConfiguration!, importTimeout.Token)
                    .GetAwaiter()
                    .GetResult();
                // Hiddify/Incy validates the outbound handshake with the
                // native ping implementation before attaching the long-lived
                // TUN engine. A managed HttpClient probe is not equivalent:
                // the app process is intentionally excluded from its own VPN.
                var pingDelay = IncyJniBridge.PingConfig(
                    SubscriptionImporter.WithoutTunInbound(configuration),
                    12,
                    "https://www.gstatic.com/generate_204");
                if (pingDelay < 0)
                    throw new InvalidOperationException(
                        "Сервер не подтвердил handshake. Проверьте Reality-параметры подписки.");

                IncyJniBridge.StartXrayWithTunFd(configuration, tunFd);
                engineRunning = IncyJniBridge.IsXrayRunning();
                if (!engineRunning)
                    throw new InvalidOperationException(
                        "Xray не подтвердил запуск. Проверьте параметры рукопожатия сервера.");

                StartForegroundServiceNotification("QTV подключён");
                SendStatus("connected", "QTV подключён");
                Log.Info("QTV-VPN", "Xray started and TUN traffic verified.");
            }
            catch (Exception exception)
            {
                CloseDetachedTun();
                QtvLog.Error("Ошибка запуска Xray", exception);
                Log.Error("QTV-VPN", exception.ToString());
                SendStatus("failed", exception.Message);
                Toast.MakeText(
                    this,
                    $"Не удалось подключиться: {exception.Message}",
                    ToastLength.Long)?.Show();
            StopSelf(startId);
            return StartCommandResult.NotSticky;
            }
        }

        return StartCommandResult.Sticky;
    }

    void StartForegroundServiceNotification(string text)
    {
        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
        {
            var manager = (NotificationManager?)GetSystemService(NotificationService);
            manager?.CreateNotificationChannel(new NotificationChannel(
                ChannelId,
                "VPN-соединение",
                NotificationImportance.Low)
            {
                Description = "Состояние VPN-соединения QTV"
            });
        }

        var builder = Build.VERSION.SdkInt >= BuildVersionCodes.O
            ? new Notification.Builder(this, ChannelId)
            : new Notification.Builder(this);
        var notification = builder
            .SetContentTitle("QTV")
            .SetContentText(text)
            .SetOngoing(true)
            .SetSmallIcon(Android.Resource.Drawable.IcDialogInfo)
            .Build();
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            StartForeground(
                NotificationId,
                notification,
                Android.Content.PM.ForegroundService.TypeSpecialUse);
        else
            StartForeground(NotificationId, notification);
    }

    public override void OnDestroy()
    {
        StopTunnel();
        base.OnDestroy();
    }

    void StopTunnel()
    {
        if (engineRunning)
        {
            try
            {
                IncyJniBridge.StopXray();
            }
            catch
            {
                // Cleanup must continue even when the native engine is already stopped.
            }

            engineRunning = false;
        }

        if (!engineRunning)
            CloseDetachedTun();

        IncyJniBridge.ResetDns();
        vpnInterface?.Close();
        vpnInterface = null;
        ReleaseTunnelWakeLock();
        IncyJniBridge.UnregisterVpnService();
        SendStatus("disconnected", "Отключено");
        IncyJniBridge.ReleaseMemory();
    }

    public override void OnRevoke()
    {
        QtvLog.Info("VPN разрешение отозвано Android.");
        StopSelf();
        base.OnRevoke();
    }

    void SendStatus(string status, string message)
    {
        try
        {
            var intent = new Intent(StatusAction);
            intent.SetPackage(PackageName);
            intent.PutExtra(StatusExtra, status);
            intent.PutExtra(MessageExtra, message);
            SendBroadcast(intent);
        }
        catch (Exception exception)
        {
            QtvLog.Error("Ошибка отправки статуса VPN", exception);
        }
    }

    void CloseDetachedTun()
    {
        if (tunFd < 0)
            return;

        try
        {
            ParcelFileDescriptor.AdoptFd(tunFd).Close();
        }
        catch
        {
            // The native engine may already own and have closed the descriptor.
        }

        tunFd = -1;
    }

    void AcquireTunnelWakeLock()
    {
        if (wakeLock?.IsHeld == true)
            return;

        try
        {
            var power = GetSystemService(PowerService) as PowerManager;
            wakeLock = power?.NewWakeLock(
                WakeLockFlags.Partial,
                "incy:vpn-tunnel");
            wakeLock?.SetReferenceCounted(false);
            wakeLock?.Acquire();
        }
        catch (Exception exception)
        {
            QtvLog.Error("Не удалось включить wake-lock туннеля", exception);
        }
    }

    void ReleaseTunnelWakeLock()
    {
        try
        {
            if (wakeLock?.IsHeld == true)
                wakeLock.Release();
        }
        catch
        {
            // Cleanup remains best effort, matching Incy's shutdown path.
        }
        finally
        {
            wakeLock = null;
        }
    }
}
