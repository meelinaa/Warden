using Warden.Application.Configuration;
using Moq;
using Warden.Application.Notifications;

namespace Warden.Tests.Application.Notifications;

public class EmailStatusTests
{
    private readonly Mock<IEmailNotifier> _notifierMock = new();
    private readonly EmailStatus _sut;

    public EmailStatusTests() => _sut = new EmailStatus(_notifierMock.Object);

    private void SetupSend(params Exception?[] results)
    {
        var sequence = _notifierMock.SetupSequence(n => n.SendAlertAsync("Shop", "Subject", "Body", It.IsAny<IReadOnlyList<string>>(), It.IsAny<EmailRecipientField>()));
        foreach (var error in results)
            sequence = sequence.Returns(error is null ? Task.CompletedTask : Task.FromException(error));
    }

    private async Task<Exception?> SendAsync() => await Record.ExceptionAsync(() => _sut.SendAlertAsync("Shop", "Subject", "Body", [], EmailRecipientField.To));

    // [R]IGHT: The last result counts, no matter whether it comes from a check or an email
    [Fact]
    public async Task Problem_ShowsLastResult()
    {
        // Arrange
        _notifierMock.SetupSequence(n => n.CheckConnectionAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("No connection"))
            .Returns(Task.CompletedTask);
        SetupSend(new IOException("Login failed"), null);
        var problems = new List<string?> { _sut.Problem };

        // Act
        await Record.ExceptionAsync(() => _sut.CheckConnectionAsync(CancellationToken.None));
        problems.Add(_sut.Problem);
        await SendAsync();
        problems.Add(_sut.Problem);
        await _sut.CheckConnectionAsync(CancellationToken.None);
        problems.Add(_sut.Problem);
        await SendAsync();
        problems.Add(_sut.Problem);

        // Assert
        Assert.Equal([null, "No connection", "Login failed", null, null], problems);
    }

    // [C]ROSS-CHECK: A successful email also proves that the mail server works again
    [Fact]
    public async Task Problem_IsNull_AfterSuccessfulEmail()
    {
        // Arrange
        SetupSend(new IOException("No connection"), null);
        await SendAsync();
        var problemBefore = _sut.Problem;

        // Act
        await SendAsync();

        // Assert
        Assert.Equal(("No connection", null), (problemBefore, _sut.Problem));
    }

    // [E]RROR: The caller still gets every error, so a failed email is sent again
    [Fact]
    public async Task Errors_ReachCaller()
    {
        // Arrange
        var sendError = new IOException("No connection");
        var checkError = new IOException("Login failed");
        SetupSend(sendError);
        _notifierMock.Setup(n => n.CheckConnectionAsync(It.IsAny<CancellationToken>())).ThrowsAsync(checkError);

        // Act
        var errors = (await SendAsync(), await Record.ExceptionAsync(() => _sut.CheckConnectionAsync(CancellationToken.None)));

        // Assert
        Assert.Equal((sendError, checkError), errors);
    }

    // [B]OUNDARY: If the mail server rejects an email, it does work. Only this email is the problem.
    [Fact]
    public async Task Problem_IsNull_WhenEmailIsRejected()
    {
        // Arrange
        SetupSend(new IOException("No connection"), new EmailRejectedException("Spam", new IOException()));
        await SendAsync();

        // Act
        var error = await SendAsync();

        // Assert
        Assert.IsType<EmailRejectedException>(error);
        Assert.Null(_sut.Problem);
    }

    // [B]OUNDARY: A check that ends because Warden is stopping says nothing about the mail server
    [Fact]
    public async Task Problem_StaysTheSame_WhenCheckIsCancelled()
    {
        // Arrange
        _notifierMock.SetupSequence(n => n.CheckConnectionAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("No connection"))
            .ThrowsAsync(new OperationCanceledException());
        await Record.ExceptionAsync(() => _sut.CheckConnectionAsync(CancellationToken.None));

        // Act
        var error = await Record.ExceptionAsync(() => _sut.CheckConnectionAsync(CancellationToken.None));

        // Assert
        Assert.IsType<OperationCanceledException>(error);
        Assert.Equal("No connection", _sut.Problem);
    }

    // [C]ROSS-CHECK: A check can be cancelled
    [Fact]
    public async Task CheckConnectionAsync_PassesTokenOn()
    {
        // Arrange
        using var cts = new CancellationTokenSource();

        // Act
        await _sut.CheckConnectionAsync(cts.Token);

        // Assert
        _notifierMock.Verify(n => n.CheckConnectionAsync(cts.Token), Times.Once);
    }
}
