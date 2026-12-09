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
    /// <param name="recipients">Empty: Smtp:ToEmail.</param>
    private async Task<(string[] Received, Exception? Error)> SendAlertAsync(FakeSmtpServer server, SmtpSecurity security, string? username = null, string? password = null,
        bool trustsCertificate = false, bool onlyCheck = false, IReadOnlyList<string>? recipients = null, EmailRecipientField field = EmailRecipientField.To)
    {
        var settings = new MonitorSettings
        {
            Smtp = new SmtpSettings { Host = "127.0.0.1", Port = server.Port, Security = security, Username = username, Password = password, ToEmail = "admin@example.com" }
        };
        Func<ISmtpClient>? createClient = !trustsCertificate ? null : () => new SmtpClient
        {
            ServerCertificateValidationCallback = (_, certificate, _, _) => certificate?.GetCertHashString() == server.Certificate.Thumbprint
        };
        var sut = new SmtpEmailNotifier(Options.Create(settings), _logger, createClient, new ImpatientTimeProvider());

        Task RunAsync() => onlyCheck ? sut.CheckConnectionAsync(CancellationToken.None) : sut.SendAlertAsync("TestPair", "Subject", "Body", recipients ?? [], field);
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

    // [R]IGHT: Without own recipients, the email goes to Smtp:ToEmail. Own recipients all get the same email.
    [Theory]
    [InlineData(new string[0], new[] { "admin@example.com" }, "To: Admin <admin@example.com>")]
    [InlineData(new[] { "ops@example.com", "dev@example.com" }, new[] { "ops@example.com", "dev@example.com" }, "To: ops@example.com, dev@example.com")]
    public async Task SendAlertAsync_SendsOneEmail_ToAllRecipients(string[] recipients, string[] expected, string expectedHeader)
    {
        // Arrange
        await using var server = new FakeSmtpServer(offersStartTls: false);

        // Act
        var (received, error) = await SendAlertAsync(server, SmtpSecurity.Auto, recipients: recipients);

        // Assert
        Assert.Null(error);
        Assert.Equal(expected, server.Recipients);
        Assert.Contains(expectedHeader, Assert.Single(received, entry => entry.StartsWith("EMAIL ", StringComparison.Ordinal)));
    }

    // [R]IGHT: With Bcc, every recipient gets the email, but nobody sees the others. The email names nobody, and it has no Bcc field.
    [Theory]
    [InlineData(new string[0], new[] { "admin@example.com" })]
    [InlineData(new[] { "ops@example.com", "dev@example.com" }, new[] { "ops@example.com", "dev@example.com" })]
    public async Task SendAlertAsync_HidesRecipients_InBcc(string[] recipients, string[] expected)
    {
        // Arrange
        await using var server = new FakeSmtpServer(offersStartTls: false);

        // Act
        var (received, error) = await SendAlertAsync(server, SmtpSecurity.Auto, recipients: recipients, field: EmailRecipientField.Bcc);

        // Assert
        Assert.Null(error);
        Assert.Equal(expected, server.Recipients);
        var email = Assert.Single(received, entry => entry.StartsWith("EMAIL ", StringComparison.Ordinal));
        Assert.Contains("\nTo: undisclosed-recipients: ;\n", email);
        Assert.DoesNotContain("Bcc", email, StringComparison.OrdinalIgnoreCase);
        Assert.All(expected, address => Assert.DoesNotContain(address, email));
    }

    // [E]RROR: A wrong address only affects itself. The others still get the email, and the log names the wrong one.
    [Fact]
    public async Task SendAlertAsync_SendsToOtherRecipients_WhenOneIsRejected()
    {
        // Arrange
        await using var server = new FakeSmtpServer(offersStartTls: false) { UnknownRecipients = ["typo@example.com"] };

        // Act
        var (received, error) = await SendAlertAsync(server, SmtpSecurity.Auto, recipients: ["typo@example.com", "ops@example.com"]);

        // Assert
        Assert.Null(error);
        Assert.Single(received, entry => entry.StartsWith("EMAIL ", StringComparison.Ordinal));
        Assert.Single(_logger.Entries, entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Error
            && entry.Message.StartsWith("The mail server has rejected the recipient typo@example.com of the email \"[Warden] TestPair: Subject\" (550: ", StringComparison.Ordinal));
    }

    // [E]RROR: If the server rejects every address of the pair, the email is sent again later, like when the mail server is down.
    // Meanwhile, /health names the reason, and a corrected address in the dashboard is used for the next attempt.
    [Fact]
    public async Task SendAlertAsync_ThrowsRetryableError_WhenAllRecipientsAreRejected()
    {
        // Arrange
        await using var server = new FakeSmtpServer(offersStartTls: false) { UnknownRecipients = ["typo@example.com"] };

        // Act
        var (received, error) = await SendAlertAsync(server, SmtpSecurity.Auto, recipients: ["typo@example.com"]);

        // Assert
        var rejected = Assert.IsType<SmtpCommandException>(error);
        Assert.Equal((SmtpErrorCode.RecipientNotAccepted, "The mail server has rejected all recipients."), (rejected.ErrorCode, rejected.Message));
        Assert.DoesNotContain(received, entry => entry.StartsWith("EMAIL ", StringComparison.Ordinal));
    }

    // [E]RROR: A temporary answer (4xx), for example because of greylisting, can change. The whole email is then sent again later,
    // also to the recipients that the server would have accepted. Otherwise, one of them would never get it.
    [Theory]
    [InlineData("ops@example.com")]
    [InlineData("dev@example.com", "ops@example.com")]
    public async Task SendAlertAsync_SendsNothing_WhenRecipientIsRejectedForNow(params string[] recipients)
    {
        // Arrange
        await using var server = new FakeSmtpServer(offersStartTls: false) { BusyRecipients = ["ops@example.com"] };

        // Act
        var (received, error) = await SendAlertAsync(server, SmtpSecurity.Auto, recipients: recipients);

        // Assert
        var rejected = Assert.IsType<SmtpCommandException>(error);
        Assert.Equal((SmtpErrorCode.RecipientNotAccepted, SmtpStatusCode.MailboxBusy), (rejected.ErrorCode, rejected.StatusCode));
        Assert.DoesNotContain(received, entry => entry.StartsWith("EMAIL ", StringComparison.Ordinal));
        Assert.DoesNotContain(_logger.Entries, entry => entry.Message.StartsWith("The mail server has rejected the recipient", StringComparison.Ordinal));
    }

    // [E]RROR: An address that MimeKit cannot read is left out, and the log names it. Before, the email was not sent to anybody.
    [Theory]
    [InlineData(new[] { "john.@example.com", "ops@example.com" }, null)]
    [InlineData(new[] { "john.@example.com" }, "None of the recipients can be used: john.@example.com")]
    public async Task SendAlertAsync_LeavesOutAddressThatCannotBeRead(string[] recipients, string? expectedError)
    {
        // Arrange
        await using var server = new FakeSmtpServer(offersStartTls: false);

        // Act
        var (received, error) = await SendAlertAsync(server, SmtpSecurity.Auto, recipients: recipients);

        // Assert
        string[] expectedRecipients = expectedError is null ? ["ops@example.com"] : [];
        Assert.Equal(expectedError, error?.Message);
        Assert.Equal(expectedRecipients, server.Recipients);
        Assert.Single(_logger.Entries, entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Error
            && entry.Message.StartsWith("The address john.@example.com cannot be used", StringComparison.Ordinal));
    }
}
