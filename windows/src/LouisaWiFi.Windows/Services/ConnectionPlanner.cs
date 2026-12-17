using LouisaWiFi.Windows.Models;
using LouisaWiFi.Windows.Platform;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;

namespace LouisaWiFi.Windows.Services;

public sealed record PasswordCandidate(string Password, int? PasswordIndex);
public sealed record StorePasswordCandidate(Store Store, PasswordCandidate Candidate);

public enum NetworkTier
{
    /// LouisaCoffee, Louisa, Louisa Coffee.
    Standard,
    /// Base stations joined before, whatever their name (e.g. a store's own SSID).
    Learned,
    /// Names that only look like Louisa; tried only when the user asks.
    LookAlike
}

/// The access points of the tier to try, strongest first; every password goes to the strongest one's SSID.
public sealed record WifiTarget(NetworkTier Tier, WifiScan Scan);

public static class ConnectionPlanner
{
    /// The first tier with any access point nearby, or null when nothing looks like Louisa.
    public static WifiTarget? Target(WifiScan scan, IReadOnlyDictionary<string, LearnedEntry> learned)
    {
        foreach (var (tier, match) in new (NetworkTier, Func<WifiAccessPoint, bool>)[]
        {
            (NetworkTier.Standard, p => LouisaNetwork.IsStandard(p.Ssid)),
            (NetworkTier.Learned, p => learned.ContainsKey(LearnedStore.Normalize(p.Bssid))),
            (NetworkTier.LookAlike, p => LouisaNetwork.IsLouisa(p.Ssid))
        })
        {
            var points = scan.AccessPoints.Where(match).OrderByDescending(p => p.Rssi).ToList();
            if (points.Count > 0) return new WifiTarget(tier, new WifiScan(points));
        }
        return null;
    }

    public static IReadOnlyList<PasswordCandidate> Plan(
        Store store,
        WifiScan scan,
        IReadOnlyDictionary<string, LearnedEntry> learned,
        ISecretStore secrets,
        string? explicitPassword = null)
    {
        if (explicitPassword is not null) return [new PasswordCandidate(explicitPassword, null)];

        var candidates = new List<PasswordCandidate>();
        foreach (var point in scan.AccessPoints)
        {
            if (!learned.TryGetValue(LearnedStore.Normalize(point.Bssid), out var entry) ||
                entry.StoreName != store.Name) continue;

            if (entry.PasswordIndex is int index && index >= 0 && index < store.Passwords.Count)
                candidates.Add(new PasswordCandidate(store.Passwords[index], index));
            else if (secrets.Get(point.Bssid) is { } password)
                candidates.Add(new PasswordCandidate(password, null));
        }

        for (var i = 0; i < store.Passwords.Count; i++)
            candidates.Add(new PasswordCandidate(store.Passwords[i], i));

        var seen = new HashSet<string>(StringComparer.Ordinal);
        return candidates.Where(c => seen.Add(c.Password)).ToList();
    }

    public static IReadOnlyList<StorePasswordCandidate> Learned(
        WifiScan scan,
        IReadOnlyList<Store> stores,
        IReadOnlyDictionary<string, LearnedEntry> learned,
        ISecretStore secrets)
    {
        var candidates = new List<StorePasswordCandidate>();
        foreach (var point in scan.AccessPoints)
        {
            if (!learned.TryGetValue(LearnedStore.Normalize(point.Bssid), out var entry)) continue;
            var store = Stores.Named(entry.StoreName, stores);
            if (store is null) continue;

            if (entry.PasswordIndex is int index && index >= 0 && index < store.Passwords.Count)
                candidates.Add(new StorePasswordCandidate(store, new PasswordCandidate(store.Passwords[index], index)));
            else if (entry.PasswordIndex is null && secrets.Get(point.Bssid) is { } password)
                candidates.Add(new StorePasswordCandidate(store, new PasswordCandidate(password, null)));
            else
                // Store picked while already connected: its password is unknown, so try all of the store's.
                candidates.AddRange(store.Passwords.Select((p, i) => new StorePasswordCandidate(store, new PasswordCandidate(p, i))));
        }
        return candidates;
    }

