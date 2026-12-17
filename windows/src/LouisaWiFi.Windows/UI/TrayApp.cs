using LouisaWiFi.Windows.Models;
using LouisaWiFi.Windows.Platform;
using LouisaWiFi.Windows.Services;
using Microsoft.Win32;
using System.Diagnostics;
using System.Net.NetworkInformation;

namespace LouisaWiFi.Windows.UI;

/// Tray icon and menu; port of app/Sources/MenuController.swift and main.swift.
sealed class TrayApp : ApplicationContext
{
    private readonly NotifyIcon icon;
    private readonly (Icon Connected, Icon Connecting, Icon Idle) icons = AppIcon.States();
    // NotifyIcon's private right-click path (foreground window + taskbar-aware placement); public API has none.
    internal static readonly System.Reflection.MethodInfo? ShowContextMenu =
        typeof(NotifyIcon).GetMethod("ShowContextMenu", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
    private readonly ContextMenuStrip menu;
    private readonly Connector connector;
    private readonly IWifi wifi;
    private readonly LocationService location;
    private readonly SettingsStore settings;
    private readonly UsageTracker usage;
    private readonly LoginItem loginItem;
    private readonly Updater updater;
    private readonly SingleInstance? instance;
    private readonly SynchronizationContext uiContext;
    private readonly System.Windows.Forms.Timer timer;
    /// On a recognised store or kept on another Wi-Fi: Windows logs every BSSID read as a location access,
    /// so the timers trust the last status until a network or power event clears it.
    private bool settled;
    private string? settledStore;
    private readonly System.Windows.Forms.Timer usageTimer;
    private readonly System.Windows.Forms.Timer updateTimer;
    private readonly CancellationTokenSource lifetime = new();
    private ToolStripMenuItem? status;
    private StatsForm? statsForm;
    private AppRelease? available;
    private WifiResult? lastStatus;
    private string? lastTrace;
    private string? lastBalloon;
    private long lastBalloonAt;
    private bool automaticRunning;
    private bool manualRunning;
    private bool permissionNoticeShown;
    private bool locationReady;
    private bool closing;
    private bool disposed;
    private Func<Task>? clickAction;
    /// The "no Louisa / look-alike" notice already shown since the last time we were online.
    private string? lastSuggestion;

    public TrayApp(Connector connector, IWifi wifi, LocationService location, SettingsStore settings,
        UsageTracker usage, LoginItem loginItem, Updater updater, SingleInstance? instance, string[] startupArgs)
    {
        this.connector = connector;
        this.wifi = wifi;
        this.location = location;
        this.settings = settings;
        this.usage = usage;
        this.loginItem = loginItem;
        this.updater = updater;
        this.instance = instance;
        uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        menu = new ContextMenuStrip();
        menu.Opening += (_, e) =>
        {
            RefreshStatus();
            BuildMenu();
            e.Cancel = false;
        };
        BuildMenu();

        icon = new NotifyIcon { Icon = icons.Idle, Text = "路易莎 Wi-Fi", ContextMenuStrip = menu, Visible = true };
        // Left click opens the same menu as right click, like the macOS menu bar.
        icon.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            if (ShowContextMenu is { } show) show.Invoke(icon, null);
            else menu.Show(Cursor.Position);
        };
        icon.BalloonTipClicked += (_, _) =>
        {
            var action = clickAction;
            clickAction = null;
            if (action is not null) _ = action();
        };
        connector.StatusChanged += OnStatusChanged;
        connector.Trace += OnTrace;
        location.Changed += OnLocationChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        timer = new System.Windows.Forms.Timer { Interval = 15_000, Enabled = true };
        timer.Tick += (_, _) =>
        {
            if (settled || connector.WaitingToRescan) return;
            RefreshIcon();
            QueueAutomatic();
        };
        // Like macOS Tracker: a minute on Louisa Wi-Fi per tick; timers don't run while asleep.
        usageTimer = new System.Windows.Forms.Timer { Interval = 60_000, Enabled = true };
        usageTimer.Tick += (_, _) => RecordUsage();
        // Like macOS: check soon after start, then every 6 hours; dev builds only check from the menu.
        updateTimer = new System.Windows.Forms.Timer { Interval = 30_000, Enabled = Updater.IsPublished };
        updateTimer.Tick += (_, _) =>
        {
            updateTimer.Interval = 6 * 60 * 60 * 1000;
            _ = CheckForUpdatesAsync(manual: false);
        };

        _ = instance?.ListenAsync(args => uiContext.Post(_ => _ = RunCommandAsync(args), null), lifetime.Token);
        ReportRecoveredFiles();
        AppLog.Write($"started: {Stores.All.Count} stores");
        if (startupArgs.Length > 0) uiContext.Post(_ => _ = RunCommandAsync(startupArgs), null);
        QueueAutomatic();
    }

