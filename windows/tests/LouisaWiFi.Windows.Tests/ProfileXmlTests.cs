using LouisaWiFi.Windows.Platform;
using System.Xml.Linq;

namespace LouisaWiFi.Windows.Tests;

public class ProfileXmlTests
{
    [Fact]
    public void ProfileEscapesXmlAndUsesUtf8SsidHex()
    {
        var xml = ProfileXml.Build("Louisa & Coffee", "pass<&>123", autoConnect: true);
        var document = System.Xml.Linq.XDocument.Parse(xml);
        XNamespace ns = "http://www.microsoft.com/networking/WLAN/profile/v1";

        Assert.Equal("4C6F75697361202620436F66666565", (string?)document.Root!.Element(ns + "SSIDConfig")!
            .Element(ns + "SSID")!.Element(ns + "hex"));
        Assert.Equal("pass<&>123", (string?)document.Descendants(ns + "keyMaterial").Single());
        Assert.Equal("auto", (string?)document.Root.Element(ns + "connectionMode"));
        Assert.Equal("WPA2PSK", (string?)document.Descendants(ns + "authentication").Single());
    }

    [Fact]
    public void Wpa3OnlyNetworkGetsSaeProfile()
    {
        var document = XDocument.Parse(ProfileXml.Build("LOUISA COFFEE2", "12345678", autoConnect: false, wpa3: true));
        XNamespace ns = "http://www.microsoft.com/networking/WLAN/profile/v1";

        Assert.Equal("WPA3SAE", (string?)document.Descendants(ns + "authentication").Single());
        Assert.Equal("AES", (string?)document.Descendants(ns + "encryption").Single());
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("1234567890123456789012345678901234567890123456789012345678901234")]
    public void RejectsInvalidWpaPassphraseLengths(string password) =>
        Assert.Throws<ArgumentException>(() => ProfileXml.Build("LouisaCoffee", password, autoConnect: false));
}
