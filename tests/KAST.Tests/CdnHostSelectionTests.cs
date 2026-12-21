using KAST.Infrastructure.Steam;

namespace KAST.Tests;

public class CdnHostSelectionTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NormalizeCdnHost_Blank_MeansAutomatic(string? host)
    {
        Assert.Null(SteamClientService.NormalizeCdnHost(host));
    }

    [Theory]
    [InlineData("cache1-fra1.steamcontent.com", "cache1-fra1.steamcontent.com")]
    [InlineData("  Cache1-FRA1.SteamContent.com ", "cache1-fra1.steamcontent.com")]
    [InlineData("203.0.113.10", "203.0.113.10")]
    public void NormalizeCdnHost_AcceptsHostNamesAndIPv4(string host, string expected)
    {
        Assert.Equal(expected, SteamClientService.NormalizeCdnHost(host));
    }

    [Theory]
    [InlineData("https://cache1.steamcontent.com")]
    [InlineData("cache1.steamcontent.com:8080")]
    [InlineData("cache1.steamcontent.com/depot")]
    [InlineData("__custom__")]
    [InlineData("bad host")]
    public void NormalizeCdnHost_RejectsAnythingButABareHost(string host)
    {
        Assert.Throws<ArgumentException>(() => SteamClientService.NormalizeCdnHost(host));
    }
}