    // MARK: - Menu

    private void BuildMenu()
    {
        foreach (var old in menu.Items.Cast<ToolStripItem>().ToList()) old.Dispose();
        menu.Items.Clear();
        var items = menu.Items;

        // Like macOS: an available update leads the menu in bold.
        if (available is { } release)
        {
            var update = Item($"更新到 {Updater.Display(release.Version)}", InstallUpdateAsync);
            update.Font = new Font(update.Font, FontStyle.Bold);
            update.Disposed += (_, _) => update.Font.Dispose();
            items.Add(update);
            items.Add(new ToolStripSeparator());
        }

        status = lastStatus is { Suggest: Suggestion.IdentifyStore } unknown
            ? Item(unknown.Message, ChooseStoreAsync, "點這裡選擇所在門市，之後會自動辨識")
            : Disabled(lastStatus?.Message ?? Connector.NotConnected);
        items.Add(status);
        if (Connecting)
            items.Add(Item("暫停這次嘗試", () => { PauseAttempt(); return Task.CompletedTask; },
                "停止目前的連線嘗試；10 分鐘內不會自動重試這個基地台"));

        var known = KnownStores();
        var onlyKnown = settings.OnlyKnown;
        var stores = onlyKnown ? Stores.All.Where(s => known.Contains(s.Name)).ToList() : Stores.All;
        var here = location.LastUsableFix;

        // For when the password is posted on the wall: the nearest store's passwords, or type one.
        if (here is not null && Stores.Nearest(here.Latitude, here.Longitude, 1) is [var (nearest, _)])
        {
            var passwords = new ToolStripMenuItem("用密碼連線");
            passwords.DropDownItems.Add(Disabled(nearest.Name));
            AddPasswordItems(passwords.DropDownItems, nearest);
            items.Add(passwords);
        }
        items.Add(new ToolStripSeparator());

        // Without the permission Wi-Fi can't be scanned. Greyed but clickable: a disabled item could not explain why.
        var denied = location.Permission != LocationPermission.Allowed;
        ToolStripMenuItem Gate(ToolStripMenuItem item)
        {
            if (denied) item.ForeColor = SystemColors.GrayText;
            return item;
        }

        if (onlyKnown && stores.Count == 0)
            items.Add(Disabled("還沒有連過任何門市"));
        else if (here is not null)
        {
            items.Add(Disabled(onlyKnown ? "連過的門市" : "附近門市"));
            foreach (var (store, meters) in Stores.Nearest(here.Latitude, here.Longitude, 6, stores))
                items.Add(Gate(Item($"{store.Name}  ·  {Distance(meters)}", () => ConnectAsync(store, null), Tip(store))));
        }
        else
            items.Add(Gate(Item("連線到最近的門市", ConnectNearestAsync)));

        var all = Gate(new ToolStripMenuItem(Escape(onlyKnown ? "所有連過的門市" : "所有門市")) { Enabled = stores.Count > 0 });
        foreach (var (city, cityStores) in Stores.ByCity(stores))
        {
            var cityItem = new ToolStripMenuItem(Escape($"{city}（{cityStores.Count}）"));
            Lazy(cityItem, list =>
            {
                foreach (var store in cityStores) list.Add(StoreItem(store));
            });
            all.DropDownItems.Add(cityItem);
        }
        items.Add(all);
        items.Add(Gate(Item("搜尋門市…", ChooseStoreAsync)));
        items.Add(new ToolStripSeparator());

        items.Add(Item("連線統計…", () => { ShowStats(); return Task.CompletedTask; }));
        items.Add(new ToolStripSeparator());

        items.Add(Item("定位權限設定…", ManagePermissionAsync));
        items.Add(Toggle("自動連線", settings.AutoConnect, ToggleAutoConnect));
        var useLocation = Toggle("用定位找新門市", settings.UseLocation, ToggleUseLocation);
        useLocation.ToolTipText = "開啟時先試附近 3 家門市；不論開關都會再試最近去過與最常去的門市。「連線到最近的門市」一律使用定位";
        items.Add(useLocation);
        items.Add(LookAlikeMenu());
        items.Add(Toggle("只顯示連過的門市", onlyKnown, ToggleOnlyKnown));
        var login = Toggle("登入時開啟", SafeLoginEnabled(), ToggleLogin);
        login.Enabled = loginItem.Supported;
        if (!loginItem.Supported) login.ToolTipText = "請直接執行 LouisaWiFi.exe 才能設定";
        items.Add(login);
        items.Add(new ToolStripSeparator());
        items.Add(Item($"檢查更新（目前 {Updater.Display(updater.Current)}）", () => CheckForUpdatesAsync(manual: true)));
        items.Add(Item("結束", ExitAsync));
    }

