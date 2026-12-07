using System.Diagnostics.CodeAnalysis;

namespace LouisaWiFi.Windows.Models;

/// Which SSIDs count as Louisa store Wi-Fi. Self-contained so app/Sources/Joiner.swift
/// (exact "LouisaCoffee" today) can adopt the same rule upstream.
public static class LouisaNetwork
{
    /// Profile name used when the SSID can't be read (no location permission).
    public const string DefaultSsid = "LouisaCoffee";

    /// The common store names, tried automatically. Exact and case-sensitive.
    public static bool IsStandard([NotNullWhen(true)] string? ssid) => ssid is "LouisaCoffee" or "Louisa" or "Louisa Coffee";

    /// Any name that looks like Louisa (e.g. "LouisaCoffee879", "Louisa-Guest"); unusual ones are only tried
    /// when the user asks, since e.g. "louisacoffee" has been seen as an unrelated WPA3 network.
    public static bool IsLouisa([NotNullWhen(true)] string? ssid) =>
        ssid is not null && (ssid.Contains("louisa", StringComparison.OrdinalIgnoreCase) || ssid.Contains("路易莎", StringComparison.Ordinal));
}