    public static IReadOnlyList<StorePasswordCandidate> Nearby(LocationFix location, IReadOnlyList<Store> stores) =>
        Interleave(Stores.Nearest(location.Latitude, location.Longitude, 3, stores)
            .Where(item => item.Meters < 5000)
            .Select(item => item.Store)
            .ToList());

    /// Every store's first password, then every second one, and so on; duplicates are skipped when tried.
    public static IReadOnlyList<StorePasswordCandidate> Interleave(IReadOnlyList<Store> stores)
    {
        var candidates = new List<StorePasswordCandidate>();
        var maxPasswords = stores.Count == 0 ? 0 : stores.Max(store => store.Passwords.Count);
        for (var index = 0; index < maxPasswords; index++)
            foreach (var store in stores.Where(store => index < store.Passwords.Count))
                candidates.Add(new StorePasswordCandidate(store, new PasswordCandidate(store.Passwords[index], index)));
        return candidates;
    }
}

public sealed class Connector
{
    private readonly IWifi wifi;
    private readonly ILearnedStore learned;
    private readonly ISecretStore secrets;
    private readonly TimeProvider clock;
    private readonly SemaphoreSlim serial = new(1, 1);
    private readonly object gate = new();
    private readonly Dictionary<string, DateTimeOffset> snoozed = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? active;
    private bool activeAutomatic;
    /// The run the user paused; checked against each run so a later run never takes it over.
    private CancellationTokenSource? pausedRun;
    /// Set while the work holds `serial`: the base station being tried, to snooze if the run is paused.
    private string? attemptKey;
    /// A pause before any base station was chosen (e.g. mid-scan) holds back all auto-connect instead.
    private DateTimeOffset automaticPausedUntil = DateTimeOffset.MinValue;
    private DateTimeOffset quietUntil = DateTimeOffset.MinValue;
    private DateTimeOffset nextScan;
    private DateTimeOffset? joiningSince;

    internal bool WaitingToRescan => clock.GetUtcNow() < nextScan;

    public Connector(IWifi wifi, ILearnedStore learned, ISecretStore secrets, TimeProvider? clock = null)
    {
        this.wifi = wifi;
        this.learned = learned;
        this.secrets = secrets;
        this.clock = clock ?? TimeProvider.System;
    }

    public event Action<WifiResult>? StatusChanged;
    /// Decision details for the log: store names and counts only, never passwords, BSSIDs or coordinates.
    public event Action<string>? Trace;

    /// ssid: a network the user named for this store (e.g. one with an unusual name); null picks one by NetworkTier.
    public async Task<WifiResult> ConnectAsync(
        Store store, string? password = null, string? ssid = null, CancellationToken cancellationToken = default)
    {
        return await RunAsync(false, async token => await ConnectCoreAsync(store, password, ssid, token), cancellationToken)
            ?? throw new InvalidOperationException("手動連線未執行。");
    }

    /// location null: don't use Windows location; recent: stores to try after learned (and nearby) ones;
    /// tryLookAlike: the user allowed look-alike names for a while, so they are tried instead of only offered.
    public Task<WifiResult?> AutoConnectAsync(
        ILocationProvider? location,
        IReadOnlyList<Store> stores,
        IReadOnlyList<Store>? recent = null,
        bool tryLookAlike = false,
        CancellationToken cancellationToken = default) =>
        RunAsync(true, token => AutoConnectCoreAsync(location, stores, recent, manual: false, token, tryLookAlike: tryLookAlike),
            cancellationToken);

