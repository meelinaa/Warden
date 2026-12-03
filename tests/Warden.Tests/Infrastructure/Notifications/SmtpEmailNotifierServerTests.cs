using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using Warden.Application.Configuration;
using Warden.Application.Notifications;
using Warden.Infrastructure.Notifications;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Infrastructure.Notifications;

/// <summary>
/// Tests the encryption and the login with real connections to a small mail server on this computer.
/// </summary>
public class SmtpEmailNotifierServerTests
{
    private readonly CapturingLogger<SmtpEmailNotifier> _logger = new();

    /// <summary>
    /// Sends an alert and returns everything that the server has received, and the error if the alert could not be sent.
    /// </summary>
    /// <param name="trustsCertificate">True if the client accepts the certificate of the test server, as if it were valid.</param>
    /// <param name="onlyCheck">True to check the connection instead of sending an alert.</param>
    private async Task<(string[] Received, Exception? Error)> SendAlertAsync(FakeSmtpServer server, SmtpSecurity security, string? username = null, string? password = null,
        bool trustsCertificate = false, bool onlyCheck = false)
    {
        var settings = new MonitorSettings
        {
            Smtp = new SmtpSettings { Host = "127.0.0.1", Port = server.Port, Security = security, Username = username, Password = password }
        };
        Func<ISmtpClient>? createClient = !trustsCertificate ? null : () => new SmtpClient
        {
            ServerCertificateValidationCallback = (_, certificate, _, _) => certificate?.GetCertHashString() == server.Certificate.Thumbprint
        };
        var sut = new SmtpEmailNotifier(Options.Create(settings), _logger, createClient, new ImpatientTimeProvider());

        Task RunAsync() => onlyCheck ? sut.CheckConnectionAsync(CancellationToken.None) : sut.SendAlertAsync("TestPair", "Subject", "Body");
        var error = await Record.ExceptionAsync(() => RunAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        return ([.. server.Received], error);
    }

    // [R]IGHT: The check really encrypts the connection and logs in, but sends no email
    [Fact]
    public async Task CheckConnectionAsync_LogsInEncrypted_WithoutEmail()
    {
        // Arrange
        await using var server = new FakeSmtpServer();

        // Act
        var (received, error) = await SendAlertAsync(server, SmtpSecurity.StartTls, "warden", "secret", trustsCertificate: true, onlyCheck: true);

        // Assert
        Assert.Null(error);
        Assert.Equal(["EHLO", "STARTTLS", "TLS: EHLO", "TLS: LOGIN warden secret"], received);
    }

    // [E]RROR: The check finds a certificate that is not trusted, and the password is not sent
    [Fact]
    public async Task CheckConnectionAsync_Throws_WhenCertificateIsNotTrusted()
    {
        // Arrange
        await using var server = new FakeSmtpServer();

        // Act
        var (received, error) = await SendAlertAsync(server, SmtpSecurity.StartTls, "warden", "secret", onlyCheck: true);

        // Assert
        Assert.IsType<SslHandshakeException>(error);
        Assert.DoesNotContain(received, entry => entry.Contains("LOGIN"));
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
        var (received, error) = await SendAlertAsync(server, security, "warden", "pässword", trustsCertificate: true);

        // Assert
        Assert.Null(error);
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
        var (received, error) = await SendAlertAsync(server, security, "warden", "secret");

        // Assert
        Assert.DoesNotContain(received, entry => entry.Contains("LOGIN") || entry.Contains("EMAIL"));
        Assert.IsType<SslHandshakeException>(error);
    }

    // [E]RROR: With Auto, the connection may not be encrypted. Then, the password must not be sent.
    [Fact]
    public async Task SendAlertAsync_DoesNotSendPassword_WithoutEncryption()
    {
        // Arrange
        await using var server = new FakeSmtpServer(offersStartTls: false);

        // Act
        var (received, error) = await SendAlertAsync(server, SmtpSecurity.Auto, "warden", "secret");

        // Assert
        Assert.DoesNotContain(received, entry => entry.Contains("LOGIN") || entry.Contains("EMAIL"));
        Assert.Contains("does not support encryption", error?.Message);
    }

    // [E]RROR: With StartTls, the email is never sent without encryption, even if there is no password
    [Fact]
    public async Task SendAlertAsync_SendsNothing_WhenServerDoesNotSupportStartTls()
    {
        // Arrange
        await using var server = new FakeSmtpServer(offersStartTls: false);

        // Act
        var (received, error) = await SendAlertAsync(server, SmtpSecurity.StartTls);

        // Assert
        Assert.DoesNotContain(received, entry => entry.Contains("EMAIL"));
        Assert.IsType<NotSupportedException>(error);
    }

    // [B]OUNDARY: A local mail server like Mailpit works without encryption and without a login.
    // With None, encryption is not used, even if the server supports it.
    [Theory]
    [InlineData(SmtpSecurity.Auto, false)]
    [InlineData(SmtpSecurity.None, true)]
    public async Task SendAlertAsync_SendsEmail_WithoutEncryption(SmtpSecurity security, bool offersStartTls)
    {
        // Arrange
        await using var server = new FakeSmtpServer(offersStartTls);

        // Act
        var (received, error) = await SendAlertAsync(server, security);

        // Assert
        Assert.Null(error);
        Assert.Equal("EHLO", received[0]);
        Assert.StartsWith("EMAIL ", received[1]);
        Assert.Equal(2, received.Length);
    }

    // [E]RROR: The server accepts the connection, but rejects the content of the email
    [Fact]
    public async Task SendAlertAsync_ThrowsEmailRejected_WhenServerRejectsContent()
    {
        // Arrange
        await using var server = new FakeSmtpServer { RejectsEmails = true };

        // Act
        var (received, error) = await SendAlertAsync(server, SmtpSecurity.None);

        // Assert
        Assert.Single(received, entry => entry.StartsWith("EMAIL "));
        Assert.Equal("The mail server has rejected the email: looks like spam", Assert.IsType<EmailRejectedException>(error).Message);
    }

    // [E]RROR: The server rejects the login. The error names the reason, but neither the error nor the log contains the password.
    [Fact]
    public async Task SendAlertAsync_ReportsRejectedLogin_WithoutPassword()
    {
        // Arrange
        await using var server = new FakeSmtpServer();

        // Act
        var (received, error) = await SendAlertAsync(server, SmtpSecurity.StartTls, "warden", "wrong-secret", trustsCertificate: true);

        // Assert
        Assert.Single(received, "TLS: LOGIN warden wrong-secret");
        Assert.DoesNotContain(received, entry => entry.Contains("EMAIL"));
        Assert.Equal("535: rejected", Assert.IsType<AuthenticationException>(error).Message);
        Assert.DoesNotContain("wrong-secret", error.ToString());
        Assert.Empty(_logger.Entries);
    }
}
