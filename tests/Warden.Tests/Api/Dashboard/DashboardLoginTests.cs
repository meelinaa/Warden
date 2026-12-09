using System.Security.Claims;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Warden.Api.Dashboard;
using Warden.Application.Security;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Api.Dashboard;

public class DashboardLoginTests
{
    /// <summary>
    /// Fewer iterations than in production, so the tests are faster.
    /// </summary>
    internal static readonly string Hash = PasswordHash.Create("correct horse battery", PasswordHash.MinIterations);

    private readonly FakeTimeProvider _time = new();
    private readonly TestOptionsMonitor<DashboardSettings> _settings = new(new DashboardSettings { Username = "admin", PasswordHash = Hash });
    private readonly CapturingLogger<DashboardLogin> _logger = new();
    private readonly DashboardLogin _sut;

    public DashboardLoginTests()
    {
        _sut = new DashboardLogin(_settings, _logger, _time);
    }

    private LoginResult SignInWrongly() => _sut.SignIn("admin", "wrong password!", "10.0.0.1");

    // [R]IGHT: The right login signs in. Upper and lower case of the username do not matter, and spaces around it are ignored.
    [Fact]
    public void SignIn_Succeeds_WithRightLogin()
    {
        // Act
        var result = _sut.SignIn(" Admin ", "correct horse battery", "10.0.0.1");

        // Assert
        Assert.Null(result.Error);
        Assert.Equal("admin", result.User!.Identity!.Name);
        Assert.True(_sut.IsValid(result.User));
        Assert.Equal((LogLevel.Information, "admin has signed in to the dashboard from 10.0.0.1."), (_logger.Entries.Last().Level, _logger.Entries.Last().Message));
    }

    // [E]RROR: The message does not say which part is wrong, so it does not reveal the username
    [Theory]
    [InlineData("admin", "wrong password!")]
    [InlineData("root", "correct horse battery")]
    [InlineData(null, null)]
    public void SignIn_Fails_WithWrongLogin(string? username, string? password)
    {
        // Act
        var result = _sut.SignIn(username, password, "10.0.0.1");

        // Assert
        Assert.Equal((null, "The username or the password is wrong."), (result.User, result.Error));
        Assert.Equal((LogLevel.Warning, "A sign-in to the dashboard from 10.0.0.1 has failed (1 in a row)."), (_logger.Entries.Single().Level, _logger.Entries.Single().Message));
    }

    // [E]RROR: After five failed attempts, the next ones have to wait, with pauses that double from 30 seconds. Even the right password
    // has to wait, so guessing takes very long.
    [Fact]
    public void SignIn_BlocksFurtherAttempts_AfterFiveFailures()
    {
        // Arrange
        for (var i = 0; i < 4; i++)
            SignInWrongly();

        // Act & Assert
        Assert.Equal("The username or the password is wrong.", SignInWrongly().Error);
        Assert.Equal("Too many failed attempts. Try again in 30 seconds.", _sut.SignIn("admin", "correct horse battery", "10.0.0.1").Error);

        _time.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal("Too many failed attempts. Try again in 1 seconds.", SignInWrongly().Error);

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("The username or the password is wrong.", SignInWrongly().Error);
        Assert.Equal("Too many failed attempts. Try again in 60 seconds.", SignInWrongly().Error);
    }

    // [B]OUNDARY: The pauses grow up to 15 minutes, and a successful sign-in ends them
    [Fact]
    public void SignIn_PausesGrowUpTo15Minutes_AndEndAfterSuccess()
    {
        // Arrange: 10 failed attempts, each after the last pause
        for (var i = 0; i < 10; i++)
        {
            SignInWrongly();
            _time.Advance(TimeSpan.FromMinutes(15));
        }

        SignInWrongly();
        var longestPause = SignInWrongly().Error;

        // Act
        _time.Advance(TimeSpan.FromMinutes(15));
        var success = _sut.SignIn("admin", "correct horse battery", "10.0.0.1");

        // Assert
        Assert.Equal("Too many failed attempts. Try again in 900 seconds.", longestPause);
        Assert.NotNull(success.User);
        Assert.Equal("The username or the password is wrong.", SignInWrongly().Error);
    }

