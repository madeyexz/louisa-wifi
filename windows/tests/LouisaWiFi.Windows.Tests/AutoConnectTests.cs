using LouisaWiFi.Windows.Models;
using LouisaWiFi.Windows.Platform;
using LouisaWiFi.Windows.Services;

namespace LouisaWiFi.Windows.Tests;

public class AutoConnectTests
{
    private static readonly DateTimeOffset start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string Bssid = "AA:BB:CC:DD:EE:01";

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeLocation : ILocationProvider
    {
        public LocationResult Result { get; set; } = new(null, "沒有可用定位。");
        public Action? OnGet { get; set; }
        public int Calls { get; private set; }
        public Task<LocationResult> GetLocationAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            OnGet?.Invoke();
            return Task.FromResult(Result);
        }
    }

    private sealed class FakeWifi : IWifi
    {
        public WifiConnection? Current { get; set; }
        public bool HasInternet { get; set; }
        public bool CanReadBssid { get; set; } = true;
        public bool DenyScan { get; set; }
        public WifiScan Scan { get; set; } = new([new WifiAccessPoint(Bssid, -50)]);
        public string? SuccessPassword { get; set; }
        public Func<string, CancellationToken, Task<bool>>? ConnectHandler { get; set; }
        public Func<CancellationToken, Task>? ScanGate { get; set; }
        public List<(string Password, string? Bssid, string Ssid)> Tried { get; } = [];
        public int Scans { get; private set; }
        public int Restores { get; private set; }
        public WifiProfileBackup? Restored { get; private set; }
        public Exception? RestoreError { get; init; }
        public string? CapturedSsid { get; private set; }
        public string? RestoredSsid { get; private set; }

        public async Task<WifiScan> ScanAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Scans++;
            if (ScanGate is not null) await ScanGate(cancellationToken);
            if (DenyScan) throw new UnauthorizedAccessException("Wi-Fi access denied");
            return Scan;
        }

        public WifiProfileBackup? CaptureLouisaProfile(string ssid)
        {
            CapturedSsid = ssid;
            return new("<original />", 2);
        }

        public async Task<bool> ConnectAsync(string ssid, string password, string? bssid, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Tried.Add((password, bssid, ssid));
            var success = ConnectHandler is null
                ? password == SuccessPassword
                : await ConnectHandler(password, cancellationToken);
            if (success) Current = new WifiConnection(ssid, bssid);
            return success;
        }

        public void RestoreLouisaProfile(string ssid, WifiProfileBackup? original)
        {
            Restores++;
            if (RestoreError is not null) throw RestoreError;
            RestoredSsid = ssid;
            Restored = original;
        }

        public int Disconnects { get; private set; }
        public void Disconnect()
        {
            Disconnects++;
            Current = null;
        }
    }

    private sealed class MemoryLearned : ILearnedStore
    {
        private readonly Dictionary<string, LearnedEntry> entries = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyDictionary<string, LearnedEntry> All => entries;
        public void Remember(IEnumerable<string> bssids, string storeName, int? passwordIndex)
        {
            foreach (var bssid in bssids)
                entries[LearnedStore.Normalize(bssid)] = new LearnedEntry(storeName, passwordIndex);
        }
    }

    private sealed class MemorySecrets : ISecretStore
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? Get(string bssid) => Values.GetValueOrDefault(LearnedStore.Normalize(bssid));
        public void Set(string bssid, string password) => Values[LearnedStore.Normalize(bssid)] = password;
    }

    private static Store StoreAt(string name, double lat, params string[] passwords) =>
        new(name, "台北市 測試", "", lat, 121, passwords);

    private static LocationFix Fix(DateTimeOffset timestamp) => new(25, 121, 100, timestamp);

    [Fact]
    public void LocationFixEnforcesExactAgeAndAccuracyLimits()
    {
        var fix = new LocationFix(25, 121, 499.999, start.AddMinutes(-5));

        Assert.True(fix.IsUsable(start));
        Assert.False((fix with { Timestamp = fix.Timestamp.AddTicks(-1) }).IsUsable(start));
        Assert.False((fix with { Accuracy = 500 }).IsUsable(start));
        Assert.False((fix with { Accuracy = -1 }).IsUsable(start));
        Assert.False((fix with { Accuracy = double.NaN }).IsUsable(start));
        Assert.False((fix with { Latitude = 91 }).IsUsable(start));
        Assert.False((fix with { Longitude = double.PositiveInfinity }).IsUsable(start));
        Assert.False((fix with { Timestamp = start.AddTicks(1) }).IsUsable(start));
    }

    [Fact]
    public void NearbyCandidatesRespectFiveKilometers()
    {
        const double radius = 6371008.8;
        static double LatitudeAt(double meters) => 25 + meters / radius * 180 / Math.PI;
        var stores = new[]
        {
            StoreAt("內側", LatitudeAt(4999.9), "inside"),
            StoreAt("外側", LatitudeAt(5000.1), "outside")
        };

        var candidates = ConnectionPlanner.Nearby(Fix(start), stores);

        Assert.Equal(["內側"], candidates.Select(candidate => candidate.Store.Name));
    }

    [Fact]
    public async Task LearnedPasswordWorksWithoutLocationAndIsTriedImmediately()
    {
        var store = StoreAt("已學習", 24, "wrong", "known-good");
        var wifi = new FakeWifi { SuccessPassword = "known-good" };
        var learned = new MemoryLearned();
        learned.Remember([Bssid], store.Name, 1);
        var location = new FakeLocation();
        var connector = new Connector(wifi, learned, new MemorySecrets(), new Clock());

        var result = await connector.AutoConnectAsync(location, [store]);

        Assert.Equal(WifiStatus.Connected, result?.Status);
        Assert.Equal(["known-good"], wifi.Tried.Select(item => item.Password));
        Assert.Equal(0, location.Calls);
        Assert.Equal(0, wifi.Restores);
    }

    [Fact]
    public async Task AutomaticCandidatesUseLearnedFirstThenInterleaveNearestThree()
    {
        var known = StoreAt("已學習", 24, "unused", "known");
        var first = StoreAt("一", 25.001, "a0", "known");
        var second = StoreAt("二", 25.002, "b0", "b1");
        var third = StoreAt("三", 25.003, "c0", "c1");
        var fourth = StoreAt("四", 25.004, "d0");
        var wifi = new FakeWifi();
        var learned = new MemoryLearned();
        learned.Remember([Bssid], known.Name, 1);
        var location = new FakeLocation { Result = new LocationResult(Fix(start), null) };
        var connector = new Connector(wifi, learned, new MemorySecrets(), new Clock());

        var result = await connector.AutoConnectAsync(location, [fourth, known, third, second, first]);

        Assert.Equal(WifiStatus.Failed, result?.Status);
        Assert.Equal(["known", "a0", "b0", "c0", "b1", "c1"], wifi.Tried.Select(item => item.Password));
        Assert.All(wifi.Tried, item => Assert.Equal(Bssid, item.Bssid));
        Assert.Equal(1, wifi.Restores);
        Assert.Equal("<original />", wifi.Restored?.Xml);
    }

    [Theory]
    [InlineData("LouisaCoffee", true, true)]
    [InlineData("Louisa", true, true)]
    [InlineData("Louisa Coffee", true, true)]
    [InlineData("LouisaCoffee879", false, true)]
    [InlineData("louisacoffee", false, true)]
    [InlineData("Louisa-Guest", false, true)]
    [InlineData("路易莎咖啡", false, true)]
    [InlineData("LouisaCoffee ", false, true)]
    [InlineData("Suipingyuan", false, false)]
    [InlineData(null, false, false)]
    public void LouisaNetworkSeparatesStandardNamesFromLookAlikes(string? ssid, bool standard, bool looksLouisa)
    {
        Assert.Equal(standard, LouisaNetwork.IsStandard(ssid));
        Assert.Equal(looksLouisa, LouisaNetwork.IsLouisa(ssid));
    }

    [Fact]
    public void TargetPrefersStandardThenLearnedThenLookAlike()
    {
        var learned = new MemoryLearned();
        learned.Remember(["AA:BB:CC:DD:EE:03"], "店", 0);
        WifiAccessPoint lookAlike = new("AA:BB:CC:DD:EE:01", -40, "LouisaCoffee879"),
            own = new("AA:BB:CC:DD:EE:03", -45, "Suipingyuan"),
            louisa = new("AA:BB:CC:DD:EE:02", -60, "Louisa"),
            other = new("AA:BB:CC:DD:EE:04", -30, "Home");

        Assert.Equal("Standard:Louisa", Tier([lookAlike, own, louisa, other]));
        Assert.Equal("Learned:Suipingyuan", Tier([lookAlike, own, other]));
        Assert.Equal("LookAlike:LouisaCoffee879", Tier([lookAlike, other]));
        Assert.Null(ConnectionPlanner.Target(new([other]), learned.All));

        string? Tier(WifiAccessPoint[] points) => ConnectionPlanner.Target(new(points), learned.All) is { } target
            ? $"{target.Tier}:{string.Join(",", target.Scan.AccessPoints.Select(p => p.Ssid))}"
            : null;
    }

    [Fact]
    public async Task StandardNameIsTriedBeforeStrongerLookAlike()
    {
        var store = StoreAt("新店", 25.001, "wrong", "right");
        var wifi = new FakeWifi
        {
            SuccessPassword = "right",
            Scan = new([
                new WifiAccessPoint("AA:BB:CC:DD:EE:02", -50, "LouisaCoffee879"),
                new WifiAccessPoint(Bssid, -55, "Louisa")
            ])
        };
        var learned = new MemoryLearned();
        var location = new FakeLocation { Result = new LocationResult(Fix(start), null) };
        var connector = new Connector(wifi, learned, new MemorySecrets(), new Clock());

        var result = await connector.AutoConnectAsync(location, [store]);

        Assert.Equal(WifiStatus.Connected, result?.Status);
        Assert.All(wifi.Tried, item => Assert.Equal("Louisa", item.Ssid));
        Assert.Equal([LearnedStore.Normalize(Bssid)], learned.All.Keys);
    }

    [Fact]
    public async Task LookAlikeIsOnlyOfferedAutomaticallyAndTriedWhenTheUserAsks()
    {
        var wifi = new FakeWifi { Scan = new([new WifiAccessPoint(Bssid, -50, "LouisaCoffee879")]) };
        var location = new FakeLocation { Result = new LocationResult(Fix(start), null) };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), new Clock());
        var store = StoreAt("新店", 25.001, "wrong");

        var offered = await connector.AutoConnectAsync(location, [store]);
        Assert.Equal((WifiStatus.Idle, Suggestion.TryLookAlike), (offered?.Status, offered?.Suggest));
        Assert.Contains("LouisaCoffee879", offered?.Message);
        Assert.Empty(wifi.Tried);

        var result = await connector.ConnectNearestAsync(null, [store], [store]);
        Assert.Equal((WifiStatus.Failed, Suggestion.PickStore), (result.Status, result.Suggest));
        Assert.Equal([("wrong", "LouisaCoffee879")], wifi.Tried.Select(item => (item.Password, item.Ssid)));
        Assert.Equal("LouisaCoffee879", wifi.RestoredSsid);
        Assert.Equal(0, location.Calls);
    }

    [Fact]
    public async Task AllowedLookAlikeIsTriedInTheBackgroundAndRemembered()
    {
        var wifi = new FakeWifi { Scan = new([new WifiAccessPoint(Bssid, -50, "LOUISA COFFEE2")]), SuccessPassword = "good" };
        var learned = new MemoryLearned();
        var connector = new Connector(wifi, learned, new MemorySecrets(), new Clock());
        var store = StoreAt("信義新生", 25, "wrong", "good");

        var result = await connector.AutoConnectAsync(null, [store], [store], tryLookAlike: true);

        Assert.Equal(WifiStatus.Connected, result?.Status);
        Assert.Equal(["wrong", "good"], wifi.Tried.Select(item => item.Password));
        Assert.All(wifi.Tried, item => Assert.Equal("LOUISA COFFEE2", item.Ssid));
        Assert.Equal("信義新生", learned.All[LearnedStore.Normalize(Bssid)].StoreName);
        Assert.Equal("信義新生", connector.CurrentStore());
    }

    [Fact]
    public async Task UnlearnedLookAlikeIsNotAStoreVisitEvenWithExpandedSearch()
    {
        var wifi = new FakeWifi { Current = new WifiConnection("Louisa's iPhone", Bssid) };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets());

        Assert.Null(connector.CurrentStore());
        Assert.Equal(WifiResult.Idle(Connector.NotConnected), connector.CurrentStatus(null));
        Assert.Equal(WifiResult.KeepOther(), await connector.AutoConnectAsync(null, [], tryLookAlike: true));
        Assert.Equal(0, wifi.Scans);

        wifi.Scan = new([new WifiAccessPoint(Bssid, -50, "Louisa's iPhone")]);
        Assert.Equal(WifiResult.KeepOther(), await connector.ConnectAsync(StoreAt("附近", 25, "candidate")));
        Assert.Empty(wifi.Tried);
        Assert.Empty(connector.KnownStores());
    }

    [Fact]
    public async Task PausedAttemptIsNotRetriedAutomaticallyForTenMinutes()
    {
        var store = StoreAt("店", 25, "pw");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wifi = new FakeWifi
        {
            ConnectHandler = async (_, token) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return false;
            }
        };
        var clock = new Clock();
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), clock);

        var automatic = connector.AutoConnectAsync(null, [store], [store]);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(connector.PauseAttempt());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => automatic);
        Assert.Equal(1, wifi.Restores);
        Assert.False(connector.PauseAttempt());

        clock.Now = start.AddMinutes(9);
        Assert.Null(await connector.AutoConnectAsync(null, [store], [store]));
        Assert.Single(wifi.Tried);

        wifi.ConnectHandler = null;
        clock.Now = start.AddMinutes(10).AddSeconds(1);
        await connector.AutoConnectAsync(null, [store], [store]);
        Assert.Equal(2, wifi.Tried.Count);
    }

    [Fact]
    public async Task PauseDuringScanStartsNoAttemptAndHoldsBackAutoConnectUntilAManualRun()
    {
        var store = StoreAt("店", 25, "pw");
        var scanning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wifi = new FakeWifi
        {
            ScanGate = async token =>
            {
                scanning.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
        };
        var clock = new Clock();
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), clock);

        var automatic = connector.AutoConnectAsync(null, [store], [store]);
        await scanning.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(connector.PauseAttempt());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => automatic);
        Assert.Empty(wifi.Tried);

        wifi.ScanGate = null;
        clock.Now = start.AddMinutes(9);
        Assert.Null(await connector.AutoConnectAsync(null, [store], [store]));
        Assert.Equal(1, wifi.Scans);
        Assert.Empty(wifi.Tried);

        // A user action is never held back, and ends the pause.
        await connector.ConnectNearestAsync(null, [store], [store]);
        Assert.Single(wifi.Tried);
        clock.Now = start.AddMinutes(9).AddSeconds(20);
        await connector.AutoConnectAsync(null, [store], [store]);
        Assert.Equal(3, wifi.Scans);
    }

    [Fact]
    public async Task NoLouisaNetworkSuggestsTheStoreSearch()
    {
        var wifi = new FakeWifi { Scan = new([new WifiAccessPoint(Bssid, -50, "Home")]) };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), new Clock());

        var result = await connector.AutoConnectAsync(null, [StoreAt("店", 25, "pw")]);

        Assert.Equal((WifiStatus.Idle, Suggestion.PickStore), (result?.Status, result?.Suggest));
        Assert.Equal(WifiResult.NoLouisaMessage, result?.Message);
        Assert.Empty(wifi.Tried);
    }

    [Fact]
    public async Task EmptyScanDelaysOnlyAutomaticScansForOneMinute()
    {
        var clock = new Clock();
        var wifi = new FakeWifi { Scan = new([]) };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), clock);

        Assert.Equal(WifiResult.NoLouisa(), await connector.AutoConnectAsync(null, []));
        clock.Now = start.AddMinutes(1).AddTicks(-1);
        Assert.Null(await connector.AutoConnectAsync(null, []));
        Assert.Equal(1, wifi.Scans);
        clock.Now = start.AddMinutes(1);
        Assert.Equal(WifiResult.NoLouisa(), await connector.AutoConnectAsync(null, []));
        Assert.Equal(2, wifi.Scans);

        wifi.Scan = new([new WifiAccessPoint(Bssid, -50)]);
        wifi.SuccessPassword = "right";
        var store = StoreAt("附近", 25, "right");
        Assert.Equal(WifiResult.Connected(store.Name), await connector.ConnectNearestAsync(null, [store], [store]));
        Assert.Equal(3, wifi.Scans);
    }

    [Fact]
    public async Task NewConnectionIsRecognizedDuringScanBackoff()
    {
        var wifi = new FakeWifi { Scan = new([]) };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), new Clock());
        await connector.AutoConnectAsync(null, []);

        wifi.Current = new WifiConnection("Louisa", Bssid);
        Assert.Equal(WifiResult.Unrecognized("Louisa"), await connector.AutoConnectAsync(null, []));
        Assert.Equal(1, wifi.Scans);
    }

    [Fact]
    public async Task LearnedStoreNetworkTriesOnlyThatStoreAndSurvivesOurOwnJoin()
    {
        var store = StoreAt("翠屏園", 24, "first", "remembered", "third");
        var recent = StoreAt("最近", 25, "recent");
        var wifi = new FakeWifi { Scan = new([new WifiAccessPoint(Bssid, -50, "Suipingyuan")]) };
        // Windows reports our own join as "joining" without a name; that must not stop the attempt.
        wifi.ConnectHandler = (_, _) =>
        {
            wifi.Current = new WifiConnection("", null, Joining: true);
            return Task.FromResult(false);
        };
        var learned = new MemoryLearned();
        learned.Remember([Bssid], store.Name, 1);
        var connector = new Connector(wifi, learned, new MemorySecrets(), new Clock());

        var result = await connector.AutoConnectAsync(null, [recent, store], [recent]);

        Assert.Equal((WifiStatus.Failed, Suggestion.PickStore), (result?.Status, result?.Suggest));
        Assert.Equal(["remembered", "first", "third"], wifi.Tried.Select(item => item.Password));
        Assert.All(wifi.Tried, item => Assert.Equal("Suipingyuan", item.Ssid));

        wifi.Current = new WifiConnection("Suipingyuan", Bssid);
        Assert.Equal("翠屏園", connector.CurrentStore());
        Assert.Equal(WifiStatus.Connected, connector.CurrentStatus(null).Status);
    }

    [Fact]
    public async Task PickerWifiNameJoinsAndLearnsThatNetwork()
    {
        var store = StoreAt("翠屏園", 24, "wrong", "right");
        var wifi = new FakeWifi
        {
            SuccessPassword = "right",
            Scan = new([new WifiAccessPoint("AA:BB:CC:DD:EE:02", -40, "Louisa"), new WifiAccessPoint(Bssid, -50, "Suipingyuan")])
        };
        var learned = new MemoryLearned();
        var connector = new Connector(wifi, learned, new MemorySecrets(), new Clock());

        Assert.Contains("附近找不到 Nope", (await connector.ConnectAsync(store, ssid: "Nope")).Message);
        var result = await connector.ConnectAsync(store, ssid: "Suipingyuan");

        Assert.Equal(WifiStatus.Connected, result.Status);
        Assert.All(wifi.Tried, item => Assert.Equal(("Suipingyuan", Bssid), (item.Ssid, item.Bssid)));
        Assert.Equal([LearnedStore.Normalize(Bssid)], learned.All.Keys);
    }

    [Fact]
    public async Task NoStoreWithinRangeOfAUsableFixNotifies()
    {
        var wifi = new FakeWifi();
        var location = new FakeLocation { Result = new LocationResult(Fix(start), null) };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), new Clock());

        var result = await connector.AutoConnectAsync(location, [StoreAt("遠方", 26, "candidate")]);

        Assert.Equal(WifiStatus.Failed, result?.Status);
        Assert.True(result?.Snoozed);
        Assert.Contains("5 公里內", result?.Message);
        Assert.Empty(wifi.Tried);
    }

    [Fact]
    public async Task NoValidLocationNotifiesAndSnoozesLikeMacUntilTheUserRetries()
    {
        var clock = new Clock();
        var store = StoreAt("附近", 25.001, "correct");
        var wifi = new FakeWifi { SuccessPassword = "correct" };
        var location = new FakeLocation { Result = new LocationResult(Fix(start.AddMinutes(-6)), null) };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), clock);

        var first = await connector.AutoConnectAsync(location, [store]);
        Assert.Equal(WifiStatus.Failed, first?.Status);
        Assert.True(first?.Snoozed);
        Assert.Contains("過期", first?.Message);
        Assert.Empty(wifi.Tried);
        Assert.Equal(0, wifi.Restores);

        location.Result = new LocationResult(Fix(start), null);
        clock.Now = start.AddMinutes(1);
        Assert.Null(await connector.AutoConnectAsync(location, [store]));

        var retried = await connector.ConnectNearestAsync(location, [store]);
        Assert.Equal(WifiStatus.Connected, retried.Status);
        Assert.Equal(["correct"], wifi.Tried.Select(item => item.Password));
    }

    [Fact]
    public async Task ConnectNearestIgnoresSnoozeAndQuietPeriod()
    {
        var clock = new Clock();
        var store = StoreAt("附近", 25.001, "wrong", "right");
        var wifi = new FakeWifi();
        var location = new FakeLocation { Result = new LocationResult(Fix(clock.Now), null) };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), clock);

        Assert.Equal(WifiStatus.Failed, (await connector.AutoConnectAsync(location, [store]))?.Status);
        clock.Now = start.AddSeconds(1);
        Assert.Null(await connector.AutoConnectAsync(location, [store]));

        wifi.SuccessPassword = "right";
        var result = await connector.ConnectNearestAsync(location, [store]);
        Assert.Equal(WifiStatus.Connected, result.Status);
        Assert.Equal("附近", result.StoreName);
        Assert.Equal(["wrong", "right", "wrong", "right"], wifi.Tried.Select(item => item.Password));
        Assert.Equal(["附近"], connector.KnownStores());
        Assert.Equal("附近", connector.CurrentStore());
    }

    [Fact]
    public void CurrentStoreDistinguishesUnknownLouisaFromOtherNetworks()
    {
        var wifi = new FakeWifi();
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), new Clock());
        Assert.Null(connector.CurrentStore());
        wifi.Current = new WifiConnection("OtherWiFi", Bssid);
        Assert.Null(connector.CurrentStore());
        wifi.Current = new WifiConnection("LouisaCoffee", null);
        Assert.Equal("", connector.CurrentStore());
    }

    [Fact]
    public void CurrentStatusDropsStaleConnectionButKeepsFailures()
    {
        var wifi = new FakeWifi();
        var learned = new MemoryLearned();
        learned.Remember([Bssid], "新店", 0);
        var connector = new Connector(wifi, learned, new MemorySecrets(), new Clock());
        var reported = 0;
        connector.StatusChanged += _ => reported++;

        wifi.Current = new WifiConnection("LouisaCoffee", Bssid);
        Assert.Equal(WifiResult.Connected("新店"), connector.CurrentStatus(WifiResult.Failed("失敗")));

        wifi.Current = null;
        Assert.Equal(WifiResult.Idle(Connector.NotConnected), connector.CurrentStatus(WifiResult.Connected("新店")));
        Assert.Equal(WifiResult.Idle(Connector.NotConnected), connector.CurrentStatus(WifiResult.Connecting("新店")));
        Assert.Equal(WifiResult.Idle(Connector.NotConnected), connector.CurrentStatus(null));
        Assert.Equal(WifiResult.Failed("失敗"), connector.CurrentStatus(WifiResult.Failed("失敗")));
        Assert.Equal(0, reported);
    }

    [Fact]
    public async Task FailedBssidIsSuppressedForTenMinutes()
    {
        var clock = new Clock();
        var store = StoreAt("附近", 25.001, "wrong");
        var wifi = new FakeWifi();
        var location = new FakeLocation { Result = new LocationResult(Fix(clock.Now), null) };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), clock);

        Assert.Equal(WifiStatus.Failed, (await connector.AutoConnectAsync(location, [store]))?.Status);
        clock.Now = start.AddSeconds(15);
        Assert.Null(await connector.AutoConnectAsync(location, [store]));
        clock.Now = start.AddMinutes(10).AddTicks(-1);
        Assert.Null(await connector.AutoConnectAsync(location, [store]));
        Assert.Single(wifi.Tried);

        clock.Now = start.AddMinutes(10);
        location.Result = new LocationResult(Fix(clock.Now), null);
        Assert.Equal(WifiStatus.Failed, (await connector.AutoConnectAsync(location, [store]))?.Status);
        Assert.Equal(2, wifi.Tried.Count);
        Assert.Equal(2, wifi.Restores);
    }

    [Fact]
    public async Task ConnectionEventsAreQuietForFifteenSeconds()
    {
        var clock = new Clock();
        var store = StoreAt("附近", 25.001, "wrong");
        var wifi = new FakeWifi();
        var location = new FakeLocation { Result = new LocationResult(Fix(start), null) };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), clock);

        await connector.ConnectAsync(store);
        Assert.Equal(1, wifi.Scans);
        clock.Now = start.AddSeconds(15).AddTicks(-1);
        Assert.Null(await connector.AutoConnectAsync(location, [store]));
        Assert.Equal(1, wifi.Scans);

        clock.Now = start.AddSeconds(15);
        await connector.AutoConnectAsync(location, [store]);
        Assert.Equal(2, wifi.Scans);
    }

    [Fact]
    public async Task ExistingInternetOrOtherWifiIsNotInterruptedAutomatically()
    {
        var store = StoreAt("附近", 25.001, "candidate");
        var wifi = new FakeWifi { HasInternet = true };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), new Clock());
        var location = new FakeLocation();

        Assert.False((await connector.AutoConnectAsync(location, [store]))?.OnOtherWifi);
        Assert.Equal(WifiStatus.Idle, (await connector.ConnectAsync(store)).Status);
        Assert.Equal(0, wifi.Scans);
        Assert.Empty(wifi.Tried);

        // Kept on another Wi-Fi: the tray stops polling until Windows reports a network change.
        wifi.Current = new WifiConnection("OtherWiFi", Bssid);
        Assert.True((await connector.AutoConnectAsync(location, [store]))?.OnOtherWifi);
        wifi.HasInternet = false;
        Assert.True((await connector.AutoConnectAsync(location, [store]))?.OnOtherWifi);
        Assert.Equal(WifiStatus.Idle, (await connector.AutoConnectAsync(location, [store]))?.Status);
        Assert.Equal(0, wifi.Scans);
    }

    [Fact]
    public async Task NewWifiConnectionDuringLocationLookupIsNotInterrupted()
    {
        var store = StoreAt("附近", 25.001, "candidate");
        var wifi = new FakeWifi();
        var location = new FakeLocation
        {
            Result = new LocationResult(Fix(start), null),
            OnGet = () => wifi.Current = new WifiConnection("OtherWiFi", Bssid)
        };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), new Clock());

        var result = await connector.AutoConnectAsync(location, [store]);

        Assert.Equal(WifiStatus.Idle, result?.Status);
        Assert.Empty(wifi.Tried);
        Assert.Equal(0, wifi.Restores);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewLouisaConnectionDuringLocationLookupIsNotRolledBack(bool nearbyCandidateIsDuplicate)
    {
        var store = StoreAt("已學習", nearbyCandidateIsDuplicate ? 25.001 : 24, "candidate");
        var wifi = new FakeWifi();
        var learned = new MemoryLearned();
        learned.Remember([Bssid], store.Name, 0);
        var location = new FakeLocation
        {
            Result = new LocationResult(Fix(start), null),
            OnGet = () => wifi.Current = new WifiConnection("LouisaCoffee", Bssid)
        };
        var connector = new Connector(wifi, learned, new MemorySecrets(), new Clock());

        var result = await connector.AutoConnectAsync(location, [store]);

        Assert.Equal(WifiStatus.Connected, result?.Status);
        Assert.Null(result?.StoreName);
        Assert.Contains("尚未辨識門市", result?.Message);
        Assert.Single(wifi.Tried);
        Assert.Equal(0, wifi.Restores);
    }

    [Fact]
    public async Task RestoreFailurePreservesTheConnectionResultAndLogsOnlySafeDetails()
    {
        var wifi = new FakeWifi { RestoreError = new InvalidOperationException("private profile data") };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), new Clock());
        var trace = new List<string>();
        connector.Trace += trace.Add;
        var store = StoreAt("附近", 25, "wrong");

        var result = await connector.AutoConnectAsync(null, [store], [store]);

        Assert.Equal(WifiStatus.Failed, result?.Status);
        Assert.True(result?.Snoozed);
        Assert.Equal(Suggestion.PickStore, result?.Suggest);
        Assert.Equal(1, wifi.Restores);
        Assert.Contains(trace, line => line.Contains("無法還原 Wi-Fi 設定"));
        Assert.DoesNotContain(trace, line => line.Contains("private profile data"));
    }

    [Fact]
    public async Task RestoreFailureDoesNotReplaceTheOriginalException()
    {
        var failure = new TimeoutException();
        var wifi = new FakeWifi
        {
            ConnectHandler = (_, _) => throw failure,
            RestoreError = new InvalidOperationException()
        };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets());

        Assert.Same(failure, await Assert.ThrowsAsync<TimeoutException>(() =>
            connector.ConnectAsync(StoreAt("附近", 25, "candidate"))));
        Assert.Equal(1, wifi.Restores);
    }

    [Fact]
    public async Task JoiningADifferentStoreNetworkRestoresTheFailedProfile()
    {
        var wifi = new FakeWifi();
        wifi.ConnectHandler = (_, _) =>
        {
            wifi.Current = new WifiConnection("Louisa", Bssid);
            return Task.FromResult(false);
        };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets());

        var result = await connector.ConnectAsync(StoreAt("附近", 25, "candidate"));

        Assert.Equal(WifiResult.Unrecognized("Louisa"), result);
        Assert.Equal("LouisaCoffee", wifi.RestoredSsid);
    }

    [Fact]
    public async Task CancellationAfterWindowsConnectsDoesNotRestoreOverTheActiveConnection()
    {
        using var cancellation = new CancellationTokenSource();
        var store = StoreAt("附近", 25.001, "candidate");
        var wifi = new FakeWifi();
        wifi.ConnectHandler = (_, token) =>
        {
            wifi.Current = new WifiConnection("LouisaCoffee", Bssid);
            cancellation.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(false);
        };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), new Clock());
        var reported = new List<WifiResult>();
        connector.StatusChanged += reported.Add;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            connector.ConnectAsync(store, cancellationToken: cancellation.Token));

        Assert.Equal(0, wifi.Restores);
        Assert.Contains(reported, result => result.Status == WifiStatus.Connected &&
            result.Message.Contains("尚未辨識門市"));
    }

    [Fact]
    public async Task ManualConnectionAppearingAfterFailedCandidateDoesNotTryAnotherPassword()
    {
        var store = StoreAt("附近", 25.001, "first", "second");
        var wifi = new FakeWifi();
        wifi.ConnectHandler = (_, _) =>
        {
            wifi.Current = new WifiConnection("LouisaCoffee", Bssid);
            return Task.FromResult(false);
        };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), new Clock());

        var result = await connector.ConnectAsync(store);

        Assert.Equal(WifiStatus.Connected, result.Status);
        Assert.Null(result.StoreName);
        Assert.Contains("尚未辨識門市", result.Message);
        Assert.Equal(["first"], wifi.Tried.Select(item => item.Password));
        Assert.Equal(0, wifi.Restores);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ManualConnectionCanTryWithoutBssidWhenAccessIsDenied(bool canReadBssid, bool denyScan)
    {
        var store = StoreAt("手動", 25, "unused");
        var wifi = new FakeWifi { CanReadBssid = canReadBssid, DenyScan = denyScan, SuccessPassword = "manual-password" };
        var learned = new MemoryLearned();
        var secrets = new MemorySecrets();
        var connector = new Connector(wifi, learned, secrets, new Clock());

        var result = await connector.ConnectAsync(store, "manual-password");

        Assert.Equal(WifiStatus.Connected, result.Status);
        Assert.Contains("無法記住", result.Message);
        Assert.Equal(denyScan ? 1 : 0, wifi.Scans);
        Assert.Null(Assert.Single(wifi.Tried).Bssid);
        Assert.Empty(learned.All);
        Assert.Empty(secrets.Values);
    }

    [Fact]
    public async Task FailedManualConnectionWithoutBssidExplainsThePermissionLimitation()
    {
        var store = StoreAt("手動", 25, "wrong");
        var wifi = new FakeWifi { CanReadBssid = false };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), new Clock());

        var result = await connector.ConnectAsync(store);

        Assert.Equal(WifiStatus.Failed, result.Status);
        Assert.Contains("開啟定位權限", result.Message);
        Assert.Null(Assert.Single(wifi.Tried).Bssid);
        Assert.Equal(1, wifi.Restores);
    }

    [Fact]
    public async Task AutomaticConnectionReportsDeniedWifiAccessWithoutAttemptingPasswords()
    {
        var store = StoreAt("附近", 25, "candidate");
        var wifi = new FakeWifi { CanReadBssid = false };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), new Clock());

        var result = await connector.AutoConnectAsync(new FakeLocation(), [store]);

        Assert.Equal(WifiStatus.Idle, result?.Status);
        Assert.Contains("未授權", result?.Message);
        Assert.Equal(0, wifi.Scans);
        Assert.Empty(wifi.Tried);
    }

    [Fact]
    public async Task ManualRequestCancelsAnInProgressAutomaticAttempt()
    {
        var known = StoreAt("已學習", 24, "automatic");
        var manual = StoreAt("手動", 25, "manual");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wifi = new FakeWifi
        {
            ConnectHandler = async (password, token) =>
            {
                if (password == "automatic")
                {
                    started.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }
                return password == "manual";
            }
        };
        var learned = new MemoryLearned();
        learned.Remember([Bssid], known.Name, 0);
        var connector = new Connector(wifi, learned, new MemorySecrets(), new Clock());

        var automatic = connector.AutoConnectAsync(new FakeLocation(), [known, manual]);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var manualResult = connector.ConnectAsync(manual);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => automatic);
        Assert.Equal(WifiStatus.Connected, (await manualResult).Status);
        Assert.Equal(["automatic", "manual"], wifi.Tried.Select(item => item.Password));
        Assert.Equal(1, wifi.Restores);
    }

    [Fact]
    public async Task AutomaticTriggersDoNotCancelAnInProgressManualAttempt()
    {
        var store = StoreAt("手動", 25, "manual");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wifi = new FakeWifi
        {
            ConnectHandler = async (_, token) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return false;
            }
        };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), new Clock());
        using var cancel = new CancellationTokenSource();

        var manual = connector.ConnectAsync(store, cancellationToken: cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Null(await connector.AutoConnectAsync(new FakeLocation(), [store]));
        connector.CancelAutomatic();
        Assert.False(manual.IsCompleted);

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manual);
        Assert.Equal(1, wifi.Scans);
        Assert.Equal(1, wifi.Restores);
    }

    [Fact]
    public async Task AutomaticReportsAnotherNetworkJoiningOnlyOnceItLooksStuck()
    {
        var wifi = new FakeWifi { Current = new WifiConnection("", null, Joining: true) };
        var clock = new Clock();
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), clock);
        Task<WifiResult?> Check() => connector.AutoConnectAsync(new FakeLocation(), [StoreAt("店", 25, "pw")]);

        Assert.Null((await Check())?.JoiningOther);
        clock.Now = start.AddSeconds(10);
        Assert.Equal("Wi-Fi 網路", (await Check())?.JoiningOther);
        Assert.Equal(0, wifi.Disconnects);
        Assert.Equal(0, wifi.Scans);

        // A new join after it finished starts the wait again.
        wifi.Current = null;
        await Check();
        wifi.Current = new WifiConnection("手機熱點", null, Joining: true);
        clock.Now = start.AddSeconds(20);
        Assert.Null((await Check())?.JoiningOther);
    }

    [Fact]
    public async Task ManualNearestStopsAnotherNetworkJoiningThenConnects()
    {
        var store = StoreAt("店", 25.001, "pw");
        var wifi = new FakeWifi { Current = new WifiConnection("手機熱點", null, Joining: true), SuccessPassword = "pw" };
        var location = new FakeLocation { Result = new(Fix(start), null) };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), new Clock());

        var result = await connector.ConnectNearestAsync(location, [store]);

        Assert.Equal(WifiStatus.Connected, result.Status);
        Assert.Equal(1, wifi.Disconnects);
    }

    [Fact]
    public async Task ClickingTheJoiningNotificationReplacesTheNetworkWindowsJustJoined()
    {
        var store = StoreAt("店", 25.001, "pw");
        var wifi = new FakeWifi { Current = new WifiConnection("手機熱點", null), HasInternet = true, SuccessPassword = "pw" };
        var location = new FakeLocation { Result = new(Fix(start), null) };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), new Clock());

        Assert.Equal(WifiStatus.Idle, (await connector.ConnectNearestAsync(location, [store])).Status);
        Assert.Equal(WifiStatus.Connected, (await connector.ConnectNearestAsync(location, [store], replaceOther: true)).Status);
    }

    [Fact]
    public async Task WithoutLocationAutomaticTriesRecentStoresThenSnoozes()
    {
        var recent = new[] { StoreAt("最近", 22, "r0", "r1"), StoreAt("上次", 23, "s0") };
        var wifi = new FakeWifi();
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), new Clock());

        var result = await connector.AutoConnectAsync(null, recent, recent);

        Assert.Equal(["r0", "s0", "r1"], wifi.Tried.Select(item => item.Password));
        Assert.Equal(WifiStatus.Failed, result?.Status);
        Assert.Null(await connector.AutoConnectAsync(null, recent, recent));

        var empty = await new Connector(new FakeWifi(), new MemoryLearned(), new MemorySecrets(), new Clock())
            .AutoConnectAsync(null, recent);
        Assert.Equal("還沒有最近去過的門市，請手動選店。", empty?.Message);
    }

    [Fact]
    public async Task WithLocationNearbyStoresComeBeforeRecentOnes()
    {
        var near = StoreAt("附近", 25.001, "n0");
        var recent = StoreAt("常去", 22, "r0");
        var wifi = new FakeWifi();
        var location = new FakeLocation { Result = new LocationResult(Fix(start), null) };
        var connector = new Connector(wifi, new MemoryLearned(), new MemorySecrets(), new Clock());

        await connector.AutoConnectAsync(location, [near, recent], [recent, near]);

        Assert.Equal(["n0", "r0"], wifi.Tried.Select(item => item.Password));
    }
}
