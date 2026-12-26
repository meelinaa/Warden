using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MimeKit;
using Moq;
using Warden.Application.Configuration;
using Warden.Application.Notifications;
using Warden.Infrastructure.Notifications;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Infrastructure.Notifications;

public class SmtpEmailNotifierTests
{
    private readonly Mock<ISmtpClient> _clientMock = new();
    private readonly CapturingLogger<SmtpEmailNotifier> _logger = new();
    private readonly List<MimeMessage> _sentMessages = [];
    private readonly MonitorSettings _settings = new()
    {
        Smtp = new SmtpSettings
        {
            Host = "localhost",
            Port = 1025,
            FromEmail = "from@test.com",
            ToEmail = "to@test.com"
        }
    };

    public SmtpEmailNotifierTests()
    {
        _clientMock.Setup(c => c.SendAsync(It.IsAny<MimeMessage>(), It.IsAny<CancellationToken>(), It.IsAny<ITransferProgress>()))
                   .Callback<MimeMessage, CancellationToken, ITransferProgress>((message, _, _) => _sentMessages.Add(message))
                   .ReturnsAsync("OK");
    }

    private SmtpEmailNotifier CreateNotifier(TimeProvider? time = null)
        => new(Options.Create(_settings), _logger, () => _clientMock.Object, time ?? new ImpatientTimeProvider());

