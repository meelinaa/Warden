using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using Moq;
using Warden.Application.Configuration;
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

    private SmtpEmailNotifier CreateNotifier() => new(Options.Create(_settings), _logger, () => _clientMock.Object, _ => TimeSpan.Zero);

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
        => _clientMock.Verify(c => c.ConnectAsync("localhost", 1025, SecureSocketOptions.None, It.IsAny<CancellationToken>()), Times.Exactly(times));

    // [R]IGHT: Happy path sends email correctly
    [Fact]
    public async Task SendAlertAsync_SendsEmailSuccessfully()
    {
        // Arrange
        var sut = CreateNotifier();

        // Act
        await sut.SendAlertAsync("TestPair", "Subject", "Body");

        // Assert
        VerifyConnectionAttempts(1);
        _clientMock.Verify(c => c.DisconnectAsync(true, It.IsAny<CancellationToken>()), Times.Once);

        var message = Assert.Single(_sentMessages);
        Assert.Equal("[Warden] TestPair: Subject", message.Subject);
        Assert.Equal("\"Warden Monitor\" <from@test.com>", message.From.ToString());
        Assert.Equal("\"Admin\" <to@test.com>", message.To.ToString());
        Assert.Equal("Body", message.TextBody);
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
        await sut.SendAlertAsync("TestPair", "Subject", "Body");

        // Assert
        VerifyConnectionAttempts(failures + 1);
        Assert.Single(_sentMessages);
    }

    // [E]RROR: After three retries, the notifier gives up
    [Fact]
    public async Task SendAlertAsync_GivesUp_AfterThreeRetries()
    {
        // Arrange
        FailToConnect(100);
        var sut = CreateNotifier();

        // Act
        await sut.SendAlertAsync("TestPair", "Subject", "Body");

        // Assert
        VerifyConnectionAttempts(4);
        Assert.Empty(_sentMessages);
        Assert.Single(_logger.Entries, e => e.Level == LogLevel.Error);
    }

    // [R]IGHT: The pauses become longer, so a short problem has enough time to pass
    [Fact]
    public void GetRetryPause_DoublesEachTime()
    {
        // Act
        var pauses = new[] { 1, 2, 3 }.Select(SmtpEmailNotifier.GetRetryPause);

        // Assert
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8)], pauses);
    }
}