    /// Menu/CLI "nearest store": same search as auto-connect, but a user action, so it ignores snoozes and the switch,
    /// also tries look-alike names, and interrupts another network Windows is still joining. replaceOther (the user
    /// clicked the "joining" notification) also leaves a Wi-Fi network Windows finished joining meanwhile.
    public async Task<WifiResult> ConnectNearestAsync(
        ILocationProvider? location,
        IReadOnlyList<Store> stores,
        IReadOnlyList<Store>? recent = null,
        bool replaceOther = false,
        CancellationToken cancellationToken = default) =>
        await RunAsync(false, token => AutoConnectCoreAsync(location, stores, recent, manual: true, token, replaceOther), cancellationToken)
            ?? throw new InvalidOperationException("手動連線未執行。");

    /// Store names that have worked here before (learned base stations).
    public IReadOnlySet<string> KnownStores() =>
        learned.All.Values.Select(entry => entry.StoreName).ToHashSet(StringComparer.Ordinal);

    /// Learned store for the Louisa network we're on; "" when on Louisa Wi-Fi but unknown; null otherwise.
    public string? CurrentStore()
    {
        var current = wifi.Current;
        if (!OnLouisa(current)) return null;
        return current.Bssid is not null && learned.All.TryGetValue(LearnedStore.Normalize(current.Bssid), out var entry)
            ? entry.StoreName
            : "";
    }

    /// A similar name alone is only a scan suggestion, not evidence of a store visit.
    private bool OnLouisa([NotNullWhen(true)] WifiConnection? current) =>
        current is { Joining: false } &&
        (LouisaNetwork.IsStandard(current.Ssid) ||
         current.Bssid is not null && learned.All.ContainsKey(LearnedStore.Normalize(current.Bssid)));

    public const string NotConnected = "未連上路易莎 Wi-Fi。";

    /// For the menu, like macOS currentStatus().orFailure(previous): the live Louisa link wins;
    /// otherwise a failure or note stays, but a "connected"/"connecting" left from earlier does not.
    public WifiResult CurrentStatus(WifiResult? previous)
    {
        var current = wifi.Current;
        if (OnLouisa(current)) return LouisaStatus(current);
        return previous is { Status: WifiStatus.Failed or WifiStatus.Idle } ? previous : WifiResult.Idle(NotConnected);
    }

    public void CancelAutomatic()
    {
        lock (gate)
        {
            if (activeAutomatic) active?.Cancel();
        }
    }

    /// The user stops the running attempt (automatic or manual); auto-connect then leaves its base station alone
    /// for 10 minutes, like a failed one, or waits 10 minutes altogether if none was chosen yet (e.g. mid-scan).
    /// Returns false when nothing was running.
    public bool PauseAttempt()
    {
        lock (gate)
        {
            if (active is null) return false;
            pausedRun = active;
            active.Cancel();
            return true;
        }
    }

    public async Task CancelAndWaitAsync()
    {
        lock (gate) active?.Cancel();
        await serial.WaitAsync();
        serial.Release();
    }

    private async Task<WifiResult?> RunAsync(
        bool automatic,
        Func<CancellationToken, Task<WifiResult?>> work,
        CancellationToken cancellationToken)
    {
        CancellationTokenSource current;
        lock (gate)
        {
            if (automatic && active is not null) return null;
            if (!automatic) active?.Cancel();
            current = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            active = current;
            activeAutomatic = automatic;
        }

        string? key = null;
        var heldBack = false;
        try
        {
            await serial.WaitAsync(current.Token);
            try { return await work(current.Token); }
            finally
            {
                key = attemptKey;
                attemptKey = null;
                if (key is not null && Paused(current))
                {
                    snoozed[key] = clock.GetUtcNow().AddMinutes(10);
                    Trace?.Invoke("已暫停這次嘗試，10 分鐘內不自動重試此基地台。");
                }
                serial.Release();
            }
        }
        finally
        {
            lock (gate)
            {
                if (ReferenceEquals(active, current))
                {
                    active = null;
                    activeAutomatic = false;
                }
                if (ReferenceEquals(pausedRun, current))
                {
                    pausedRun = null;
                    if (key is null)
                    {
                        automaticPausedUntil = clock.GetUtcNow().AddMinutes(10);
                        heldBack = true;
                    }
                }
            }
            if (heldBack) Trace?.Invoke("已暫停這次嘗試，10 分鐘內不自動連線。");
            current.Dispose();
        }
    }

