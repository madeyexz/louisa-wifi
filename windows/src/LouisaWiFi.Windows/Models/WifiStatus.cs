namespace LouisaWiFi.Windows.Models;

public enum WifiStatus
{
    Idle,
    Connecting,
    Connected,
    Failed
}

/// What clicking the result's notification does.
public enum Suggestion
{
    None,
    /// Open the store search, e.g. after every password failed.
    PickStore,
    /// Try the nearby networks whose names only look like Louisa.
    TryLookAlike,
    /// On Louisa Wi-Fi but the base station is unknown: the store the user picks is remembered for it.
    IdentifyStore
}

public sealed record WifiResult(WifiStatus Status, string Message, string? StoreName = null)
{
    /// Auto-connect now skips this base station for 10 minutes (like macOS); a user action retries at once.
    public bool Snoozed { get; init; }
    /// Windows is still joining this other network; auto-connect leaves it unless the user asks to switch.
    public string? JoiningOther { get; init; }
    public Suggestion Suggest { get; init; }
    /// Kept on another Wi-Fi: nothing to do until Windows reports a network change.
    public bool OnOtherWifi { get; init; }

    public const string NoLouisaMessage = "附近找不到路易莎 Wi-Fi。";

    public static WifiResult Idle(string message) => new(WifiStatus.Idle, message);
    public static WifiResult KeepOther() => Idle("目前已連線，保留現有 Wi-Fi。") with { OnOtherWifi = true };
    /// onWifi: the internet link is another Wi-Fi rather than e.g. Ethernet.
    public static WifiResult KeepInternet(bool onWifi) => Idle("目前已可上網，保留現有連線。") with { OnOtherWifi = onWifi };
    public static WifiResult NoLouisa() => Idle(NoLouisaMessage) with { Suggest = Suggestion.PickStore };
    public static WifiResult LookAlike(IEnumerable<string> names) =>
        Idle($"附近有 {string.Join("、", names)}，可能是路易莎 Wi-Fi。") with { Suggest = Suggestion.TryLookAlike };
    /// JoiningOther is set only once the join looks stuck, so a normal join raises no notification.
    public static WifiResult Joining(string name, bool stuck) =>
        new(WifiStatus.Idle, $"Windows 正在連線 {name}…") { JoiningOther = stuck ? name : null };
    public static WifiResult Connecting(string store) => new(WifiStatus.Connecting, $"連線中：{store}…", store);
    public static WifiResult Connected(string store) => new(WifiStatus.Connected, $"已連上：{store}", store);
    /// Without the base station (no Wi-Fi permission) there is nothing to remember, so no store is offered.
    public static WifiResult Unrecognized(string ssid, bool identifiable = true) =>
        new WifiResult(WifiStatus.Connected, $"已連上 {ssid}，尚未辨識門市。")
            with { Suggest = identifiable ? Suggestion.IdentifyStore : Suggestion.None };
    public static WifiResult Failed(string message) => new(WifiStatus.Failed, message);
}