    /// A store under 所有門市: try every candidate, or pick one.
    private ToolStripMenuItem StoreItem(Store store)
    {
        var item = new ToolStripMenuItem(Escape(store.Name)) { ToolTipText = Tip(store) };
        Lazy(item, list =>
        {
            list.Add(Item("自動嘗試", () => ConnectAsync(store, null)));
            list.Add(new ToolStripSeparator());
            AddPasswordItems(list, store);
        });
        return item;
    }

    private void AddPasswordItems(ToolStripItemCollection list, Store store)
    {
        foreach (var password in store.Passwords)
            list.Add(Item(password, () => ConnectAsync(store, password)));
        list.Add(Item("輸入密碼…", () => EnterPasswordAsync(store)));
    }

    /// 400+ stores: fill submenus only when opened.
    private static void Lazy(ToolStripMenuItem item, Action<ToolStripItemCollection> fill)
    {
        item.DropDownItems.Add(Disabled("…"));
        var filled = false;
        item.DropDownOpening += (_, _) =>
        {
            if (filled) return;
            filled = true;
            foreach (var placeholder in item.DropDownItems.Cast<ToolStripItem>().ToList()) placeholder.Dispose();
            item.DropDownItems.Clear();
            fill(item.DropDownItems);
        };
    }

    private static ToolStripMenuItem Disabled(string text) => new(Escape(text)) { Enabled = false };

    private static ToolStripMenuItem Item(string text, Func<Task> run, string? tip = null)
    {
        var item = new ToolStripMenuItem(Escape(text)) { ToolTipText = tip };
        item.Click += async (_, _) => await run();
        return item;
    }

    private static ToolStripMenuItem Toggle(string text, bool on, Action toggle)
    {
        var item = new ToolStripMenuItem(Escape(text)) { Checked = on };
        item.Click += (_, _) => toggle();
        return item;
    }

    // "&" would otherwise become a keyboard mnemonic and vanish from passwords.
    private static string Escape(string text) => text.Replace("&", "&&");

    private static string Tip(Store store) => $"{store.Address}\n{store.Phone}";

    private static string Distance(double meters) =>
        meters < 1000 ? $"{(int)(meters / 10) * 10} m" : $"{meters / 1000:0.0} km";

    // MARK: - Actions

    /// Like macOS: a store with no phone number that was never joined can only use the posted password.
    /// Naming the store of an unrecognised link needs no password, so that case is left alone.
    private Task ConnectAsync(Store store, string? password, string? ssid = null) =>
        password is null && store.Passwords.Count == 0 && !KnownStores().Contains(store.Name)
            && lastStatus?.Suggest != Suggestion.IdentifyStore
            ? EnterPasswordAsync(store, ssid)
            : RunManualAsync(token => connector.ConnectAsync(store, password, ssid, token));

    private Task ConnectNearestAsync() => ConnectNearestAsync(replaceOther: false);

    private async Task ConnectNearestAsync(bool replaceOther)
    {
        var result = await RunManualAsync(token => connector.ConnectNearestAsync(
            location, Stores.All, RecentStores(), replaceOther, token), needPosition: true);
        if (IsNoLouisa(result) && !closing) await ChooseStoreAsync();
    }

    /// The nearest-store search found nothing Louisa-like; the store search opens instead of a notice.
    private static bool IsNoLouisa(WifiResult? result) =>
        result is { Status: WifiStatus.Idle, Message: WifiResult.NoLouisaMessage };

    /// Tried after learned (and nearby) stores: the 3 most recently visited, then the 3 most used.
    private IReadOnlyList<Store> RecentStores()
    {
        var snapshot = usage.Snapshot();
        IEnumerable<Store> Top(IReadOnlyList<string> names) =>
            names.Select(name => Stores.Named(name)).OfType<Store>().Take(3);
        return Top(UsageStats.StoresByRecency(snapshot)).Concat(Top(UsageStats.StoresByTime(snapshot)))
            .DistinctBy(store => store.Name).ToList();
    }

