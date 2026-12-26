using Warden.Api.Dashboard;

namespace Warden.Tests.Api.Dashboard;

public class DashboardSettingsValidatorTests
{
    private static string? Validate(string? username, string? passwordHash)
        => new DashboardSettingsValidator().Validate(null, new DashboardSettings { Username = username, PasswordHash = passwordHash }).FailureMessage;

    // [R]IGHT: Without a login, the dashboard only shows the pairs. With a complete login, it can change them.
    [Fact]
    public void Validate_AcceptsNoLogin_AndCompleteLogin()
    {
        // Act & Assert
        Assert.Null(Validate(null, null));
        Assert.Null(Validate("admin", DashboardLoginTests.Hash));
    }

    // [E]RROR: Half a login is probably a mistake
    [Theory]
    [InlineData("admin", null)]
    [InlineData(null, "pbkdf2-sha256$600000$AAAAAAAAAAAAAAAAAAAAAA==$AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    public void Validate_RejectsIncompleteLogin(string? username, string? passwordHash)
    {
        // Act & Assert
        Assert.Equal("Dashboard: Username and PasswordHash must either both be set or both be empty.", Validate(username, passwordHash));
    }

    // [E]RROR: The password itself must never be in the settings
    [Fact]
    public void Validate_RejectsPasswordInsteadOfHash()
    {
        // Act & Assert
        Assert.StartsWith("Dashboard: PasswordHash is not valid.", Validate("admin", "correct horse battery"));
    }
}