    private bool Paused(CancellationTokenSource run)
    {
        lock (gate) return ReferenceEquals(pausedRun, run);
    }

    private async Task<WifiResult> ConnectCoreAsync(Store store, string? password, string? ssid, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var current = wifi.Current;
        if (OnLouisa(current))
            return current.Bssid is { } bssid && !learned.All.ContainsKey(LearnedStore.Normalize(bssid))
                ? Identify(store, bssid)
                : CurrentLouisa(current);
        // Like macOS: choosing a store leaves another Wi-Fi (e.g. a hotspot); only keep a non-Wi-Fi internet link.
        if (current is null && wifi.HasInternet)
            return Report(WifiResult.KeepInternet(onWifi: false));
        // A join in progress can make the scan fail; the user chose a store, so stop it first.
        if (current is { Joining: true }) StopJoining(current);

        WifiScan? scan = null;
        if (wifi.CanReadBssid)
        {
            try { scan = await wifi.ScanAsync(cancellationToken); }
            catch (UnauthorizedAccessException) { }
        }
        if (scan is not null)
        {
            scan = ssid is null
                ? ConnectionPlanner.Target(scan, learned.All)?.Scan
                : new WifiScan(scan.AccessPoints.Where(p => p.Ssid == ssid).ToList()) is { AccessPoints.Count: > 0 } named ? named : null;
            if (scan is null)
                return Report(WifiResult.Failed(ssid is null ? WifiResult.NoLouisaMessage : $"附近找不到 {ssid}。")
                    with { Suggest = Suggestion.PickStore });
        }

        var candidates = ConnectionPlanner.Plan(store, scan ?? new WifiScan([]), learned.All, secrets, password)
            .Select(candidate => new StorePasswordCandidate(store, candidate));
        if (!candidates.Any())
            return Report(WifiResult.Failed("沒有可用的密碼，請輸入店內公告的 Wi-Fi 密碼。"));

        var attempt = new Attempt(scan, automatic: false, ssid);
        if (scan is not null) attemptKey = LearnedStore.Normalize(scan.AccessPoints[0].Bssid);
        try
        {
            var result = await TryCandidatesAsync(candidates, attempt, cancellationToken);
            if (result is not null) return result;
            result = ExistingConnection(attempt);
            if (result is not null) return result;
            if (scan is null)
                return Report(WifiResult.Failed($"無法在未讀取基地台資訊的情況下連上{store.Name}，請確認密碼或開啟定位權限。"));
            return Report(WifiResult.Failed(password is null
                ? $"無法連上{store.Name}，請確認門市與密碼。"
                : $"密碼無法連上{store.Name}，請確認店內公告的密碼。") with { Suggest = Suggestion.PickStore });
        }
        finally
        {
            FinishAttempt(attempt);
        }
    }

