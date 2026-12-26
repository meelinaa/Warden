using Warden.Application.Monitoring;

namespace Warden.Tests.Application.Monitoring;

public class StatusFeedTests
{
    private readonly StatusFeed _sut = new();

    // [R]IGHT: Whoever waits for a change learns about the next one
    [Fact]
    public void Notify_CompletesTheCurrentWait_AndBeginsANewOne()
    {
        // Arrange
        var first = _sut.NextChange;

        // Act
        _sut.Notify();

        // Assert
        Assert.True(first.IsCompletedSuccessfully);
        Assert.False(_sut.NextChange.IsCompleted);
    }

    // [B]OUNDARY: Without a change, nobody is woken up
    [Fact]
    public void NextChange_IsNotCompleted_WithoutNotification()
    {
        // Act & Assert
        Assert.False(_sut.NextChange.IsCompleted);
        Assert.Same(_sut.NextChange, _sut.NextChange);
    }
}