    private async Task ChooseStoreAsync()
    {
        if (!await EnsureLocationAccessAsync(userInitiated: true, needPosition: false) || !BeginDialog()) return;
        (Store? Store, string? Password, string? Ssid) choice;
        try
        {
            var here = location.LastUsableFix;
            choice = StorePicker.Choose(Stores.Suggestions(here?.Latitude, here?.Longitude, KnownStores()));
        }
        finally { manualRunning = false; }
        if (choice.Store is { } store) await ConnectAsync(store, choice.Password, choice.Ssid);
        else QueueAutomatic();
    }

    private async Task EnterPasswordAsync(Store store, string? ssid = null)
    {
        if (!await EnsureLocationAccessAsync(userInitiated: true, needPosition: false) || !BeginDialog()) return;
        string? password;
        try { password = PasswordDialog.Ask(null, store.Name); }
        finally { manualRunning = false; }
        if (password is not null) await ConnectAsync(store, password, ssid);
        else QueueAutomatic();
    }

    /// Holds off auto-connect while the user is choosing.
    private bool BeginDialog()
    {
        if (manualRunning || closing) return false;
        manualRunning = true;
        connector.CancelAutomatic();
        return true;
    }

    /// A user action: supersedes auto-connect and always reports its outcome (no Louisa nearby: the caller decides).
    private async Task<WifiResult?> RunManualAsync(Func<CancellationToken, Task<WifiResult>> work, bool needPosition = false)
    {
        if (closing) return null;
        if (manualRunning)
        {
            Notify("正在進行其他連線操作，請稍候。");
            return null;
        }
        manualRunning = true;
        connector.CancelAutomatic();
        try
        {
            // Without the permission Wi-Fi can't be scanned: notify instead; only locating asks Windows.
            if (!await EnsureLocationAccessAsync(userInitiated: true, needPosition)) return null;
            if (closing) return null;
            var result = await work(lifetime.Token);
            if (!closing && !IsNoLouisa(result)) NotifyResult(result);
            return result;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception error)
        {
            OnStatusChanged(Failure(error));
            return null;
        }
        finally
        {
            manualRunning = false;
            ReportRecoveredFiles();
            QueueAutomatic();
        }
    }

    private async Task RunCommandAsync(IReadOnlyList<string> args)
    {
        if (closing) return;
        var (command, error) = CommandLine.Parse(args);
        if (error is not null)
        {
            Notify(error);
            return;
        }
        switch (command?.Kind)
        {
            case CommandKind.Nearest:
                await ConnectNearestAsync();
                break;
            case CommandKind.Connect:
                var name = command.Store!;
                if ((Stores.Named(name) ?? Stores.Named(name + "門市")) is { } store) await ConnectAsync(store, null);
                else Notify($"找不到門市：{name}");
                break;
            case CommandKind.Stats:
                ShowStats();
                break;
            case CommandKind.Update:
                // Like louisawifi://update: check first, install if one is already known.
                if (available is null) await CheckForUpdatesAsync(manual: true);
                else await InstallUpdateAsync();
                break;
            case CommandKind.Updated:
                Notify($"已更新到 {Updater.Display(updater.Current)}");
                // The previous exe is still exiting for a few seconds.
                await Task.Delay(TimeSpan.FromSeconds(20));
                CleanupUpdate();
                break;
            case CommandKind.UpdateFailed:
                Notify("更新失敗，已還原為原本的版本。");
                CleanupUpdate();
                break;
            default:
                RefreshStatus();
                Notify(lastStatus?.Message ?? "路易莎 Wi-Fi 正在背景執行，請從系統匣圖示操作。");
                break;
        }
    }

    private void ShowStats()
    {
        if (closing) return;
        if (statsForm is null)
        {
            statsForm = new StatsForm(usage);
            statsForm.FormClosed += (_, _) => statsForm = null;
        }
        statsForm.Show();
        if (statsForm.WindowState == FormWindowState.Minimized) statsForm.WindowState = FormWindowState.Normal;
        statsForm.Activate();
    }

    private void RecordUsage()
    {
        try
        {
            if ((settled ? settledStore : connector.CurrentStore()) is { } store) usage.Add(DateTime.Now, store);
        }
        catch (Exception error)
        {
            // A missing Wi-Fi adapter or a locked file must not stop the tray app.
            AppLog.Write($"無法記錄連線時間：{error.Message}");
        }
    }