    private async Task<WifiResult?> AutoConnectCoreAsync(
        ILocationProvider? location,
        IReadOnlyList<Store> stores,
        IReadOnlyList<Store>? recent,
        bool manual,
        CancellationToken cancellationToken,
        bool replaceOther = false,
        bool tryLookAlike = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = clock.GetUtcNow();
        if (manual)
        {
            snoozed.Clear();
            lock (gate) automaticPausedUntil = DateTimeOffset.MinValue;
        }
        else if (now < quietUntil) return null;
        else
        {
            bool held;
            lock (gate) held = now < automaticPausedUntil;
            if (held) return null;
        }
        var current = wifi.Current;
        if (manual || current is not null) nextScan = DateTimeOffset.MinValue;
        if (current is not { Joining: true }) joiningSince = null;
        if (OnLouisa(current))
            return CurrentLouisa(current);
        var leaveOther = manual && replaceOther;
        if (wifi.HasInternet && !(leaveOther && current is not null))
            return Report(WifiResult.KeepInternet(onWifi: current is { Joining: false }));
        if (current is { Joining: true })
        {
            // Never interrupt on our own: the user may be joining a hotspot on purpose.
            if (!manual) return JoiningResult(current);
            StopJoining(current);
            // Windows may rejoin it on its own while we scan; the user asked for Louisa instead.
            leaveOther = true;
        }
        else if (current is not null && !leaveOther)
            return Report(WifiResult.KeepOther());
        if (WaitingToRescan) return null;
        if (!wifi.CanReadBssid)
            return Report(WifiResult.Idle("Windows 未授權 Wi-Fi 定位資訊，請開啟定位設定或手動選店。"));

        WifiScan all;
        try { all = await wifi.ScanAsync(cancellationToken); }
        catch (UnauthorizedAccessException)
        {
            return Report(WifiResult.Idle("Windows 未授權 Wi-Fi 定位資訊，請開啟定位設定或手動選店。"));
        }
        if (ConnectionPlanner.Target(all, learned.All) is not { } target)
        {
            nextScan = clock.GetUtcNow().AddMinutes(1);
            return Report(WifiResult.NoLouisa());
        }
        var scan = target.Scan;
        var names = scan.AccessPoints.Select(p => p.Ssid).Distinct().ToList();
        if (target.Tier == NetworkTier.LookAlike && !manual && !tryLookAlike)
        {
            Trace?.Invoke($"附近只有名稱像路易莎的 Wi-Fi，等使用者決定：{string.Join("、", names)}");
            return Report(WifiResult.LookAlike(names));
        }

        var key = LearnedStore.Normalize(scan.AccessPoints[0].Bssid);
        foreach (var expired in snoozed.Where(item => item.Value <= now).Select(item => item.Key).ToList())
            snoozed.Remove(expired);
        if (snoozed.TryGetValue(key, out var until) && until > now)
        {
            Trace?.Invoke("此基地台先前自動連線失敗，暫停嘗試中。");
            return null;
        }
        Trace?.Invoke($"掃描到 {scan.AccessPoints.Count} 個{TierName(target.Tier)}基地台：{string.Join("、", names)}");

        var attempt = new Attempt(scan, automatic: !leaveOther);
        attemptKey = key;
        try
        {
            var known = ConnectionPlanner.Learned(scan, stores, learned.All, secrets);
            var result = await TryCandidatesAsync(known, attempt, cancellationToken);
            if (result is not null) return result;

            if (target.Tier == NetworkTier.Learned)
            {
                // A store's own network name: only that store's passwords, never nearby or recent ones.
                result = await TryCandidatesAsync(
                    ConnectionPlanner.Interleave(known.Select(c => c.Store).Distinct().ToList()), attempt, cancellationToken)
                    ?? ExistingConnection(attempt);
                return result ?? Snooze(key, "自動連線失敗，請手動選擇門市。");
            }

            string? unusable = null;
            if (location is null)
                unusable = "未使用定位";
            else
            {
                var position = await location.GetLocationAsync(cancellationToken);
                if (position.Fix is { } fix && fix.IsUsable(clock.GetUtcNow()))
                {
                    var nearby = ConnectionPlanner.Nearby(fix, stores);
                    Trace?.Invoke($"定位可用，5 公里內 {nearby.Select(c => c.Store.Name).Distinct().Count()} 家門市");
                    if (nearby.Count == 0) unusable = "5 公里內找不到路易莎門市，請手動選店。";
                    result = await TryCandidatesAsync(nearby, attempt, cancellationToken);
                    if (result is not null) return result;
                }
                else
                {
                    unusable = position.UnavailableReason ?? (position.Fix is null
                        ? "無法辨識門市，請手動選店。"
                        : "定位已過期或誤差達 500 公尺以上，請手動選店。");
                    Trace?.Invoke($"定位不可用：{unusable}");
                }
            }

            if (recent is { Count: > 0 })
            {
                Trace?.Invoke($"改試去過的門市（最近、最常去）：{string.Join("、", recent.Select(store => store.Name))}");
                result = await TryCandidatesAsync(ConnectionPlanner.Interleave(recent), attempt, cancellationToken);
                if (result is not null) return result;
            }
            else if (location is null)
                Trace?.Invoke("未使用定位，也沒有最近去過的門市");

            result = ExistingConnection(attempt);
            if (result is not null) return result;
            // Like macOS runAuto: nothing to try also notifies and snoozes this base station.
            if (attempt.Tried.Count == 0)
                return Snooze(key, location is null ? "還沒有最近去過的門市，請手動選店。" : unusable ?? "無法辨識門市，請手動選店。");

            return Snooze(key, "自動連線失敗，請手動選擇門市。");
        }
        finally
        {
            FinishAttempt(attempt);
        }
    }

