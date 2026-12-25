using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
using Warden.Application.Security;

namespace Warden.Api.Dashboard;

/// <summary>
/// Checks the login of the dashboard. After several failed attempts, further ones from the same address have to wait, with growing pauses,
/// so a password cannot be guessed. Others can still sign in, so nobody can lock out the administrator. A sign-in ends after 8 hours,
/// and at once if the login is changed in the settings. Several threads may use this class at the same time.
/// </summary>
public sealed class DashboardLogin(IOptionsMonitor<DashboardSettings> settings, ILogger<DashboardLogin> logger, TimeProvider timeProvider)
{
    /// <summary>
    /// How long a sign-in lasts. It is not extended, so a forgotten browser does not stay signed in.
    /// </summary>
    internal static readonly TimeSpan SessionLength = TimeSpan.FromHours(8);

    /// <summary>
    /// How many failed attempts in a row are possible without a pause. Typing mistakes should not lock anybody out.
    /// </summary>
    private const int AttemptsWithoutPause = 5;

    private static readonly TimeSpan FirstPause = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxPause = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How many addresses with failed attempts are remembered. Many different addresses must not fill the memory.
    /// </summary>
    internal const int MaxClients = 1000;

    private const string LoginClaim = "warden:login";
    private const string ExpiresClaim = "warden:expires";

    private readonly Lock _lock = new();
    private readonly Dictionary<string, FailedAttempts> _failedAttempts = [];

    /// <summary>
    /// True if someone can sign in. Otherwise, the dashboard only shows the pairs.
    /// </summary>
    public bool IsSetUp => GetSettings() is { IsLoginSetUp: true };

    /// <summary>
    /// Checks the username and the password. Only one attempt is checked at a time, so parallel attempts are not faster.
    /// </summary>
    /// <param name="client">The address of the browser. Failed attempts only delay further ones from the same address.</param>
    /// <returns>The signed-in user, or an error that can be shown.</returns>
    public LoginResult SignIn(string? username, string? password, string client)
    {
        lock (_lock)
        {
            if (GetSettings() is not { IsLoginSetUp: true } current)
                return LoginResult.Fail("No login is set up. Set one with .\\scripts\\warden.ps1 password.");

            DateTimeOffset now = timeProvider.GetUtcNow();
            FailedAttempts? attempts = _failedAttempts.GetValueOrDefault(client);
            if (attempts is not null && now < attempts.BlockedUntil)
                return LoginResult.Fail($"Too many failed attempts. Try again in {Math.Ceiling((attempts.BlockedUntil - now).TotalSeconds)} seconds.");

            // The password is always checked, so the time does not show whether the username exists.
            bool isPasswordRight = PasswordHash.Verify(password ?? "", current.PasswordHash!);
            if (!isPasswordRight || !string.Equals(username?.Trim(), current.Username, StringComparison.OrdinalIgnoreCase))
            {
                attempts = CountFailure(client, now);
                logger.LogWarning("A sign-in to the dashboard from {Client} has failed ({Failures} in a row).", client, attempts.Count);
                return LoginResult.Fail("The username or the password is wrong.");
            }

            _failedAttempts.Remove(client);
            logger.LogInformation("{User} has signed in to the dashboard from {Client}.", current.Username, client);
            return LoginResult.Succeed(CreateUser(current, now));
        }
    }

    /// <summary>
    /// Returns true if the user is still signed in: The login has not changed, and the sign-in has not expired.
    /// </summary>
    public bool IsValid(ClaimsPrincipal user)
    {
        if (GetSettings() is not { IsLoginSetUp: true } current || user.Identity is not { IsAuthenticated: true, Name: { } name })
            return false;

        return name.Equals(current.Username, StringComparison.OrdinalIgnoreCase)
            && user.FindFirst(LoginClaim)?.Value == GetFingerprint(current.PasswordHash!)
            && long.TryParse(user.FindFirst(ExpiresClaim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out long expires)
            && timeProvider.GetUtcNow() < DateTimeOffset.FromUnixTimeSeconds(expires);
    }

    private FailedAttempts CountFailure(string client, DateTimeOffset now)
    {
        if (!_failedAttempts.TryGetValue(client, out FailedAttempts? attempts))
        {
            // The address whose last failed attempt is the oldest is forgotten first. Its pause is over long ago.
            if (_failedAttempts.Count >= MaxClients)
                _failedAttempts.Remove(_failedAttempts.MinBy(entry => entry.Value.LastAt).Key);

            _failedAttempts[client] = attempts = new FailedAttempts();
        }

        attempts.Count++;
        attempts.LastAt = now;
        if (attempts.Count >= AttemptsWithoutPause)
            attempts.BlockedUntil = now + TimeSpan.FromSeconds(Math.Min(MaxPause.TotalSeconds, FirstPause.TotalSeconds * Math.Pow(2, attempts.Count - AttemptsWithoutPause)));

        return attempts;
    }

    private ClaimsPrincipal CreateUser(DashboardSettings current, DateTimeOffset now)
    {
        Claim[] claims =
        [
            new(ClaimTypes.Name, current.Username!),
            new(LoginClaim, GetFingerprint(current.PasswordHash!)),
            new(ExpiresClaim, (now + SessionLength).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture))
        ];
        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
    }

    /// <summary>
    /// Identifies the login without revealing it. If the password changes, all sign-ins end.
    /// </summary>
    private static string GetFingerprint(string passwordHash) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(passwordHash)))[..16];

    /// <summary>
    /// Returns the current settings, or null if they were changed to something invalid. Then, nobody can sign in until they are corrected.
    /// </summary>
    private DashboardSettings? GetSettings()
    {
        try
        {
            return settings.CurrentValue;
        }
        catch (OptionsValidationException ex)
        {
            logger.LogError("The login of the dashboard is not valid, so nobody can sign in: {Error}", ex.Message);
            return null;
        }
    }

    private sealed class FailedAttempts
    {
        public int Count { get; set; }

        public DateTimeOffset LastAt { get; set; }

        public DateTimeOffset BlockedUntil { get; set; }
    }
}
