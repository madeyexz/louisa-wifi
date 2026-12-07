using System.Text.Json;

namespace LouisaWiFi.Windows.Services;

/// UseLocation off (default): auto-connect skips Windows location; visited stores are tried either way.
/// LookAlikeUntil: until then auto-connect also tries look-alike Wi-Fi names instead of only offering them.
public sealed record AppSettings(
    bool AutoConnect = true, bool OnlyKnown = false, bool UseLocation = false, DateTimeOffset? LookAlikeUntil = null);

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string path;
    private AppSettings settings;

    public SettingsStore(string? path = null)
    {
        this.path = path ?? Path.Combine(StoragePaths.Root, "settings.json");
        settings = JsonFile.Load<AppSettings>(this.path, json) ?? new AppSettings();
    }

    public bool AutoConnect => settings.AutoConnect;
    public bool OnlyKnown => settings.OnlyKnown;
    public bool UseLocation => settings.UseLocation;
    public DateTimeOffset? LookAlikeUntil => settings.LookAlikeUntil;

    public void SetAutoConnect(bool enabled) => Save(settings with { AutoConnect = enabled });
    public void SetOnlyKnown(bool enabled) => Save(settings with { OnlyKnown = enabled });
    public void SetUseLocation(bool enabled) => Save(settings with { UseLocation = enabled });
    public void SetLookAlikeUntil(DateTimeOffset? until) => Save(settings with { LookAlikeUntil = until });

    private void Save(AppSettings next)
    {
        AtomicWrite.Write(path, JsonSerializer.Serialize(next, json));
        settings = next;
    }
}