    // [E]RROR: Failed attempts only delay further ones from the same address. Otherwise, anybody could lock out the administrator.
    [Fact]
    public void SignIn_StillWorksFromOtherAddress_WhileOneIsBlocked()
    {
        // Arrange
        for (var i = 0; i < 5; i++)
            _sut.SignIn("admin", "wrong password!", "10.0.0.66");

        // Act
        var blocked = _sut.SignIn("admin", "correct horse battery", "10.0.0.66");
        var other = _sut.SignIn("admin", "correct horse battery", "10.0.0.1");

        // Assert
        Assert.Equal("Too many failed attempts. Try again in 30 seconds.", blocked.Error);
        Assert.NotNull(other.User);
    }

    // [B]OUNDARY: Many different addresses must not fill the memory. The one whose last failed attempt is the oldest is forgotten first.
    [Fact]
    public void SignIn_ForgetsOldestAddress_WhenTooManyAreRemembered()
    {
        // Arrange: A hash that cannot be read rejects every password at once, so the test is fast.
        _settings.Value = new DashboardSettings { Username = "admin", PasswordHash = "fast" };
        for (var i = 0; i < 5; i++)
            _sut.SignIn("admin", "wrong", "first");
        for (var i = 1; i < DashboardLogin.MaxClients; i++)
        {
            _time.Advance(TimeSpan.FromTicks(1));
            _sut.SignIn("admin", "wrong", $"client {i}");
        }

        var stillBlocked = _sut.SignIn("admin", "wrong", "first").Error;

        // Act
        _time.Advance(TimeSpan.FromTicks(1));
        _sut.SignIn("admin", "wrong", "one more");

        // Assert
        Assert.StartsWith("Too many failed attempts.", stillBlocked);
        Assert.Equal("The username or the password is wrong.", _sut.SignIn("admin", "wrong", "first").Error);
    }

    // [B]OUNDARY: Without a login in the settings, nobody can sign in, and the dashboard only shows the pairs
    [Fact]
    public void SignIn_Fails_WithoutLogin()
    {
        // Arrange
        _settings.Value = new DashboardSettings();

        // Act
        var result = _sut.SignIn("admin", "correct horse battery", "10.0.0.1");

        // Assert
        Assert.False(_sut.IsSetUp);
        Assert.Equal("No login is set up. Set one with .\\scripts\\warden.ps1 password.", result.Error);
    }

    // [E]RROR: If appsettings.Production.json is changed to something invalid, nobody can sign in until it is corrected
    [Fact]
    public void SignIn_Fails_WhenSettingsAreInvalid()
    {
        // Arrange
        _settings.Error = new OptionsValidationException("Dashboard", typeof(DashboardSettings), ["Dashboard: PasswordHash is not valid."]);

        // Act
        var result = _sut.SignIn("admin", "correct horse battery", "10.0.0.1");

        // Assert
        Assert.False(_sut.IsSetUp);
        Assert.StartsWith("No login is set up.", result.Error);
        Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Error && entry.Message.Contains("Dashboard: PasswordHash is not valid."));
    }

    // [I]NVERSE: A sign-in ends when the password is changed, or after 8 hours
    [Fact]
    public void IsValid_IsFalse_AfterPasswordChange()
    {
        // Arrange
        var user = _sut.SignIn("admin", "correct horse battery", "10.0.0.1").User!;

        // Act
        _settings.Value = new DashboardSettings { Username = "admin", PasswordHash = PasswordHash.Create("another password", PasswordHash.MinIterations) };

        // Assert
        Assert.False(_sut.IsValid(user));
    }

    // [B]OUNDARY: A sign-in lasts exactly 8 hours
    [Fact]
    public void IsValid_IsFalse_After8Hours()
    {
        // Arrange
        var user = _sut.SignIn("admin", "correct horse battery", "10.0.0.1").User!;

        // Act & Assert
        _time.Advance(TimeSpan.FromHours(8) - TimeSpan.FromSeconds(1));
        Assert.True(_sut.IsValid(user));
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(_sut.IsValid(user));
    }

    // [E]RROR: Only a sign-in of this dashboard counts, for the user in the settings
    [Fact]
    public void IsValid_IsFalse_ForOtherUsers()
    {
        // Arrange
        var user = _sut.SignIn("admin", "correct horse battery", "10.0.0.1").User!;
        var withoutClaims = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], "Cookies"));
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());

        // Act & Assert
        Assert.False(_sut.IsValid(withoutClaims));
        Assert.False(_sut.IsValid(anonymous));
        _settings.Value = new DashboardSettings { Username = "other", PasswordHash = Hash };
        Assert.False(_sut.IsValid(user));
    }
}
