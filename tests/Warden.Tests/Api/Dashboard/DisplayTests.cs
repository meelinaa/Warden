using Microsoft.Extensions.Time.Testing;
using Warden.Api.Dashboard;
using Warden.Application.Configuration;

namespace Warden.Tests.Api.Dashboard;

public class DisplayTests
{
    // [B]OUNDARY: The unit changes at a minute, an hour and two days
    [Theory]
    [InlineData(-5, "0 s")]
    [InlineData(59, "59 s")]
    [InlineData(60, "1 min")]
    [InlineData(3599, "59 min")]
    [InlineData(3600, "1 h 0 min")]
    [InlineData(2 * 86400 - 1, "47 h 59 min")]
    [InlineData(2 * 86400, "2 days")]
    public void Duration_UsesFittingUnit(int seconds, string expected)
    {
        // Act & Assert
        Assert.Equal(expected, Display.Duration(TimeSpan.FromSeconds(seconds)));
    }

    // [R]IGHT: Before the first check, there is no time
    [Fact]
    public void Ago_DescribesPastTime()
    {
        // Arrange
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

        // Act & Assert
        Assert.Equal("12 s ago", Display.Ago(now - TimeSpan.FromSeconds(12), now));
        Assert.Equal("not yet", Display.Ago(null, now));
    }

    // [R]IGHT: The times are shown in the time zone of the server, like in the log
    [Fact]
    public void LocalTime_UsesTimeZoneOfServer()
    {
        // Arrange
        var time = new FakeTimeProvider();
        time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.FromHours(2), "Test", "Test"));

        // Act & Assert
        Assert.Equal("2026-12-03 14:05:09", Display.LocalTime(new DateTimeOffset(2026, 12, 3, 12, 5, 9, TimeSpan.Zero), time));
    }

    // [R]IGHT: A target is described without its URL, because it may contain a password
    [Fact]
    public void Target_DoesNotShowUrl()
    {
        // Act & Assert
        Assert.Equal("Container shop", Display.Target(new MonitorTargetConfig { Type = "Docker", ContainerName = "shop", HealthCheckUrl = "http://user:secret@x" }));
        Assert.Equal("URL", Display.Target(new MonitorTargetConfig { Type = "Ping", HealthCheckUrl = "http://user:secret@x" }));
        Assert.Equal("none", Display.Target(new MonitorTargetConfig { Type = "None" }));
    }

    // [R]IGHT: The name is in the query, so it may contain any character
    [Fact]
    public void PairLink_EscapesName()
    {
        // Act & Assert
        Assert.Equal("pair?name=Shop%2FEU%20%26%20UK", Display.PairLink("Shop/EU & UK"));
    }

    // [E]RROR: After the sign-in, a link must not lead to another website
    [Theory]
    [InlineData("/add", "/add")]
    [InlineData("/pair?name=Shop", "/pair?name=Shop")]
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("https://evil.example", "/")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\evil.example", "/")]
    [InlineData("/add\n", "/")]
    public void LocalUrlOrHome_OnlyAcceptsAddressesOfTheDashboard(string? url, string expected)
    {
        // Act & Assert
        Assert.Equal(expected, Display.LocalUrlOrHome(url));
    }
}
