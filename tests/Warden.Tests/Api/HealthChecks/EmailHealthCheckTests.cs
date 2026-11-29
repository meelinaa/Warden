using Microsoft.Extensions.Diagnostics.HealthChecks;
using Moq;
using Warden.Api.HealthChecks;
using Warden.Application.Notifications;

namespace Warden.Tests.Api.HealthChecks;

public class EmailHealthCheckTests
{
    private readonly Mock<IEmailNotifier> _notifierMock = new();
    private readonly EmailStatus _emailStatus;
    private readonly EmailHealthCheck _sut;

    public EmailHealthCheckTests()
    {
        _emailStatus = new EmailStatus(_notifierMock.Object);
        _sut = new EmailHealthCheck(_emailStatus);
    }

    private async Task<(HealthStatus, string?)> CheckAsync()
    {
        var result = await _sut.CheckHealthAsync(new HealthCheckContext());
        return (result.Status, result.Description);
    }

    // [R]IGHT: Right after the start, the mail server has not been checked yet. This is not a problem.
    [Fact]
    public async Task CheckHealthAsync_IsHealthy_WithoutKnownProblem()
    {
        // Act & Assert
        Assert.Equal((HealthStatus.Healthy, null), await CheckAsync());
    }

    // [E]RROR: Warden still monitors all pairs, so this is only a warning. It names the reason.
    [Fact]
    public async Task CheckHealthAsync_IsDegraded_WhenEmailsCannotBeSent()
    {
        // Arrange
        _notifierMock.Setup(n => n.CheckConnectionAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("No connection"));
        await Record.ExceptionAsync(() => _emailStatus.CheckConnectionAsync(CancellationToken.None));

        // Act & Assert
        Assert.Equal((HealthStatus.Degraded, "No emails can be sent: No connection"), await CheckAsync());
    }
}
