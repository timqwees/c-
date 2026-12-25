using Android.App;
using Android.Animation;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Views;
using Android.Widget;
using StudentVpn.Core;
using StudentVpn.Models;
using StudentVpn.Services;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace StudentVpn;

[Activity(
    Label = "QTV",
    Icon = "@drawable/qweesvpn_app_icon",
    MainLauncher = true,
    Exported = true,
    Theme = "@android:style/Theme.Material.NoActionBar")]
public sealed class MainActivity : Activity
{
    const int PrepareVpnRequest = 1001;
    const int QrScannerRequest = 1002;
    const string OnboardingCompleteKey = "onboarding_complete";
    readonly Color background = Color.Rgb(13, 14, 19);
    readonly Color surface = Color.Rgb(27, 29, 37);
    readonly Color accent = Color.Rgb(69, 95, 233);
    Typeface HiddifyRegular => Typeface.CreateFromAsset(Assets, "fonts/Hiddify-Regular.ttf");
    Typeface HiddifyMedium => Typeface.CreateFromAsset(Assets, "fonts/Hiddify-Medium.ttf");

    Button? connectButton;
    ImageView? connectionIcon;
    EclipseGlowView? connectionGlow;
    Button? disconnectButton;
    TextView? statusText;
    TextView? serverNameText;
    TextView? proxyNameText;
    TextView? profileHintText;
    EditText? configurationText;
    readonly ProfileStore profileStore = new();
    List<VpnProfile> profiles = [];
    VpnProfile? selectedProfile;
    VpnStatusReceiver? statusReceiver;
    string? publicIpBefore;
    bool vpnConnected;
    bool vpnOperationInProgress;
    int onboardingPage;
    Task? profileLoadTask;
    readonly SemaphoreSlim profileMutationLock = new(1, 1);
    CancellationTokenSource? vpnStartCancellation;
    GradientDrawable? connectionBackground;
    int connectionFillArgb;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        Window.SetStatusBarColor(background);
        Window.SetNavigationBarColor(background);
        Window.DecorView.SystemUiVisibility = StatusBarVisibility.Visible;

