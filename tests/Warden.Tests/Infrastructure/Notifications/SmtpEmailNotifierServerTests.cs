using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warden.Application.Configuration;
using Warden.Infrastructure.Notifications;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Infrastructure.Notifications;

/// <summary>
/// Tests the encryption and the login with real connections to a small mail server on this computer.
/// </summary>
public class SmtpEmailNotifierServerTests
{
    private readonly CapturingLogger<SmtpEmailNotifier> _logger = new();

    /// <param name="trustsCertificate">True if the client accepts the certificate of the test server, as if it were valid.</param>
    private async Task<string[]> SendAlertAsync(FakeSmtpServer server, SmtpSecurity security, string? username = null, string? password = null,
        bool trustsCertificate = false)
    {
        var settings = new MonitorSettings
        {
            Smtp = new SmtpSettings { Host = "127.0.0.1", Port = server.Port, Security = security, Username = username, Password = password }
        };
        Func<ISmtpClient>? createClient = !trustsCertificate ? null : () => new SmtpClient
        {
            ServerCertificateValidationCallback = (_, certificate, _, _) => certificate?.GetCertHashString() == server.Certificate.Thumbprint
        };
        var sut = new SmtpEmailNotifier(Options.Create(settings), _logger, createClient, _ => TimeSpan.Zero);

        await sut.SendAlertAsync("TestPair", "Subject", "Body").WaitAsync(TimeSpan.FromSeconds(10));
        return [.. server.Received];
    }

    // [R]IGHT: The password and the email are only sent after the connection has been encrypted
    [Theory]
    [InlineData(SmtpSecurity.Auto, false)]
    [InlineData(SmtpSecurity.StartTls, false)]
    [InlineData(SmtpSecurity.SslOnConnect, true)]
    public async Task SendAlertAsync_SendsPasswordAndEmail_Encrypted(SmtpSecurity security, bool encryptsOnConnect)
    {
        // Arrange
        await using var server = new FakeSmtpServer(encryptsOnConnect: encryptsOnConnect);

        // Act
        var received = await SendAlertAsync(server, security, "warden", "pässword", trustsCertificate: true);

        // Assert
        string[] expectedStart = encryptsOnConnect ? ["TLS: EHLO"] : ["EHLO", "STARTTLS", "TLS: EHLO"];
        Assert.Equal([.. expectedStart, "TLS: LOGIN warden pässword"], received[..^1]);
        Assert.StartsWith("TLS: EMAIL ", received[^1]);
        Assert.Contains("Subject: [Warden] TestPair: Subject\n", received[^1]);
        Assert.EndsWith("\n\nBody\n", received[^1]);
    }

    // [E]RROR: A certificate that is not trusted could belong to an attacker. Neither the password nor the email may be sent.
    [Theory]
    [InlineData(SmtpSecurity.Auto, false)]
    [InlineData(SmtpSecurity.StartTls, false)]
    [InlineData(SmtpSecurity.SslOnConnect, true)]
    public async Task SendAlertAsync_SendsNothing_WhenCertificateIsNotTrusted(SmtpSecurity security, bool encryptsOnConnect)
    {
        // Arrange
        await using var server = new FakeSmtpServer(encryptsOnConnect: encryptsOnConnect);

        // Act
        var received = await SendAlertAsync(server, security, "warden", "secret");

        // Assert
        Assert.DoesNotContain(received, entry => entry.Contains("LOGIN") || entry.Contains("EMAIL"));
        Assert.IsType<SslHandshakeException>(_logger.Entries.Last(e => e.Level == LogLevel.Error).Exception);
    }

    // [E]RROR: With Auto, the connection may not be encrypted. Then, the password must not be sent.
    [Fact]
    public async Task SendAlertAsync_DoesNotSendPassword_WithoutEncryption()
    {
        // Arrange
        await using var server = new FakeSmtpServer(offersStartTls: false);

        // Act
        var received = await SendAlertAsync(server, SmtpSecurity.Auto, "warden", "secret");

        // Assert
        Assert.DoesNotContain(received, entry => entry.Contains("LOGIN") || entry.Contains("EMAIL"));
        Assert.Contains("does not support encryption", _logger.Entries.Last(e => e.Level == LogLevel.Error).Exception?.Message);
    }

    // [E]RROR: With StartTls, the email is never sent without encryption, even if there is no password
    [Fact]
    public async Task SendAlertAsync_SendsNothing_WhenServerDoesNotSupportStartTls()
    {
        // Arrange
        await using var server = new FakeSmtpServer(offersStartTls: false);

        // Act
        var received = await SendAlertAsync(server, SmtpSecurity.StartTls);

        // Assert
        Assert.DoesNotContain(received, entry => entry.Contains("EMAIL"));
        Assert.IsType<NotSupportedException>(_logger.Entries.Last(e => e.Level == LogLevel.Error).Exception);
    }

    // [B]OUNDARY: A local mail server like MailHog works without encryption and without a login.
    // With None, encryption is not used, even if the server supports it.
    [Theory]
    [InlineData(SmtpSecurity.Auto, false)]
    [InlineData(SmtpSecurity.None, true)]
    public async Task SendAlertAsync_SendsEmail_WithoutEncryption(SmtpSecurity security, bool offersStartTls)
    {
        // Arrange
        await using var server = new FakeSmtpServer(offersStartTls);

        // Act
        var received = await SendAlertAsync(server, security);

        // Assert
        Assert.Equal("EHLO", received[0]);
        Assert.StartsWith("EMAIL ", received[1]);
        Assert.Equal(2, received.Length);
    }

    // [E]RROR: The server rejects the login. The log names the reason, but not the password.
    [Fact]
    public async Task SendAlertAsync_LogsRejectedLogin_WithoutPassword()
    {
        // Arrange
        await using var server = new FakeSmtpServer();

        // Act
        var received = await SendAlertAsync(server, SmtpSecurity.StartTls, "warden", "wrong", trustsCertificate: true);

        // Assert
        Assert.Single(received, "TLS: LOGIN warden wrong");
        Assert.DoesNotContain(received, entry => entry.Contains("EMAIL"));
        var entry = Assert.Single(_logger.Entries);
        Assert.IsType<AuthenticationException>(entry.Exception);
        Assert.Equal("535: wrong password", entry.Exception.Message);
    }
}