    private void ToggleAutoConnect()
    {
        if (closing) return;
        try
        {
            settings.SetAutoConnect(!settings.AutoConnect);
            if (settings.AutoConnect) QueueAutomatic();
            else
            {
                connector.CancelAutomatic();
                location.SetWatching(false);
                OnStatusChanged(WifiResult.Idle("自動連線已關閉，仍可手動選店。"));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            OnStatusChanged(WifiResult.Failed($"無法更新自動連線設定：{error.Message}"));
        }
    }

    private void ToggleUseLocation()
    {
        if (closing) return;
        try
        {
            settings.SetUseLocation(!settings.UseLocation);
            location.SetWatching(locationReady && settings.AutoConnect && settings.UseLocation);
            QueueAutomatic();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Notify($"無法更新設定：{error.Message}");
        }
    }

    /// Like Windows Nearby sharing: on for a while, then off by itself; the title shows what is left when the menu opens.
    private ToolStripMenuItem LookAlikeMenu()
    {
        var left = LookAlikeRemaining();
        var item = new ToolStripMenuItem(Escape(left is { } time
            ? $"擴大嘗試其他路易莎 Wi-Fi（剩 {Math.Ceiling(time.TotalMinutes)} 分）"
            : "擴大嘗試其他路易莎 Wi-Fi"))
        {
            Checked = left is not null,
            Enabled = settings.AutoConnect,
            ToolTipText = "期間內，名稱像路易莎但不是 LouisaCoffee、Louisa、Louisa Coffee 的 Wi-Fi 也會在背景用門市密碼嘗試"
        };
        item.DropDownItems.Add(Toggle("關閉", left is null, () => SetLookAlike(null)));
        item.DropDownItems.Add(Toggle("10 分鐘", false, () => SetLookAlike(TimeSpan.FromMinutes(10))));
        item.DropDownItems.Add(Toggle("1 小時", false, () => SetLookAlike(TimeSpan.FromHours(1))));
        return item;
    }

    private TimeSpan? LookAlikeRemaining() =>
        settings.LookAlikeUntil is { } until && until > DateTimeOffset.Now ? until - DateTimeOffset.Now : null;

    private void SetLookAlike(TimeSpan? duration)
    {
        if (closing) return;
        try { settings.SetLookAlikeUntil(duration is { } span ? DateTimeOffset.Now + span : null); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Notify($"無法更新設定：{error.Message}");
            return;
        }
        AppLog.Write(duration is { } on ? $"擴大嘗試其他路易莎 Wi-Fi {on.TotalMinutes} 分鐘" : "關閉擴大嘗試");
        if (duration is null) return;
        // Let the outcome of the wider attempt be notified even if it repeats an earlier notice.
        lastSuggestion = null;
        QueueAutomatic();
    }

    private void PauseAttempt()
    {
        if (closing || !connector.PauseAttempt()) return;
        OnStatusChanged(WifiResult.Idle("已暫停這次嘗試，10 分鐘內不會自動重試。"));
    }

    private void ToggleOnlyKnown()
    {
        try { settings.SetOnlyKnown(!settings.OnlyKnown); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Notify($"無法更新設定：{error.Message}");
        }
    }

    private bool SafeLoginEnabled()
    {
        try { return loginItem.Enabled; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private void ToggleLogin()
    {
        try { loginItem.Set(!SafeLoginEnabled()); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                          or System.Security.SecurityException or InvalidOperationException)
        {
            Notify($"無法設定登入時開啟：{error.Message}");
        }
    }

    private async Task ManagePermissionAsync()
    {
        if (!BeginDialog()) return;
        try { await EnsureLocationAccessAsync(userInitiated: true, needPosition: false, showSettings: true); }
        catch (Exception error) { OnStatusChanged(Failure(error)); }
        finally
        {
            manualRunning = false;
            QueueAutomatic();
        }
    }

    /// Only reads the privacy settings; asks Windows (RequestAccessAsync) just before a position is needed
    /// or when the user opens the permission settings.
    private async Task<bool> EnsureLocationAccessAsync(bool userInitiated, bool needPosition, bool showSettings = false)
    {
        var asked = false;
        if (location.Permission != LocationPermission.Allowed || showSettings)
        {
            locationReady = false;
            location.SetWatching(false);
            if (!showSettings)
            {
                // Background: once per launch; a user action (the greyed item) explains itself every time.
                if (userInitiated || !permissionNoticeShown)
                    Notify(PermissionNotice, ManagePermissionAsync);
                permissionNoticeShown = true;
                return false;
            }
            using var dialog = new LocationPermissionDialog(location);
            if (dialog.ShowDialog() != DialogResult.OK || closing) return false;
            asked = true;
        }

        if (!locationReady && (needPosition || asked))
        {
            var permission = await location.RequestAccessAsync();
            if (closing) return false;
            if (permission != LocationPermission.Allowed)
            {
                OnStatusChanged(WifiResult.Idle("Windows 尚未允許定位或 Wi-Fi 資訊，請檢查定位設定。"));
                return false;
            }
            locationReady = true;
        }
        location.SetWatching(locationReady && settings.AutoConnect && settings.UseLocation);
        return true;
    }

    private const string PermissionNotice = "Windows 尚未允許定位，無法掃描附近的路易莎 Wi-Fi。\n點這則通知可開啟權限設定。";

    // MARK: - Auto-connect

    private void QueueAutomatic()
    {
        if (closing || !settings.AutoConnect) return;
        uiContext.Post(async _ => await RunAutomaticAsync(), null);
    }

    private async Task RunAutomaticAsync()
    {
        if (closing || manualRunning || automaticRunning || !settings.AutoConnect) return;
        automaticRunning = true;
        try
        {
            await EnsureLocationAccessAsync(userInitiated: false, needPosition: settings.UseLocation);
            if (closing || manualRunning || !settings.AutoConnect) return;
            var result = await connector.AutoConnectAsync(
                settings.UseLocation ? location : null, Stores.All, RecentStores(), LookAlikeRemaining() is not null,
                lifetime.Token);
            if (closing || result is null) return;
            if (result.Status == WifiStatus.Connected || wifi.HasInternet) lastSuggestion = null;
            // The 15 s timer keeps checking; say "nothing found" once per offline spell, not every tick.
            else if (result is { Status: WifiStatus.Idle, Suggest: not Suggestion.None } && result.Message != lastSuggestion)
            {
                lastSuggestion = result.Message;
                NotifyResult(result);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            OnStatusChanged(Failure(error));
        }
        finally
        {
            automaticRunning = false;
            ReportRecoveredFiles();
        }
    }

    private void OnLocationChanged()
    {
        uiContext.Post(_ =>
        {
            if (closing) return;
            if (location.Permission != LocationPermission.Allowed)
            {
                locationReady = false;
                location.SetWatching(false);
            }
            QueueAutomatic();
        }, null);
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs args) => OnNetworkChanged();
    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args) => OnNetworkChanged();

    private void OnNetworkChanged()
    {
        uiContext.Post(_ => { settled = false; RefreshIcon(); }, null);
        QueueAutomatic();
    }

    private void RefreshIcon()
    {
        if (disposed || closing) return;
        var connecting = Connecting;
        var onLouisa = false;
        try { onLouisa = !connecting && (settled ? settledStore : connector.CurrentStore()) is not null; }
        catch (Exception error) { AppLog.Write($"無法讀取目前 Wi-Fi：{error.Message}"); }
        var next = connecting ? icons.Connecting : onLouisa ? icons.Connected : icons.Idle;
        if (icon.Icon != next) icon.Icon = next;
    }
    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode is PowerModes.Suspend or PowerModes.Resume)
        {
            AppLog.Write($"power: {args.Mode}");
            uiContext.Post(_ => settled = false, null);
        }
        if (args.Mode == PowerModes.Resume) QueueAutomatic();
    }

    // MARK: - Status

    /// The 15 s timer repeats the same decisions; log a line only when it differs from the last.
    private void OnTrace(string message) => uiContext.Post(_ =>
    {
        if (message == lastTrace) return;
        lastTrace = message;
        AppLog.Write(message);
    }, null);

    private void OnStatusChanged(WifiResult result)
    {
        void Update()
        {
            if (disposed) return;
            var changed = lastStatus != result;
            ShowStatus(result);
            if (!changed) return;
            AppLog.Write(result.Message);
            if (result.Status is WifiStatus.Connected or WifiStatus.Failed) NotifyResult(result);
            else if (result.JoiningOther is { } other)
                Notify($"Windows 正在連線 {other}。\n點這則通知可中斷它，改連路易莎 Wi-Fi。",
                    () => ConnectNearestAsync(replaceOther: true));
        }

        uiContext.Post(_ => Update(), null);
    }

    private void ShowStatus(WifiResult result)
    {
        lastStatus = result;
        settledStore = result is { Status: WifiStatus.Connected, StoreName: { } store } ? store : null;
        settled = settledStore is not null || result.OnOtherWifi;
        if (status is not null && !status.IsDisposed) status.Text = Escape(result.Message);
        icon.Text = result.Message.Length > 63 ? result.Message[..60] + "..." : result.Message;
        RefreshIcon();
    }

    private bool Connecting => lastStatus?.Status == WifiStatus.Connecting && (automaticRunning || manualRunning);

    /// Opening the menu re-reads the link (like macOS menuNeedsUpdate) without logging or notifying.
    private void RefreshStatus()
    {
        if (disposed || closing || Connecting) return;
        try { ShowStatus(connector.CurrentStatus(lastStatus)); }
        catch (Exception error) { AppLog.Write($"無法讀取目前 Wi-Fi：{error.Message}"); }
    }

    private IReadOnlySet<string> KnownStores()
    {
        try { return connector.KnownStores(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return new HashSet<string>(); }
    }

    /// Some WinRT/COM errors have no message: log the type so the cause can be traced, and never show a blank toast.
    private static WifiResult Failure(Exception error)
    {
        AppLog.Write($"錯誤類型：{error.GetType().FullName}（0x{error.HResult:X8}）");
        return WifiResult.Failed(string.IsNullOrWhiteSpace(error.Message)
            ? $"發生未預期的錯誤（0x{error.HResult:X8}），請手動選店。"
            : error.Message);
    }

    private void NotifyResult(WifiResult result)
    {
        var message = result.Snoozed ? $"{result.Message}\n已暫停自動連線 10 分鐘。" : result.Message;
        switch (result.Suggest)
        {
            case Suggestion.PickStore:
                Notify($"{message}\n點這則通知可搜尋門市。", ChooseStoreAsync);
                break;
            case Suggestion.IdentifyStore:
                Notify($"{message}\n點這則通知可選擇所在門市，之後會自動辨識。", ChooseStoreAsync);
                break;
            case Suggestion.TryLookAlike:
                Notify($"{message}\n點這則通知可擴大嘗試 10 分鐘。", () =>
                {
                    SetLookAlike(TimeSpan.FromMinutes(10));
                    return Task.CompletedTask;
                });
                break;
            default:
                Notify(message);
                break;
        }
    }

    /// Balloon (a toast on Windows 10/11); the same text within 10 s is shown once.
    private void Notify(string message, Func<Task>? onClick = null)
    {
        if (disposed || string.IsNullOrWhiteSpace(message)) return;
        var now = Environment.TickCount64;
        if (message == lastBalloon && now - lastBalloonAt < 10_000) return;
        lastBalloon = message;
        lastBalloonAt = now;
        clickAction = onClick;
        icon.ShowBalloonTip(3000, "路易莎 Wi-Fi", message, ToolTipIcon.None);
    }

    private void ReportRecoveredFiles()
    {
        while (JsonFile.Recovered.TryDequeue(out var message))
        {
            AppLog.Write(message);
            Notify(message);
        }
    }

    // MARK: - Updates

    private static string UpdateFolder => Path.Combine(StoragePaths.Root, "update");

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (closing) return;
        try
        {
            var release = await updater.CheckAsync(lifetime.Token);
            if (release is null)
            {
                if (manual) Notify($"目前已是最新版本（{Updater.Display(updater.Current)}）");
                return;
            }
            var version = Updater.Display(release.Version);
            if (manual || available?.Version != release.Version)
                Notify($"有新版本 {version}，請從選單選擇「更新到 {version}」");
            available = release;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            // Offline (e.g. before joining the café Wi-Fi) or rate-limited: try again next time.
            AppLog.Write($"檢查更新失敗：{error.Message}");
            if (manual) Notify("檢查更新失敗，請稍後再試。");
        }
    }

    private async Task InstallUpdateAsync()
    {
        if (available is not { } release || closing) return;
        if (automaticRunning || !BeginDialog())
        {
            Notify("正在連線，請稍後再更新。");
            return;
        }

        var exe = Environment.ProcessPath;
        var folder = exe is null ? null : Path.GetDirectoryName(exe);
        if (!Updater.IsPublished || folder is null || !Updater.CanWrite(folder))
        {
            // Never elevate: e.g. under Program Files, just send the user to the download page.
            manualRunning = false;
            Process.Start(new ProcessStartInfo(release.Page.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            Notify("無法自動更新這個位置的程式，已開啟下載頁。");
            return;
        }

        string staging;
        try
        {
            Notify($"正在下載 {Updater.Display(release.Version)}…");
            var zip = await updater.DownloadAsync(release, UpdateFolder, lifetime.Token);
            staging = Updater.Extract(zip, Path.Combine(UpdateFolder, "staging"), release.Version);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            manualRunning = false;
            AppLog.Write($"更新失敗：{error.Message}");
            Notify($"更新失敗：{error.Message}");
            return;
        }

        AppLog.Write($"updating to {Updater.Display(release.Version)}");
        await StopAsync();
        try
        {
            Updater.Swap(folder, staging);
            // Hand the single-instance lock to the new version before starting it.
            instance?.Dispose();
            using var started = Process.Start(new ProcessStartInfo(exe!, "--updated") { UseShellExecute = false })
                ?? throw new InvalidOperationException("無法啟動新版本。");
            if (await Task.Run(() => started.WaitForExit(8000)))
                throw new InvalidOperationException($"新版本啟動後立即結束（代碼 {started.ExitCode}）。");
        }
        catch (Exception error)
        {
            AppLog.Write($"更新失敗，還原原本版本：{error}");
            try
            {
                Updater.Rollback(folder);
                Process.Start(new ProcessStartInfo(exe!, "--update-failed") { UseShellExecute = false })?.Dispose();
            }
            catch (Exception rollback)
            {
                AppLog.Write($"無法還原：{rollback}");
            }
        }
        ExitThread();
    }

    private void CleanupUpdate()
    {
        if (Environment.ProcessPath is { } exe && Path.GetDirectoryName(exe) is { } folder)
            Updater.Cleanup(folder, UpdateFolder);
    }

    // MARK: - Exit

    private async Task ExitAsync()
    {
        if (closing) return;
        await StopAsync();
        ExitThread();
    }

    private async Task StopAsync()
    {
        closing = true;
        timer.Stop();
        usageTimer.Stop();
        updateTimer.Stop();
        location.SetWatching(false);
        lifetime.Cancel();
        await connector.CancelAndWaitAsync();
    }

    protected override void ExitThreadCore()
    {
        closing = true;
        lifetime.Cancel();
        timer.Stop();
        timer.Dispose();
        usageTimer.Stop();
        usageTimer.Dispose();
        updateTimer.Stop();
        updateTimer.Dispose();
        statsForm?.Close();
        location.SetWatching(false);
        location.Changed -= OnLocationChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        connector.StatusChanged -= OnStatusChanged;
        connector.Trace -= OnTrace;
        disposed = true;
        icon.Visible = false;
        icon.Dispose();
        icons.Connected.Dispose();
        icons.Connecting.Dispose();
        icons.Idle.Dispose();
        menu.Dispose();
        AppLog.Write("exited");
        base.ExitThreadCore();
    }
}

static class AppIcon
{
    public static Icon Load()
    {
        using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream("AppIcon.ico")!;
        return new Icon(stream, SystemInformation.SmallIconSize);
    }

    /// Tray states like macOS (filled cup / ellipsis / outline): colour, colour with a dot, grey.
    public static (Icon Connected, Icon Connecting, Icon Idle) States()
    {
        using var source = Load();
        using var colour = source.ToBitmap();
        using var grey = new Bitmap(colour.Width, colour.Height);
        using (var g = Graphics.FromImage(grey))
        using (var attributes = new System.Drawing.Imaging.ImageAttributes())
        {
            float[][] luma = [[.3f, .3f, .3f, 0, 0], [.59f, .59f, .59f, 0, 0], [.11f, .11f, .11f, 0, 0], [0, 0, 0, .7f, 0], [0, 0, 0, 0, 1]];
            attributes.SetColorMatrix(new System.Drawing.Imaging.ColorMatrix(luma));
            g.DrawImage(colour, new Rectangle(Point.Empty, colour.Size), 0, 0, colour.Width, colour.Height, GraphicsUnit.Pixel, attributes);
        }
        using var busy = new Bitmap(colour);
        using (var g = Graphics.FromImage(busy))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var d = busy.Width / 2;
            var dot = new Rectangle(busy.Width - d, busy.Height - d, d - 1, d - 1);
            g.FillEllipse(Brushes.Orange, dot);
            g.DrawEllipse(Pens.White, dot);
        }
        return (FromBitmap(colour), FromBitmap(busy), FromBitmap(grey));
    }

    // A PNG-in-ICO stream gives an Icon that owns its handle (Icon.FromHandle would leak it).
    private static Icon FromBitmap(Bitmap bitmap)
    {
        using var png = new MemoryStream();
        bitmap.Save(png, System.Drawing.Imaging.ImageFormat.Png);
        using var ico = new MemoryStream();
        using (var w = new BinaryWriter(ico, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write((short)0); w.Write((short)1); w.Write((short)1);
            w.Write((byte)bitmap.Width); w.Write((byte)bitmap.Height); w.Write((byte)0); w.Write((byte)0);
            w.Write((short)1); w.Write((short)32); w.Write((int)png.Length); w.Write(22);
            w.Write(png.ToArray());
        }
        ico.Position = 0;
        return new Icon(ico);
    }
}