    /// <summary>
    /// Lets the first attempts to connect fail.
    /// </summary>
    private void FailToConnect(int times)
    {
        var attempts = 0;
        _clientMock.Setup(c => c.ConnectAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<SecureSocketOptions>(), It.IsAny<CancellationToken>()))
                   .Returns(() => ++attempts <= times ? Task.FromException(new IOException("Network error")) : Task.CompletedTask);
    }

    private void VerifyConnectionAttempts(int times)
        => _clientMock.Verify(c => c.ConnectAsync("localhost", 1025, SecureSocketOptions.Auto, It.IsAny<CancellationToken>()), Times.Exactly(times));

    // [R]IGHT: Happy path sends email correctly
    [Fact]
    public async Task SendAlertAsync_SendsEmailSuccessfully()
    {
        // Arrange
        var sut = CreateNotifier();

        // Act
        await sut.SendAlertAsync("TestPair", "Subject", "Body", [], EmailRecipientField.To);

        // Assert
        VerifyConnectionAttempts(1);
        _clientMock.Verify(c => c.DisconnectAsync(true, It.IsAny<CancellationToken>()), Times.Once);

        var message = Assert.Single(_sentMessages);
        Assert.Equal("[Warden] TestPair: Subject", message.Subject);
        Assert.Equal("\"Warden Monitor\" <from@test.com>", message.From.ToString());
        Assert.Equal("\"Admin\" <to@test.com>", message.To.ToString());
        Assert.Equal("Body", message.TextBody);

        // Without a user name, there is no login.
        _clientMock.Verify(c => c.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // [R]IGHT: The setting decides about the encryption
    [Theory]
    [InlineData(SmtpSecurity.Auto, SecureSocketOptions.Auto)]
    [InlineData(SmtpSecurity.StartTls, SecureSocketOptions.StartTls)]
    [InlineData(SmtpSecurity.SslOnConnect, SecureSocketOptions.SslOnConnect)]
    [InlineData(SmtpSecurity.None, SecureSocketOptions.None)]
    public async Task SendAlertAsync_UsesConfiguredEncryption(SmtpSecurity security, SecureSocketOptions expected)
    {
        // Arrange
        _settings.Smtp.Security = security;
        var sut = CreateNotifier();

        // Act
        await sut.SendAlertAsync("TestPair", "Subject", "Body", [], EmailRecipientField.To);

        // Assert
        _clientMock.Verify(c => c.ConnectAsync("localhost", 1025, expected, It.IsAny<CancellationToken>()), Times.Once);
    }

    // [R]IGHT: Some certificate authorities have no revocation list. Otherwise, Warden could not use their certificates at all.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SendAlertAsync_ChecksCertificateRevocation_IfConfigured(bool isConfigured)
    {
        // Arrange
        _settings.Smtp.CheckCertificateRevocation = isConfigured;
        _clientMock.SetupProperty(c => c.CheckCertificateRevocation, !isConfigured);
        var sut = CreateNotifier();

        // Act
        await sut.SendAlertAsync("TestPair", "Subject", "Body", [], EmailRecipientField.To);

        // Assert
        Assert.Equal(isConfigured, _clientMock.Object.CheckCertificateRevocation);
    }

    // [E]RROR: If the server finally rejects the content (5xx), for example as spam, the same email would never be accepted.
    // The caller has to know this, because other emails may still be accepted.
    [Fact]
    public async Task SendAlertAsync_ThrowsEmailRejected_WhenContentIsFinallyRejected()
    {
        // Arrange
        _clientMock.Setup(c => c.SendAsync(It.IsAny<MimeMessage>(), It.IsAny<CancellationToken>(), It.IsAny<ITransferProgress>()))
                   .ThrowsAsync(new SmtpCommandException(SmtpErrorCode.MessageNotAccepted, SmtpStatusCode.TransactionFailed, "spam"));
        var sut = CreateNotifier();

        // Act & Assert
        var error = await Assert.ThrowsAsync<EmailRejectedException>(() => sut.SendAlertAsync("TestPair", "Subject", "Body", [], EmailRecipientField.To));
        Assert.Equal("The mail server has rejected the email: spam", error.Message);
        VerifyConnectionAttempts(1);
    }

    // [I]NVERSE: A temporary problem (4xx) or rejected recipients affect all emails of the pair. A corrected address helps the next attempt,
    // so it is worth trying again later.
    [Theory]
    [InlineData(SmtpErrorCode.MessageNotAccepted, SmtpStatusCode.InsufficientStorage)]
    [InlineData(SmtpErrorCode.MessageNotAccepted, (SmtpStatusCode)499)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, SmtpStatusCode.MailboxBusy)]
    [InlineData(SmtpErrorCode.RecipientNotAccepted, SmtpStatusCode.MailboxUnavailable)]
    public async Task SendAlertAsync_ThrowsOriginalError_WhenEmailMayBeAcceptedLater(SmtpErrorCode errorCode, SmtpStatusCode statusCode)
    {
        // Arrange
        _clientMock.Setup(c => c.SendAsync(It.IsAny<MimeMessage>(), It.IsAny<CancellationToken>(), It.IsAny<ITransferProgress>()))
                   .ThrowsAsync(new SmtpCommandException(errorCode, statusCode, "later"));
        var sut = CreateNotifier();

        // Act & Assert
        await Assert.ThrowsAsync<SmtpCommandException>(() => sut.SendAlertAsync("TestPair", "Subject", "Body", [], EmailRecipientField.To));
        VerifyConnectionAttempts(4);
    }

    // [E]RROR: Too many failed logins could lock the account, so a wrong password is not tried again at once
    [Fact]
    public async Task SendAlertAsync_DoesNotRetry_WhenLoginFails()
    {
        // Arrange
        (_settings.Smtp.Username, _settings.Smtp.Password) = ("warden", "wrong");
        _clientMock.Setup(c => c.IsEncrypted).Returns(true);
        _clientMock.Setup(c => c.AuthenticateAsync("warden", "wrong", It.IsAny<CancellationToken>()))
                   .ThrowsAsync(new AuthenticationException("535: wrong password"));
        var sut = CreateNotifier();

        // Act & Assert
        await Assert.ThrowsAsync<AuthenticationException>(() => sut.SendAlertAsync("TestPair", "Subject", "Body", [], EmailRecipientField.To));
        VerifyConnectionAttempts(1);
        Assert.Empty(_sentMessages);
    }

    // [E]RROR: The server has already accepted the email. If only the end of the connection fails, the email must not be sent again.
    [Fact]
    public async Task SendAlertAsync_SendsEmailOnlyOnce_WhenDisconnectFails()
    {
        // Arrange
        _clientMock.Setup(c => c.DisconnectAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                   .ThrowsAsync(new IOException("Connection closed"));
        var sut = CreateNotifier();

        // Act
        await sut.SendAlertAsync("TestPair", "Subject", "Body", [], EmailRecipientField.To);

        // Assert
        Assert.Single(_sentMessages);
        Assert.DoesNotContain(_logger.Entries, e => e.Level >= LogLevel.Warning);
    }

    // [B]OUNDARY: A mail server that does not answer must not block all further alerts. Each attempt may take one minute.
    // This also applies if only the connection is checked.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachAttempt_HasTimeLimit(bool onlyCheck)
    {
        // Arrange: No attempt to connect ever gets an answer
        SynchronizationContext.SetSynchronizationContext(null);
        var time = new FakeTimeProvider();
        _clientMock.Setup(c => c.ConnectAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<SecureSocketOptions>(), It.IsAny<CancellationToken>()))
                   .Returns((string _, int _, SecureSocketOptions _, CancellationToken ct) =>
                   {
                       var connection = new TaskCompletionSource();
                       ct.Register(() => connection.SetCanceled(ct));
                       return connection.Task;
                   });
        var sut = CreateNotifier(time);

        // Act & Assert
        var sending = onlyCheck ? sut.CheckConnectionAsync(CancellationToken.None) : sut.SendAlertAsync("TestPair", "Subject", "Body", [], EmailRecipientField.To);
        time.Advance(TimeSpan.FromMinutes(1) - TimeSpan.FromTicks(1));
        Assert.Empty(_logger.Entries);

        time.Advance(TimeSpan.FromTicks(1));
        await Wait.UntilAsync(() => _logger.Entries.Count > 0);
        Assert.False(sending.IsCompleted);
        Assert.Equal("The mail server cannot be used. Retrying (1/3) in 2s. Reason: The mail server did not finish within 60 seconds.",
            Assert.Single(_logger.Entries).Message);
    }

    // [B]OUNDARY: After a short problem, even the last of the three retries is enough
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task SendAlertAsync_RetriesOnFailure_AndSucceeds(int failures)
    {
        // Arrange
        FailToConnect(failures);
        var sut = CreateNotifier();

        // Act
        await sut.SendAlertAsync("TestPair", "Subject", "Body", [], EmailRecipientField.To);

        // Assert
        VerifyConnectionAttempts(failures + 1);
        Assert.Single(_sentMessages);
    }

    // [E]RROR: After three retries, the notifier gives up. The caller must learn this, otherwise the alert would be lost.
    [Fact]
    public async Task SendAlertAsync_Throws_AfterThreeRetries()
    {
        // Arrange
        FailToConnect(100);
        var sut = CreateNotifier();

        // Act & Assert
        await Assert.ThrowsAsync<IOException>(() => sut.SendAlertAsync("TestPair", "Subject", "Body", [], EmailRecipientField.To));
        VerifyConnectionAttempts(4);
        Assert.Empty(_sentMessages);

        // The log contains one entry for each retry, but no stack traces. Otherwise, a long outage would fill it.
        Assert.Equal(
            [
                "The mail server cannot be used. Retrying (1/3) in 2s. Reason: Network error",
                "The mail server cannot be used. Retrying (2/3) in 4s. Reason: Network error",
                "The mail server cannot be used. Retrying (3/3) in 8s. Reason: Network error"
            ],
            _logger.Entries.Select(e => e.Message));
        Assert.All(_logger.Entries, e => Assert.Null(e.Exception));
    }

    // [R]IGHT: The check does everything that is needed for an email, but sends none
    [Fact]
    public async Task CheckConnectionAsync_ConnectsAndLogsIn_WithoutEmail()
    {
        // Arrange
        (_settings.Smtp.Username, _settings.Smtp.Password) = ("warden", "secret");
        _clientMock.Setup(c => c.IsEncrypted).Returns(true);
        var sut = CreateNotifier();

        // Act
        await sut.CheckConnectionAsync(CancellationToken.None);

        // Assert
        VerifyConnectionAttempts(1);
        _clientMock.Verify(c => c.AuthenticateAsync("warden", "secret", It.IsAny<CancellationToken>()), Times.Once);
        _clientMock.Verify(c => c.DisconnectAsync(true, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Empty(_sentMessages);
        Assert.Empty(_logger.Entries);
    }

    // [E]RROR: Like an email, the check is repeated after a short problem. The caller gets the last error.
    [Fact]
    public async Task CheckConnectionAsync_Throws_AfterThreeRetries()
    {
        // Arrange
        FailToConnect(100);
        var sut = CreateNotifier();

        // Act & Assert
        await Assert.ThrowsAsync<IOException>(() => sut.CheckConnectionAsync(CancellationToken.None));
        VerifyConnectionAttempts(4);
    }

    // [B]OUNDARY: A failed login is not repeated, because too many of them could lock the account
    [Fact]
    public async Task CheckConnectionAsync_DoesNotRetry_WhenLoginFails()
    {
        // Arrange
        (_settings.Smtp.Username, _settings.Smtp.Password) = ("warden", "wrong");
        _clientMock.Setup(c => c.IsEncrypted).Returns(true);
        _clientMock.Setup(c => c.AuthenticateAsync("warden", "wrong", It.IsAny<CancellationToken>()))
                   .ThrowsAsync(new AuthenticationException("535: wrong password"));
        var sut = CreateNotifier();

        // Act & Assert
        await Assert.ThrowsAsync<AuthenticationException>(() => sut.CheckConnectionAsync(CancellationToken.None));
        VerifyConnectionAttempts(1);
    }

    // [I]NVERSE: When Warden is stopped, a running check ends at once. It is neither repeated nor logged.
    [Fact]
    public async Task CheckConnectionAsync_EndsAtOnce_WhenCancelled()
    {
        // Arrange: The mail server never answers
        _clientMock.Setup(c => c.ConnectAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<SecureSocketOptions>(), It.IsAny<CancellationToken>()))
                   .Returns((string _, int _, SecureSocketOptions _, CancellationToken ct) => Task.Delay(Timeout.Infinite, ct));
        using var cts = new CancellationTokenSource();
        var sut = CreateNotifier();

        // Act
        var check = sut.CheckConnectionAsync(cts.Token);
        cts.Cancel();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(TimeSpan.FromSeconds(5)));
        VerifyConnectionAttempts(1);
        Assert.Empty(_logger.Entries);
    }

    // [B]OUNDARY: If Warden is stopped at the end of the time limit, the check was cancelled. This says nothing about the mail server.
    [Fact]
    public async Task CheckConnectionAsync_CountsAsCancelled_WhenTimeLimitEndsAsWell()
    {
        // Arrange
        var time = new FakeTimeProvider();
        using var cts = new CancellationTokenSource();
        _clientMock.Setup(c => c.ConnectAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<SecureSocketOptions>(), It.IsAny<CancellationToken>()))
                   .Returns((string _, int _, SecureSocketOptions _, CancellationToken ct) =>
                   {
                       time.Advance(TimeSpan.FromMinutes(1));
                       cts.Cancel();
                       return Task.FromCanceled(ct);
                   });
        var sut = CreateNotifier(time);

        // Act & Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.CheckConnectionAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(_logger.Entries);
    }

    // [B]OUNDARY: The pauses become longer, so a short problem has enough time to pass. They take exactly 2, 4 and 8 seconds.
    [Fact]
    public async Task SendAlertAsync_Retries_ExactlyAfterGrowingPauses()
    {
        // Arrange: Without the context of the test runner, the next attempt begins directly when the clock moves
        SynchronizationContext.SetSynchronizationContext(null);
        var time = new FakeTimeProvider();
        var attempts = new List<double>();
        _clientMock.Setup(c => c.ConnectAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<SecureSocketOptions>(), It.IsAny<CancellationToken>()))
                   .Returns(() =>
                   {
                       attempts.Add((time.GetUtcNow() - time.Start).TotalSeconds);
                       return Task.FromException(new IOException("Network error"));
                   });
        var sut = CreateNotifier(time);

        // Act
        var sending = sut.SendAlertAsync("TestPair", "Subject", "Body", [], EmailRecipientField.To);
        for (var i = 0; i < 100 && !sending.IsCompleted; i++)
            time.Advance(TimeSpan.FromSeconds(0.5));

        // Assert
        await Assert.ThrowsAsync<IOException>(() => sending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal([0, 2, 6, 14], attempts);
    }
}