        if (!GetPreferences(FileCreationMode.Private).GetBoolean(OnboardingCompleteKey, false))
            ShowOnboarding();
        else
        {
            ShowMainScreen();
            profileLoadTask = LoadProfilesAsync();
        }
    }

    protected override void OnResume()
    {
        base.OnResume();
        statusReceiver ??= new VpnStatusReceiver(this);
        var filter = new IntentFilter(StudentVpnService.StatusAction);
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu)
            RegisterReceiver(statusReceiver, filter, ReceiverFlags.NotExported);
        else
            RegisterReceiver(statusReceiver, filter);
        SyncVpnState();
    }

    protected override void OnPause()
    {
        if (statusReceiver is not null)
        {
            try
            {
                UnregisterReceiver(statusReceiver);
            }
            catch (Java.Lang.IllegalArgumentException)
            {
                // It may already be unregistered during activity recreation.
            }
        }
        base.OnPause();
    }

    sealed class VpnStatusReceiver : BroadcastReceiver
    {
        readonly MainActivity activity;

        public VpnStatusReceiver(MainActivity activity) => this.activity = activity;

        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent?.Action != StudentVpnService.StatusAction)
                return;

            var status = intent.GetStringExtra(StudentVpnService.StatusExtra);
            var message = intent.GetStringExtra(StudentVpnService.MessageExtra);
            activity.RunOnUiThread(() => activity.ApplyVpnStatus(status, message));
        }
    }

    void ApplyVpnStatus(string? status, string? message)
    {
        if (statusText is null || connectButton is null || disconnectButton is null)
            return;

        switch (status)
        {
            case "connected":
                vpnConnected = true;
                vpnOperationInProgress = false;
                statusText.Text = "Подключено • проверка IP…";
                AnimateConnectionState(true, Resource.Drawable.qweesvpn_logo);
                connectButton.Enabled = true;
                disconnectButton.Enabled = true;
                _ = VerifyPublicIpAsync();
                break;
            case "failed":
                vpnConnected = false;
                vpnOperationInProgress = false;
                statusText.Text = "Ошибка подключения";
                AnimateConnectionState(false, Resource.Drawable.qweesvpn_logo);
                connectButton.Enabled = true;
                disconnectButton.Enabled = false;
                if (!string.IsNullOrWhiteSpace(message))
                    Toast.MakeText(this, message, ToastLength.Long)?.Show();
                break;
            case "disconnected":
                vpnConnected = false;
                vpnOperationInProgress = false;
                statusText.Text = "Отключено";
                AnimateConnectionState(false, Resource.Drawable.qweesvpn_logo);
                connectButton.Enabled = true;
                disconnectButton.Enabled = false;
                break;
        }
    }

    void SyncVpnState()
    {
        if (vpnOperationInProgress)
            return;

        try
        {
            if (IncyJniBridge.IsAvailable && IncyJniBridge.IsXrayRunning())
            {
                ApplyVpnStatus("connected", "QTV подключён");
                return;
            }

            if (vpnConnected)
                ApplyVpnStatus("disconnected", "Отключено");
        }
        catch (Exception exception)
        {
            QtvLog.Info($"Не удалось синхронизировать состояние VPN: {exception.Message}");
        }
    }

    async Task VerifyPublicIpAsync()
    {
        try
        {
            var currentIp = await PublicIpChecker.GetAsync();
                if (string.IsNullOrWhiteSpace(currentIp))
                {
                    QtvLog.Error("VPN запущен, но внешний IP определить не удалось.");
                if (statusText is not null)
                    statusText.Text = "Туннель активен • IP не определён";
                    return;
                }

            var changed = !string.IsNullOrWhiteSpace(publicIpBefore) &&
                          !string.Equals(publicIpBefore, currentIp,
                              StringComparison.Ordinal);
            QtvLog.Info(
                $"Проверка внешнего IP: до={publicIpBefore ?? "нет"} после={currentIp} " +
                $"изменён={changed}");
            if (statusText is not null)
                statusText.Text = changed
                    ? $"Туннель активен • новый IP {currentIp}"
                    : $"Туннель активен • IP {currentIp}";
        }
        catch (Exception exception)
        {
            QtvLog.Error("Ошибка проверки внешнего IP", exception);
            if (statusText is not null)
                statusText.Text = "Туннель активен • проверка IP недоступна";
        }
    }

    void ShowOnboarding()
    {
        onboardingPage = 0;
        RenderOnboarding();
    }

    void RenderOnboarding()
    {
        var pages = new[]
        {
            ("QTV — бесплатный клиент",
                "Приложение бесплатное и не содержит рекламы. Мы не продаём VPN и не берём денег за подключение."),
            ("Серверы — от вашего провайдера",
                "У нас нет своих серверов. Подключение работает через провайдера, которого выбираете вы: получите у него ссылку на подписку."),
            ("Добавьте подписку",
                "Вставьте ссылку или отсканируйте QR-код — серверы появятся в списке, и можно подключаться.")
        };

        var root = NewColumn();
        root.SetPadding(Dp(28), Dp(56), Dp(28), Dp(24));

        var logo = new ImageView(this);
        logo.SetImageResource(Resource.Drawable.ic_incy_logo_white);
        root.AddView(logo, new LinearLayout.LayoutParams(-1, Dp(130))
        {
            Gravity = GravityFlags.Center
        });

        var title = Text(pages[onboardingPage].Item1, 25, Color.White);
        title.Gravity = GravityFlags.Center;
        root.AddView(title, new LinearLayout.LayoutParams(-1, -2)
        {
            TopMargin = Dp(28)
        });

        var body = Text(pages[onboardingPage].Item2, 16, Color.Rgb(190, 190, 196));
        body.Gravity = GravityFlags.Center;
        root.AddView(body, new LinearLayout.LayoutParams(-1, -2)
        {
            TopMargin = Dp(18)
        });

        var spacer = new Space(this);
        root.AddView(spacer, new LinearLayout.LayoutParams(1, 0, 1));

        var next = Button(onboardingPage == pages.Length - 1 ? "Начать" : "Далее");
        next.Click += (_, _) =>
        {
            if (onboardingPage == pages.Length - 1)
            {
                MarkOnboardingComplete();
                ShowMainScreen();
            }
            else
            {
                onboardingPage++;
                RenderOnboarding();
            }
        };
        root.AddView(next, new LinearLayout.LayoutParams(-1, Dp(52)));

        var skip = Button("Пропустить");
        skip.SetTextColor(Color.Rgb(180, 180, 185));
        skip.Click += (_, _) =>
        {
            MarkOnboardingComplete();
            ShowMainScreen();
        };
        root.AddView(skip, new LinearLayout.LayoutParams(-1, Dp(48)));

        root.SetBackgroundColor(background);
        SetContentView(root);
    }

    void MarkOnboardingComplete() =>
        GetPreferences(FileCreationMode.Private).Edit()
            .PutBoolean(OnboardingCompleteKey, true)
            .Apply();

    void ShowMainScreen()
    {
        // Hiddify home composition: app bar, profile tile, eclipse-style connection
        // button and a compact active-proxy footer.  Keep the import field available
        // for QTV, but do not let it compete with the connection control.
        var root = NewColumn();
        root.SetPadding(Dp(16), StatusBarHeight() + Dp(8), Dp(16), 0);
        var map = Android.Graphics.BitmapFactory.DecodeResource(Resources, Resource.Drawable.world_map);
        var mapLayer = new BitmapDrawable(Resources, map)
        {
            Gravity = GravityFlags.Center,
            Alpha = 5
        };
        root.SetBackgroundDrawable(new LayerDrawable(new Drawable[]
        {
            new ColorDrawable(background),
            mapLayer
        }));

        var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        var logo = new ImageView(this);
        logo.SetImageResource(Resource.Drawable.qweesvpn_logo);
        header.AddView(logo, new LinearLayout.LayoutParams(Dp(28), Dp(28)));
        var title = Text("QTV", 20, Color.White);
        title.SetTypeface(HiddifyMedium, Android.Graphics.TypefaceStyle.Normal);
        header.AddView(title, new LinearLayout.LayoutParams(0, -2, 1) { LeftMargin = Dp(8) });
        var settings = Button("⋮");
        settings.SetTextSize(Android.Util.ComplexUnitType.Sp, 23);
        settings.SetTextColor(Color.Rgb(190, 194, 208));
        settings.SetBackgroundColor(Color.Transparent);
        settings.Click += (_, _) => ShowSettings();
        header.AddView(settings, new LinearLayout.LayoutParams(Dp(48), Dp(48)));
        root.AddView(header, new LinearLayout.LayoutParams(-1, Dp(52)));

        var importCard = HiddifyCard();
        importCard.SetPadding(Dp(12), Dp(7), Dp(12), Dp(6));
        var importHeader = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var importLabel = Text("Добавить подписку", 12, Color.Rgb(205, 208, 220));
        importLabel.SetTypeface(HiddifyMedium, Android.Graphics.TypefaceStyle.Normal);
        importHeader.AddView(importLabel, new LinearLayout.LayoutParams(0, -2, 1));
        importCard.AddView(importHeader);
        configurationText = new EditText(this) { Hint = "Вставьте ссылку подписки или VLESS/VMess" };
        configurationText.SetSingleLine(false);
        configurationText.SetMaxLines(2);
        configurationText.Ellipsize = Android.Text.TextUtils.TruncateAt.End;
        configurationText.SetTextSize(Android.Util.ComplexUnitType.Sp, 14);
        configurationText.SetTextColor(Color.White);
        configurationText.SetHintTextColor(Color.Rgb(125, 130, 150));
        configurationText.SetTypeface(HiddifyRegular, Android.Graphics.TypefaceStyle.Normal);
        configurationText.SetPadding(0, Dp(2), 0, 0);
        configurationText.SetBackgroundColor(Color.Transparent);
        importCard.AddView(configurationText, new LinearLayout.LayoutParams(-1, Dp(42)));

        var importActions = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        importActions.SetGravity(GravityFlags.CenterVertical);
        var clipboardButton = SmallImportButton("Из буфера", "Вставить ссылку из буфера обмена");
        clipboardButton.Click += (_, _) => PasteSubscriptionFromClipboard();
        importActions.AddView(clipboardButton, ImportActionParams());

        var linkButton = SmallImportButton("Вставить ссылку", "Ввести ссылку подписки");
        configurationText.TextChanged += (_, _) =>
        {
            linkButton.Text = string.IsNullOrWhiteSpace(configurationText.Text)
                ? "Вставить ссылку"
                : "Добавить";
        };
        linkButton.Click += async (_, _) =>
        {
            var value = configurationText?.Text?.Trim();
            if (string.IsNullOrWhiteSpace(value))
            {
                FocusSubscriptionField();
                return;
            }

            linkButton.Enabled = false;
            statusText?.SetText("Импорт подписки…", TextView.BufferType.Normal);
            var importedConfiguration = await ImportSubscriptionAsync(value);
            linkButton.Enabled = true;
            if (!string.IsNullOrWhiteSpace(importedConfiguration))
                statusText?.SetText("Профиль добавлен", TextView.BufferType.Normal);
        };
        importActions.AddView(linkButton, ImportActionParams());

        var qrButton = SmallImportButton("QR-код", "Сканировать QR-код");
        qrButton.Click += (_, _) => StartQrScanner();
        importActions.AddView(qrButton, ImportActionParams());
        importCard.AddView(importActions, new LinearLayout.LayoutParams(-1, Dp(38))
        {
            TopMargin = Dp(2)
        });
        root.AddView(importCard, new LinearLayout.LayoutParams(-1, Dp(132)) { TopMargin = Dp(8) });

        var center = NewColumn();
        center.SetGravity(GravityFlags.CenterHorizontal);
        center.SetPadding(0, Dp(10), 0, Dp(4));
        connectButton = new Button(this) { Text = "" };
        connectButton.SetTextSize(Android.Util.ComplexUnitType.Sp, 30);
        connectButton.SetTextColor(accent);
        connectButton.SetAllCaps(false);
        connectButton.Gravity = GravityFlags.Center;
        connectionFillArgb = Color.Rgb(247, 247, 249).ToArgb();
        connectionBackground = RoundWithStroke(Color.Rgb(247, 247, 249),
            Color.Rgb(218, 220, 230), 63, 1);
        connectButton.SetBackgroundDrawable(connectionBackground);
        connectButton.Elevation = Dp(5);
        connectButton.ContentDescription = "Подключиться или отключиться";
        connectButton.Click += (_, _) => ToggleVpn();
        var connectionFace = new FrameLayout(this);
        connectionGlow = new EclipseGlowView(this);
        connectionFace.AddView(connectionGlow, new FrameLayout.LayoutParams(-1, -1));
        connectionFace.AddView(connectButton, new FrameLayout.LayoutParams(Dp(126), Dp(126))
        {
            Gravity = GravityFlags.Center
        });
        connectionIcon = new ImageView(this);
        SetConnectionIcon(Resource.Drawable.qweesvpn_logo);
        connectionIcon.Elevation = Dp(6);
        connectionIcon.Clickable = false;
        connectionIcon.Focusable = false;
        connectionFace.AddView(connectionIcon, new FrameLayout.LayoutParams(Dp(48), Dp(48))
        {
            Gravity = GravityFlags.Center
        });
        // The glow has room around the 126dp face while preserving both status
        // lines below it on short phone layouts.
        center.AddView(connectionFace, new LinearLayout.LayoutParams(Dp(160), Dp(160)));
        statusText = Text("Отключено", 16, Color.White);
        statusText.Gravity = GravityFlags.Center;
        statusText.SetTypeface(HiddifyMedium, Android.Graphics.TypefaceStyle.Normal);
        center.AddView(statusText, new LinearLayout.LayoutParams(-1, Dp(28)) { TopMargin = Dp(20) });
        var hint = Text("Нажмите для подключения", 13, Color.Rgb(145, 150, 170));
        hint.Gravity = GravityFlags.Center;
        center.AddView(hint, new LinearLayout.LayoutParams(-1, Dp(24)));
        root.AddView(center, new LinearLayout.LayoutParams(-1, 0, 1));

        var proxyFooter = HiddifyCard();
        proxyFooter.SetPadding(Dp(14), Dp(8), Dp(12), Dp(8));
        var proxyRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        proxyRow.SetGravity(GravityFlags.CenterVertical);
        var proxyLabel = Text("Активный прокси", 12, Color.Rgb(145, 150, 170));
        proxyRow.AddView(proxyLabel, new LinearLayout.LayoutParams(0, -2, 1));
        var proxyName = Text(ProfileDisplayName(selectedProfile) ?? "—", 13, Color.White);
        proxyNameText = proxyName;
        proxyName.SetTypeface(HiddifyMedium, Android.Graphics.TypefaceStyle.Normal);
        proxyRow.AddView(proxyName);
        proxyFooter.AddView(proxyRow);
        root.AddView(proxyFooter, new LinearLayout.LayoutParams(-1, Dp(48)) { BottomMargin = Dp(8) });

        disconnectButton = Button("Отключить");
        disconnectButton.Enabled = false;
        disconnectButton.Visibility = ViewStates.Gone;
        disconnectButton.Click += (_, _) => StopVpn();
        root.AddView(disconnectButton, new LinearLayout.LayoutParams(-1, 1));

        var spacer = new Space(this);
        root.AddView(spacer, new LinearLayout.LayoutParams(1, 0, 1));
        var nav = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        nav.SetGravity(GravityFlags.Center);
        nav.SetPadding(0, Dp(8), 0, Dp(12));
        var homeTab = NavItem("⌂", "Главная", true);
        nav.AddView(homeTab, new LinearLayout.LayoutParams(0, Dp(58), 1));
        var serversTab = NavItem("▦", "Серверы", false);
        serversTab.Click += (_, _) => ShowServers();
        nav.AddView(serversTab, new LinearLayout.LayoutParams(0, Dp(58), 1));
        var settingsTab = NavItem("⚙", "Настройки", false);
        settingsTab.Click += (_, _) => ShowSettings();
        nav.AddView(settingsTab, new LinearLayout.LayoutParams(0, Dp(58), 1));
        root.AddView(nav, new LinearLayout.LayoutParams(-1, Dp(78)));
        SetContentView(root);
    }

    LinearLayout HiddifyCard()
    {
        var card = NewColumn();
        card.SetBackgroundDrawable(RoundWithStroke(surface, Color.Rgb(54, 57, 70), 18, 1));
        return card;
    }

    LinearLayout NavItem(string icon, string label, bool active)
    {
        var item = NewColumn();
        item.SetGravity(GravityFlags.Center);
        var iconView = Text(icon, 22, active ? Color.Rgb(112, 132, 255) : Color.Rgb(145, 150, 170));
        iconView.Gravity = GravityFlags.Center;
        item.AddView(iconView, new LinearLayout.LayoutParams(-1, Dp(30)));
        var labelView = Text(label, 11, active ? Color.Rgb(112, 132, 255) : Color.Rgb(145, 150, 170));
        labelView.Gravity = GravityFlags.Center;
        item.AddView(labelView, new LinearLayout.LayoutParams(-1, Dp(22)));
        return item;
    }

    async Task LoadProfilesAsync()
    {
        try
        {
            var loaded = (await profileStore.LoadAsync()).ToList();
            var normalized = loaded
                .Where(profile =>
                    !string.IsNullOrWhiteSpace(profile.Configuration) ||
                    !string.IsNullOrWhiteSpace(profile.Server))
                .Select(profile =>
                {
                    if (!string.IsNullOrWhiteSpace(profile.Configuration))
                        profile.Configuration = profile.Configuration.Trim();
                    if (string.IsNullOrWhiteSpace(profile.Server) &&
                        TryGetEndpointHost(profile.Configuration, out var host, out var port))
                    {
                        profile.Server = host;
                        if (port > 0)
                            profile.Port = port;
                    }
                    profile.Name = SafeProfileName(profile.Name, profile.Configuration);
                    return profile;
                })
                .GroupBy(profile => string.IsNullOrWhiteSpace(profile.Configuration)
                    ? profile.Id
                    : profile.Configuration,
                    StringComparer.Ordinal)
                .Select(group => group.First())
                .ToList();
            profiles = normalized;
            await profileStore.SaveAsync(profiles);
            selectedProfile = profiles.FirstOrDefault();
            if (serverNameText is not null)
                serverNameText.Text = ProfileDisplayName(selectedProfile) ?? "Добавьте подписку";
            if (proxyNameText is not null)
                proxyNameText.Text = ProfileDisplayName(selectedProfile) ?? "—";
            if (profileHintText is not null)
                profileHintText.Text = selectedProfile is null
                    ? "Нажмите, чтобы добавить подписку"
                    : "Профиль подписки";
        }
        catch (Exception exception)
        {
            Android.Util.Log.Warn("QTV", $"Не удалось загрузить профили: {exception.Message}");
        }
    }

    void ShowServers()
    {
        var root = NewColumn();
        root.SetPadding(Dp(16), Dp(26), Dp(16), Dp(16));
        root.SetBackgroundColor(background);

        var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        var back = Button("‹");
        back.SetTextSize(Android.Util.ComplexUnitType.Sp, 30);
        back.SetTextColor(Color.Rgb(190, 194, 208));
        back.SetBackgroundColor(Color.Transparent);
        back.Click += (_, _) => ShowMainScreen();
        header.AddView(back, new LinearLayout.LayoutParams(Dp(52), Dp(52)));
        var heading = Text("Серверы", 24, Color.White);
        header.AddView(heading, new LinearLayout.LayoutParams(0, -2, 1));
        var refresh = Button("Обновить");
        refresh.SetTextColor(accent);
        refresh.SetBackgroundColor(Color.Transparent);
        refresh.Click += async (_, _) =>
        {
            await LoadProfilesAsync();
            ShowServers();
        };
        header.AddView(refresh, new LinearLayout.LayoutParams(Dp(112), Dp(52)));
        root.AddView(header, new LinearLayout.LayoutParams(-1, Dp(58)));

        var add = Button("Добавить сервер или подписку");
        add.SetTextColor(accent);
        add.SetBackgroundDrawable(Rounded(surface, 16));
        add.Click += (_, _) => ShowMainScreen();
        root.AddView(add, new LinearLayout.LayoutParams(-1, Dp(54))
        {
            TopMargin = Dp(18)
        });

        var list = NewColumn();
        var scroll = new ScrollView(this);
        scroll.AddView(list);
        root.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1)
        {
            TopMargin = Dp(18)
        });

        if (profiles.Count == 0)
        {
            var empty = Text("Нет серверов\nДобавьте ссылку провайдера или JSON-конфигурацию.", 16,
                Color.Rgb(160, 160, 168));
            empty.Gravity = GravityFlags.Center;
            list.AddView(empty, new LinearLayout.LayoutParams(-1, Dp(180)));
        }
        else
        {
            foreach (var profile in profiles)
                AddProfileRow(list, profile);
        }

        SetContentView(root);
    }

    void AddProfileRow(LinearLayout list, VpnProfile profile)
    {
        var row = NewColumn();
        row.SetPadding(Dp(16), Dp(14), Dp(12), Dp(14));
        row.SetBackgroundDrawable(selectedProfile?.Id == profile.Id
            ? RoundWithStroke(Color.Rgb(31, 39, 76), Color.Rgb(69, 95, 233), 16, 1)
            : Rounded(surface, 16));

        var top = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var name = Text(ProfileDisplayName(profile) ?? "VPN-сервер", 17,
            Color.White);
        top.AddView(name, new LinearLayout.LayoutParams(0, -2, 1));
        var selected = Text(selectedProfile?.Id == profile.Id ? "Выбран" : "", 12, accent);
        top.AddView(selected, new LinearLayout.LayoutParams(Dp(70), -2));
        row.AddView(top);

        var address = Text(profile.DisplayAddress, 13, Color.Rgb(155, 155, 164));
        row.AddView(address, new LinearLayout.LayoutParams(-1, -2)
        {
            TopMargin = Dp(6)
        });

        var actions = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var choose = Button("Выбрать");
        choose.SetTextColor(accent);
        choose.SetBackgroundColor(Color.Transparent);
        choose.Click += (_, _) =>
        {
            selectedProfile = profile;
            _ = profileStore.SaveAsync(profiles);
            ShowServers();
        };
        actions.AddView(choose, new LinearLayout.LayoutParams(0, Dp(44), 1));
        var ping = Button("Проверить");
        ping.SetTextColor(Color.Rgb(190, 190, 198));
        ping.SetBackgroundColor(Color.Transparent);
        ping.Click += async (_, _) =>
        {
            ping.Text = "Проверка…";
            ping.Enabled = false;
            ping.Text = await CheckProfileAsync(profile) ? "Доступен" : "Недоступен";
            ping.Enabled = true;
        };
        actions.AddView(ping, new LinearLayout.LayoutParams(0, Dp(44), 1));

        var remove = Button("Удалить");
        remove.SetTextColor(Color.Rgb(255, 115, 125));
        remove.SetBackgroundColor(Color.Transparent);
        remove.ContentDescription = $"Удалить сервер {ProfileDisplayName(profile)}";
        remove.Click += (_, _) => ConfirmDeleteProfile(profile);
        actions.AddView(remove, new LinearLayout.LayoutParams(0, Dp(44), 1));
        row.AddView(actions);
        list.AddView(row, new LinearLayout.LayoutParams(-1, -2)
        {
            BottomMargin = Dp(10)
        });
    }

    void ConfirmDeleteProfile(VpnProfile profile)
    {
        var message = Text(
            $"Удалить сервер «{ProfileDisplayName(profile)}»?\nЭто действие нельзя отменить.",
            16, Color.White);
        message.SetPadding(Dp(8), Dp(8), Dp(8), Dp(4));

        var dialog = new AlertDialog.Builder(this)
            .SetTitle("Удалить сервер")
            .SetView(message)
            .SetNegativeButton("Отмена", (_, _) => { })
            .SetPositiveButton("Удалить", (_, _) =>
            {
                if (selectedProfile?.Id == profile.Id && (vpnConnected || vpnOperationInProgress))
                    StopVpn();

                profiles.RemoveAll(item => item.Id == profile.Id);
                if (selectedProfile?.Id == profile.Id)
                    selectedProfile = profiles.FirstOrDefault();
                _ = profileStore.SaveAsync(profiles);
                ShowServers();
            })
            .Show();
        dialog.Window?.SetBackgroundDrawable(Rounded(surface, 22));
        dialog.GetButton((int)DialogButtonType.Positive)?.SetTextColor(Color.Rgb(255, 115, 125));
        dialog.GetButton((int)DialogButtonType.Negative)?.SetTextColor(Color.Rgb(170, 179, 255));
    }

    async Task<bool> CheckProfileAsync(VpnProfile profile)
    {
        try
        {
            var value = profile.Configuration?.Trim() ?? "";
            try
            {
                var xrayConfiguration = await SubscriptionImporter.ToXrayJsonAsync(
                    value,
                    new CancellationTokenSource(TimeSpan.FromSeconds(15)).Token);
                var delay = IncyJniBridge.PingConfig(
                    xrayConfiguration,
                    8,
                    "https://www.gstatic.com/generate_204");
                if (delay >= 0)
                    return true;
            }
            catch (Exception exception)
            {
                QtvLog.Info($"Native ping недоступен для {profile.Name}: {exception.Message}");
            }

            if (value.StartsWith("http://") || value.StartsWith("https://"))
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                using var response = await client.GetAsync(value);
                return response.IsSuccessStatusCode;
            }

            var at = value.IndexOf('@');
            var start = value.IndexOf("://", StringComparison.Ordinal);
            if (at < 0 || start < 0)
                return false;
            var endpoint = value[(at + 1)..].Split('?', '#')[0];
            var parts = endpoint.Split(':', 2);
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(parts[0], parts.Length == 2 && int.TryParse(parts[1], out var port)
                ? port : 443);
            return tcp.Connected;
        }
        catch
        {
            return false;
        }
    }

    GradientDrawable Rounded(Color color, int radius)
    {
        var drawable = new GradientDrawable();
        drawable.SetColor(color);
        drawable.SetCornerRadius(Dp(radius));
        return drawable;
    }

    GradientDrawable Circle(Color color)
    {
        var drawable = new GradientDrawable();
        drawable.SetColor(color);
        drawable.SetShape(ShapeType.Oval);
        return drawable;
    }

    GradientDrawable RoundWithStroke(Color fill, Color stroke, int radius, int width)
    {
        var drawable = Rounded(fill, radius);
        drawable.SetStroke(Dp(width), stroke);
        return drawable;
    }

    GradientDrawable Outlined(Color stroke, int radius)
    {
        var drawable = Rounded(Color.Transparent, radius);
        drawable.SetStroke(Dp(1), stroke);
        return drawable;
    }

    void ShowSettings()
    {
        var message = new TextView(this)
        {
            Text =
                $"QTV\n\n" +
                $"Ядро: {GetEngineStatus().Replace("Ядро QTV: ", "")}\n" +
                "Режим: полный VPN-туннель\n" +
                "MTU: 1500\n" +
                "Адрес TUN: 172.19.0.1/30\n" +
                "DNS: 1.1.1.1\n" +
                "Маршрут: весь трафик (IPv4 и IPv6)\n\n" +
                "Подписки сохраняются автоматически при запуске."
        };
        message.SetTextColor(Color.White);
        message.SetTextSize(Android.Util.ComplexUnitType.Sp, 16);
        message.SetPadding(Dp(24), Dp(24), Dp(24), Dp(24));
        var dialog = new AlertDialog.Builder(this)
            .SetTitle("Настройки")
            .SetView(message)
            .SetNeutralButton("Журнал", (_, _) => ShowLogs())
            .SetPositiveButton("Закрыть", (_, _) => { })
            .Show();
        dialog.Window?.SetBackgroundDrawable(Rounded(surface, 22));
        dialog.GetButton((int)DialogButtonType.Positive)?.SetTextColor(Color.Rgb(170, 179, 255));
        dialog.GetButton((int)DialogButtonType.Neutral)?.SetTextColor(Color.Rgb(170, 179, 255));
    }

    void ShowLogs()
    {
        var logs = new TextView(this)
        {
            Text = QtvLog.Read(),
            TextSize = 12
        };
        logs.SetTextColor(Color.Rgb(220, 220, 225));
        logs.SetTextIsSelectable(true);
        logs.SetPadding(Dp(16), Dp(8), Dp(16), Dp(8));

        var scroll = new ScrollView(this);
        scroll.AddView(logs);
        new AlertDialog.Builder(this)
            .SetTitle("Журнал QTV")
            .SetView(scroll)
            .SetNeutralButton("Очистить", (_, _) =>
            {
                QtvLog.Clear();
                ShowLogs();
            })
            .SetPositiveButton("Закрыть", (_, _) => { })
            .Show();
    }

    void RequestVpnPermission()
    {
        var prepareIntent = Android.Net.VpnService.Prepare(this);
        if (prepareIntent is not null)
        {
            StartActivityForResult(prepareIntent, PrepareVpnRequest);
            return;
        }

        StartVpn();
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == PrepareVpnRequest && resultCode == Result.Ok)
            StartVpn();
        else if (requestCode == QrScannerRequest && resultCode == Result.Ok)
        {
            var value = data?.GetStringExtra("SCAN_RESULT");
            if (!string.IsNullOrWhiteSpace(value))
                configurationText!.Text = value;
        }
    }

    void StartQrScanner()
    {
        var intent = new Intent("com.google.zxing.client.android.SCAN");
        intent.PutExtra("SCAN_MODE", "QR_CODE");
        intent.PutExtra("PROMPT", "Наведите камеру на QR-код");
        try
        {
            StartActivityForResult(intent, QrScannerRequest);
        }
        catch (ActivityNotFoundException)
        {
            Toast.MakeText(this, "Сканер QR не установлен. Вставьте ссылку вручную.", ToastLength.Long)?.Show();
        }
    }

    void FocusSubscriptionField()
    {
        if (configurationText is null)
            return;

        configurationText.RequestFocus();
        configurationText.PostDelayed(() =>
        {
            var input = (Android.Views.InputMethods.InputMethodManager?)
                GetSystemService(InputMethodService);
            input?.ShowSoftInput(configurationText, Android.Views.InputMethods.ShowFlags.Implicit);
        }, 120);
    }

    Button SmallImportButton(string label, string description)
    {
        var button = Button(label);
        button.SetTextSize(Android.Util.ComplexUnitType.Sp, 10);
        button.SetTextColor(Color.Rgb(170, 179, 255));
        button.SetPadding(Dp(3), 0, Dp(3), 0);
        button.SetBackgroundDrawable(RoundWithStroke(
            Color.Transparent, Color.Rgb(69, 95, 233), 10, 1));
        button.ContentDescription = description;
        return button;
    }

    LinearLayout.LayoutParams ImportActionParams() =>
        new(0, Dp(38), 1)
        {
            LeftMargin = Dp(3),
            RightMargin = Dp(3)
        };

    async void PasteSubscriptionFromClipboard()
    {
        try
        {
            var clipboard = (Android.Content.ClipboardManager?)
                GetSystemService(ClipboardService);
            var clip = clipboard?.PrimaryClip;
            var value = clip?.ItemCount > 0
                ? clip.GetItemAt(0)?.CoerceToText(this)?.ToString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(value))
            {
                Toast.MakeText(this, "Буфер обмена пуст.", ToastLength.Short)?.Show();
                return;
            }

            statusText?.SetText("Добавление профиля…", TextView.BufferType.Normal);
            var importedConfiguration = await ImportSubscriptionAsync(value);
            if (!string.IsNullOrWhiteSpace(importedConfiguration))
                statusText?.SetText("Профиль сохранён", TextView.BufferType.Normal);
        }
        catch (Exception exception)
        {
            QtvLog.Error("Не удалось вставить ссылку из буфера", exception);
            Toast.MakeText(this, "Не удалось прочитать буфер обмена.", ToastLength.Short)?.Show();
        }
    }

    async Task<string?> ImportSubscriptionAsync(string configuration)
    {
        if (profileLoadTask is not null)
            await profileLoadTask;

        await profileMutationLock.WaitAsync();
        try
        {
            return await ImportSubscriptionCoreAsync(configuration);
        }
        finally
        {
            profileMutationLock.Release();
        }
    }

    async Task<string?> ImportSubscriptionCoreAsync(string configuration)
    {
        try
        {
            var imported = await SubscriptionImporter.ImportAsync(configuration);
            var importedProfiles = imported.Select(CreateProfileFromEndpoint)
            .Where(profile => !string.IsNullOrWhiteSpace(profile.Configuration))
            .GroupBy(profile => NormalizeConfiguration(profile.Configuration!), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

            if (importedProfiles.Count == 0)
                throw new InvalidOperationException("Подписка не содержит серверов.");

            foreach (var profile in importedProfiles)
            {
                var existing = profiles.FirstOrDefault(item =>
                    string.Equals(NormalizeConfiguration(item.Configuration),
                        NormalizeConfiguration(profile.Configuration),
                        StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                    profiles.Add(profile);
            }

            profiles = profiles
                .Where(profile => !string.IsNullOrWhiteSpace(profile.Configuration))
                .GroupBy(profile => NormalizeConfiguration(profile.Configuration!), StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();
            selectedProfile = profiles.FirstOrDefault(item =>
                string.Equals(NormalizeConfiguration(item.Configuration),
                    NormalizeConfiguration(importedProfiles[0].Configuration),
                    StringComparison.OrdinalIgnoreCase)) ?? importedProfiles[0];
            await profileStore.SaveAsync(profiles);
            if (serverNameText is not null)
                serverNameText.Text = ProfileDisplayName(selectedProfile);
            if (proxyNameText is not null)
                proxyNameText.Text = ProfileDisplayName(selectedProfile);
            if (profileHintText is not null)
                profileHintText.Text = "Профиль подписки";
            if (configurationText is not null)
                configurationText.Text = string.Empty;

            return selectedProfile.Configuration;
        }
        catch (Exception exception)
        {
            QtvLog.Error("Ошибка импорта подписки", exception);
            Toast.MakeText(this, exception.Message, ToastLength.Long)?.Show();
            return null;
        }
    }

    static string NormalizeConfiguration(string? configuration) =>
        string.IsNullOrWhiteSpace(configuration)
            ? string.Empty
            : configuration.Trim();

    static VpnProfile CreateProfileFromEndpoint(SubscriptionImporter.ImportedEndpoint endpoint)
    {
        var configuration = endpoint.Configuration.Trim();
        var profile = new VpnProfile
        {
            Name = SafeProfileName(endpoint.Name, configuration),
            Configuration = configuration
        };

        if (!Uri.TryCreate(configuration, UriKind.Absolute, out var uri))
            return profile;

        profile.Server = uri.Host;
        profile.Port = uri.Port > 0 ? uri.Port : 443;
        profile.UserId = string.IsNullOrWhiteSpace(uri.UserInfo)
            ? null
            : Uri.UnescapeDataString(uri.UserInfo);

        switch (uri.Scheme.ToLowerInvariant())
        {
            case "vless":
                profile.Protocol = ProxyProtocol.Vless;
                break;
            case "vmess":
                profile.Protocol = ProxyProtocol.Vmess;
                TryApplyVmessDetails(profile, configuration);
                break;
            case "trojan":
                profile.Protocol = ProxyProtocol.Trojan;
                profile.Password = profile.UserId;
                break;
            case "ss":
                profile.Protocol = ProxyProtocol.Shadowsocks;
                break;
        }

        return profile;
    }

    static void TryApplyVmessDetails(VpnProfile profile, string configuration)
    {
        try
        {
            var encoded = configuration["vmess://".Length..]
                .Replace("-", "+").Replace("_", "/");
            encoded += new string('=', (4 - encoded.Length % 4) % 4);
            var json = JsonNode.Parse(
                System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded)));
            profile.Server = json?["add"]?.GetValue<string>() ?? profile.Server;
            profile.Port = int.TryParse(json?["port"]?.ToString(), out var port) ? port : profile.Port;
            profile.UserId = json?["id"]?.GetValue<string>() ?? profile.UserId;
        }
        catch
        {
            // The raw VMess URI remains available in Configuration.
        }
    }

    async void StartVpn()
    {
        if (vpnConnected || vpnOperationInProgress)
            return;

        vpnOperationInProgress = true;
        vpnStartCancellation?.Cancel();
        vpnStartCancellation = new CancellationTokenSource();
        var startToken = vpnStartCancellation.Token;
        connectButton!.Enabled = false;
        disconnectButton!.Enabled = false;

        var configuration = configurationText?.Text?.Trim();
        if (string.IsNullOrWhiteSpace(configuration) && selectedProfile is not null)
            configuration = selectedProfile.Configuration;

        if (string.IsNullOrWhiteSpace(configuration))
        {
            statusText!.Text = "Добавьте профиль";
            vpnOperationInProgress = false;
            connectButton.Enabled = true;
            return;
        }

        try
        {
            statusText!.Text = "Загрузка серверов…";
            SetConnectionEffect(EclipseGlowState.Connecting);
            var importedConfiguration = await ImportSubscriptionAsync(configuration);
            if (string.IsNullOrWhiteSpace(importedConfiguration))
            {
                statusText.Text = "Ошибка импорта";
                SetConnectionEffect(EclipseGlowState.Idle);
                vpnOperationInProgress = false;
                connectButton.Enabled = true;
                return;
            }

            configuration = importedConfiguration;
            if (startToken.IsCancellationRequested)
                return;
        }
        catch (Exception exception)
        {
            QtvLog.Error("Ошибка импорта подписки", exception);
            statusText!.Text = "Ошибка импорта";
            vpnOperationInProgress = false;
            connectButton.Enabled = true;
            Toast.MakeText(this, exception.Message, ToastLength.Long)?.Show();
            return;
        }

        try
        {
            // Capture the pre-VPN address automatically. The user still needs
            // only the single Start button; this is never a separate action.
            publicIpBefore = await PublicIpChecker.GetAsync(startToken);
            if (startToken.IsCancellationRequested)
                return;
            var intent = new Intent(this, typeof(StudentVpnService));
            intent.PutExtra("configuration", configuration);
            StartService(intent);
            statusText!.Text = "Подключение…";
            AnimateConnectionState(true, Resource.Drawable.qweesvpn_logo);
            SetConnectionEffect(EclipseGlowState.Connecting);
            connectButton!.Enabled = true;
            disconnectButton!.Enabled = true;
        }
        catch (Exception exception)
        {
            QtvLog.Error("Ошибка запуска VPN", exception);
            statusText!.Text = "Ошибка запуска VPN";
            AnimateConnectionState(false, Resource.Drawable.qweesvpn_logo);
            connectButton!.Enabled = true;
            disconnectButton!.Enabled = false;
            vpnOperationInProgress = false;
            Toast.MakeText(this, exception.Message, ToastLength.Long)?.Show();
        }
    }

    void ToggleVpn()
    {
        if (vpnOperationInProgress)
        {
            StopVpn();
            return;
        }

        if (vpnConnected || disconnectButton?.Enabled == true || IsNativeVpnRunning())
            StopVpn();
        else
        {
            AnimateConnectionState(true, Resource.Drawable.qweesvpn_logo);
            RequestVpnPermission();
        }
    }

    bool IsNativeVpnRunning()
    {
        try
        {
            return IncyJniBridge.IsAvailable && IncyJniBridge.IsXrayRunning();
        }
        catch (Exception exception)
        {
            QtvLog.Info($"Не удалось определить состояние ядра: {exception.Message}");
            return false;
        }
    }

    async void StopVpn()
    {
        vpnOperationInProgress = true;
        vpnStartCancellation?.Cancel();
        var stopIntent = new Intent(this, typeof(StudentVpnService));
        stopIntent.SetAction(StudentVpnService.StopAction);
        StartService(stopIntent);
        StopService(new Intent(this, typeof(StudentVpnService)));
        vpnConnected = false;
        statusText!.Text = "Отключено";
        AnimateConnectionState(false, Resource.Drawable.qweesvpn_logo);
        SetConnectionEffect(EclipseGlowState.Idle);
        connectButton!.Enabled = false;
        disconnectButton!.Enabled = false;
        statusText.Text = "Отключение…";

        // Wait for OnDestroy/disconnected broadcast so the next start never
        // races the previous service instance.
        await Task.Delay(900);
        if (vpnOperationInProgress)
        {
            vpnOperationInProgress = false;
            statusText.Text = "Отключено";
            connectButton.Enabled = true;
        }
    }

    string GetEngineStatus()
    {
        try
        {
            var engine = new NativeIncyEngine();
            return $"Ядро QTV: {engine.GetEngineVersion()}";
        }
        catch (Exception exception)
        {
            return $"Ядро: ошибка ({exception.GetType().Name})";
        }
    }

    void SetConnectionIcon(int drawableId, bool active = false)
    {
        if (connectionIcon is null)
            return;

        connectionIcon.SetImageResource(drawableId);
        if (drawableId == Resource.Drawable.qweesvpn_logo && !active)
            connectionIcon.SetColorFilter(Color.Rgb(35, 38, 48), Android.Graphics.PorterDuff.Mode.SrcIn);
        else
            connectionIcon.ClearColorFilter();
    }

    void SetConnectionEffect(EclipseGlowState state) =>
        connectionGlow?.SetState(state);

    void AnimateConnectionState(bool active, int drawableId)
    {
        if (connectButton is null)
            return;

        var targetFill = (active ? Color.Rgb(69, 95, 233) : Color.Rgb(247, 247, 249)).ToArgb();
        var targetStroke = active ? Color.Rgb(87, 108, 239) : Color.Rgb(218, 220, 230);
        var startFill = connectionFillArgb == 0 ? targetFill : connectionFillArgb;

        connectionBackground ??= RoundWithStroke(new Color(startFill), targetStroke, 63, 1);
        connectButton.SetBackgroundDrawable(connectionBackground);
        var transition = ValueAnimator.OfFloat(0f, 1f);
        transition.SetDuration(280);
        transition.Update += (_, _) =>
        {
            var fraction = transition.AnimatedFraction;
            var from = new Color(startFill);
            var to = new Color(targetFill);
            var color = Color.Argb(
                (int)(from.A + (to.A - from.A) * fraction),
                (int)(from.R + (to.R - from.R) * fraction),
                (int)(from.G + (to.G - from.G) * fraction),
                (int)(from.B + (to.B - from.B) * fraction));
            connectionFillArgb = color.ToArgb();
            connectionBackground!.SetColor(color);
            connectionBackground.SetStroke(Dp(1), targetStroke);
        };
        transition.Start();

        connectButton.Animate().Cancel();
        connectButton.ScaleX = 1f;
        connectButton.ScaleY = 1f;
        connectButton.Animate().ScaleX(.94f).ScaleY(.94f).SetDuration(80).Start();
        connectButton.PostDelayed(() =>
            connectButton.Animate().ScaleX(1f).ScaleY(1f).SetDuration(220).Start(), 80);

        if (connectionIcon is not null)
        {
            connectionIcon.Animate().Alpha(0f).SetDuration(100).Start();
            connectionIcon.PostDelayed(() =>
            {
                SetConnectionIcon(drawableId, active);
                connectionIcon.Animate().Alpha(1f).SetDuration(180).Start();
            }, 100);
        }
    }

    static string? ProfileDisplayName(VpnProfile? profile) =>
        profile is null ? null : SafeProfileName(profile.Name, profile.Configuration);

    static string SafeProfileName(string? name, string? configuration = null)
    {
        var value = name?.Trim();
        if (!string.IsNullOrWhiteSpace(value) &&
            value.Any(char.IsLetterOrDigit))
            return value;
        if (TryGetEndpointHost(configuration, out var host, out _))
            return host;
        return "VPN-сервер";
    }

    static bool TryGetEndpointHost(string? configuration, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (string.IsNullOrWhiteSpace(configuration) ||
            !Uri.TryCreate(configuration.Trim(), UriKind.Absolute, out var uri) ||
            string.IsNullOrWhiteSpace(uri.Host))
            return false;

        host = uri.Host;
        port = uri.Port > 0 ? uri.Port : 443;
        return true;
    }

    LinearLayout NewColumn() => new(this) { Orientation = Orientation.Vertical };

    TextView Text(string value, float size, Color color)
    {
        var view = new TextView(this) { Text = value, TextSize = size };
        view.SetTextColor(color);
        view.SetTypeface(HiddifyRegular, Android.Graphics.TypefaceStyle.Normal);
        return view;
    }

    Button Button(string value)
    {
        var button = new Button(this) { Text = value };
        button.SetTextColor(Color.White);
        button.SetAllCaps(false);
        button.SetTextSize(Android.Util.ComplexUnitType.Sp, 14);
        button.SetTypeface(HiddifyMedium, Android.Graphics.TypefaceStyle.Normal);
        button.SetBackgroundDrawable(Rounded(accent, 14));
        return button;
    }

    int Dp(int value) => (int)(value * Resources.DisplayMetrics!.Density + 0.5f);

    int StatusBarHeight()
    {
        var resourceId = Resources.GetIdentifier("status_bar_height", "dimen", "android");
        return resourceId > 0 ? Resources.GetDimensionPixelSize(resourceId) : Dp(24);
    }
}

enum EclipseGlowState
{
    Idle,
    Connecting,
    Connected
}

sealed class EclipseGlowView : View
{
    readonly Paint paint = new() { AntiAlias = true };
    EclipseGlowState state;
    float intensity;
    float phase;

    public EclipseGlowView(Context context) : base(context)
    {
        SetLayerType(LayerType.Software, null);
    }

    public void SetState(EclipseGlowState next)
    {
        state = next;
        PostInvalidate();
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);

        var target = state == EclipseGlowState.Idle ? 0f : 1f;
        intensity += (target - intensity) * .12f;
        phase += state == EclipseGlowState.Connecting ? .075f : .035f;

        var center = new PointF(Width / 2f, Height / 2f);
        var radius = 63f * Resources.DisplayMetrics!.Density;
        var active = intensity > .01f;
        if (active)
        {
            var blue = Color.Rgb(69, 95, 233);
            var blueOuter = Color.Argb((int)(42 * intensity), blue.R, blue.G, blue.B);
            paint.SetShader(new RadialGradient(
                center.X, center.Y, radius * 1.72f,
                blueOuter, Color.Transparent,
                Shader.TileMode.Clamp));
            canvas.DrawCircle(center.X, center.Y, radius * 1.72f, paint);
            paint.SetShader(null);

            if (state == EclipseGlowState.Connected)
            {
                var yellow = Color.Rgb(255, 176, 32);
                paint.SetShader(new RadialGradient(
                    center.X, center.Y, radius * 1.55f,
                    Color.Argb((int)(62 * intensity), yellow.R, yellow.G, yellow.B),
                    Color.Transparent,
                    Shader.TileMode.Clamp));
                canvas.DrawCircle(center.X, center.Y, radius * 1.55f, paint);
                paint.SetShader(null);
            }

            var ringAlpha = (int)(75 * intensity);
            paint.Color = Color.Argb(ringAlpha, 69, 95, 233);
            paint.SetStyle(Paint.Style.Stroke);
            paint.StrokeWidth = 2.5f;
            var ring = radius * (1.12f + .08f * (float)Math.Sin(phase));
            canvas.DrawCircle(center.X, center.Y, ring, paint);

            paint.StrokeWidth = 2f;
            var rayCount = state == EclipseGlowState.Connected ? 26 : 16;
            for (var i = 0; i < rayCount; i++)
            {
                var angle = phase * .35f + i * (2f * (float)Math.PI / rayCount);
                var length = radius * (.22f + .48f * (float)(.5 + .5 * Math.Sin(phase * 1.7f + i * 2.3f)));
                var alpha = (int)(65 * intensity * (.55f + .45f *
                    (float)(.5 + .5 * Math.Sin(phase * 1.4f + i))));
                paint.Color = state == EclipseGlowState.Connected
                    ? Color.Argb(alpha, 63, 123, 255)
                    : Color.Argb(alpha, 69, 95, 233);
                var start = radius * 1.05f;
                canvas.DrawLine(
                    center.X + (float)Math.Cos(angle) * start,
                    center.Y + (float)Math.Sin(angle) * start,
                    center.X + (float)Math.Cos(angle) * (start + length),
                    center.Y + (float)Math.Sin(angle) * (start + length),
                    paint);
            }
            paint.SetStyle(Paint.Style.Fill);
        }

        if (Math.Abs(target - intensity) > .01f || state != EclipseGlowState.Idle)
            PostInvalidateDelayed(16);
    }
}