    private async Task<WifiResult?> TryCandidatesAsync(
        IEnumerable<StorePasswordCandidate> candidates,
        Attempt attempt,
        CancellationToken cancellationToken)
    {
        foreach (var choice in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var existing = ExistingConnection(attempt);
            if (existing is not null) return existing;
            if (!attempt.Tried.Add(choice.Candidate.Password)) continue;

            if (!attempt.ProfileCaptured)
            {
                attempt.OriginalProfile = wifi.CaptureLouisaProfile(attempt.Ssid);
                attempt.ProfileCaptured = true;
            }
            Report(WifiResult.Connecting(choice.Store.Name));
            bool connected;
            try
            {
                connected = await wifi.ConnectAsync(
                    attempt.Ssid, choice.Candidate.Password, attempt.Scan?.AccessPoints[0].Bssid, cancellationToken);
            }
            finally
            {
                quietUntil = clock.GetUtcNow().AddSeconds(15);
            }
            Trace?.Invoke($"嘗試 {choice.Store.Name}（{attempt.Ssid}，" +
                (choice.Candidate.PasswordIndex is { } index ? $"第 {index + 1} 組密碼" : "自訂密碼") +
                $"）：{(connected ? "成功" : "失敗")}");
            if (!connected) continue;

            attempt.Connected = true;
            if (attempt.Scan is null)
                return Report(new WifiResult(
                    WifiStatus.Connected,
                    $"已連上{choice.Store.Name}，但未取得基地台資訊，無法記住門市。",
                    choice.Store.Name));

            // Only the network we joined: a different Louisa SSID nearby may be another store.
            var bssids = attempt.Scan.AccessPoints.Where(p => p.Ssid == attempt.Ssid && p.Rssi > -75).Select(p => p.Bssid)
                .Append(wifi.Current?.Bssid ?? attempt.Scan.AccessPoints[0].Bssid)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            try
            {
                if (choice.Candidate.PasswordIndex is null)
                    foreach (var bssid in bssids) secrets.Set(bssid, choice.Candidate.Password);
                learned.Remember(bssids, choice.Store.Name, choice.Candidate.PasswordIndex);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
            {
                return Report(new WifiResult(
                    WifiStatus.Connected,
                    $"已連上{choice.Store.Name}，但無法記住門市資訊：{error.Message}",
                    choice.Store.Name));
            }
            return Report(WifiResult.Connected(choice.Store.Name));
        }
        return null;
    }

    private static string TierName(NetworkTier tier) => tier switch
    {
        NetworkTier.Standard => "路易莎",
        NetworkTier.Learned => "曾連過的",
        _ => "名稱像路易莎的"
    };

    private WifiResult JoiningResult(WifiConnection joining)
    {
        var now = clock.GetUtcNow();
        joiningSince ??= now;
        // A normal join takes a few seconds; checks run on network changes and every 15 s.
        return Report(WifiResult.Joining(joining.Name, stuck: now - joiningSince >= TimeSpan.FromSeconds(10)));
    }

    private void StopJoining(WifiConnection joining)
    {
        Trace?.Invoke($"中斷 Windows 正在連線的 {joining.Name}，改連路易莎 Wi-Fi。");
        wifi.Disconnect();
    }

    private WifiResult? ExistingConnection(Attempt attempt)
    {
        if (wifi.Current is { } current)
        {
            if (OnLouisa(current))
                return ConnectedDuringAttempt(attempt, current);
            // Our own join (Windows can't name the SSID while associating) is not the user joining another network.
            if (current.Joining && attempt.ProfileCaptured && (current.Ssid.Length == 0 || current.Ssid == attempt.Ssid))
                return null;
            // Never overwrite the active profile just because its name looks like Louisa.
            if (attempt.Automatic || current.Ssid == attempt.Ssid)
                return current.Joining ? JoiningResult(current) : Report(WifiResult.KeepOther());
            return null;
        }
        return wifi.HasInternet ? Report(WifiResult.KeepInternet(onWifi: false)) : null;
    }

    private WifiResult ConnectedDuringAttempt(Attempt attempt, WifiConnection current)
    {
        if (!attempt.ProfileCaptured || current.Ssid != attempt.Ssid) return CurrentLouisa(current);
        attempt.Connected = true;
        // Windows joined by itself mid-attempt, so the store behind this link is unknown.
        return Report(WifiResult.Unrecognized(current.Ssid, current.Bssid is not null));
    }

    private void FinishAttempt(Attempt attempt)
    {
        if (!attempt.ProfileCaptured || attempt.Connected) return;
        try
        {
            if (wifi.Current is { Joining: false } current && current.Ssid == attempt.Ssid)
            {
                // A manual or opt-in join can finish before cancellation, even for an unlearned SSID.
                if (OnLouisa(current)) ConnectedDuringAttempt(attempt, current);
                return;
            }
            wifi.RestoreLouisaProfile(attempt.Ssid, attempt.OriginalProfile);
        }
        catch (Exception error)
        {
            // Cleanup must not replace the connection result or cancellation. Never log profile XML.
            Trace?.Invoke($"無法還原 Wi-Fi 設定：{error.GetType().Name}（0x{error.HResult:X8}）");
        }
    }

    /// Already on an unknown Louisa base station: the user says which store it is, so remember it without reconnecting.
    /// The password used is unknown; Learned then tries all of this store's passwords.
    private WifiResult Identify(Store store, string bssid)
    {
        try { learned.Remember([bssid], store.Name, null); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return Report(new WifiResult(WifiStatus.Connected, $"無法記住門市資訊：{error.Message}"));
        }
        Trace?.Invoke($"已將目前的基地台記為 {store.Name}");
        return Report(WifiResult.Connected(store.Name));
    }

    private WifiResult CurrentLouisa(WifiConnection current) => Report(LouisaStatus(current));

    private WifiResult LouisaStatus(WifiConnection current) =>
        current.Bssid is not null &&
        learned.All.TryGetValue(LearnedStore.Normalize(current.Bssid), out var existing)
            ? WifiResult.Connected(existing.StoreName)
            : WifiResult.Unrecognized(current.Ssid, current.Bssid is not null);

    private sealed class Attempt(WifiScan? scan, bool automatic, string? ssid = null)
    {
        public WifiScan? Scan { get; } = scan;
        /// The strongest target SSID (or the one the user named); every candidate password is tried on this one network.
        public string Ssid { get; } = ssid ?? scan?.AccessPoints.FirstOrDefault()?.Ssid ?? LouisaNetwork.DefaultSsid;
        public bool Automatic { get; } = automatic;
        public HashSet<string> Tried { get; } = new(StringComparer.Ordinal);
        public WifiProfileBackup? OriginalProfile { get; set; }
        public bool ProfileCaptured { get; set; }
        public bool Connected { get; set; }
    }

    private WifiResult Report(WifiResult result)
    {
        StatusChanged?.Invoke(result);
        return result;
    }

    private WifiResult Snooze(string key, string message)
    {
        snoozed[key] = clock.GetUtcNow().AddMinutes(10);
        return Report(WifiResult.Failed(message) with { Snoozed = true, Suggest = Suggestion.PickStore });
    }
}
