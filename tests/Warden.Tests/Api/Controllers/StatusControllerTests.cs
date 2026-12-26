using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Warden.Api.Contracts;
using Warden.Api.Controllers;
using Warden.Application.Monitoring;
using Warden.Application.Storage;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Api.Controllers;

public class StatusControllerTests
{
    private readonly PairManager _pairManager;
    private readonly PairHistory _history = new(new FakeHistoryStore(), NullLogger<PairHistory>.Instance);
    private readonly StatusController _sut;

    public StatusControllerTests()
    {
        _pairManager = new PairManager();
        _sut = new StatusController(_pairManager, _history);
    }

    private PairStateMachine CreateDummyMachine(string name)
    {
        return new PairStateMachine(
            name,
            Mock.Of<IMonitorTarget>(),
            Mock.Of<IMonitorTarget>()
        );
    }

    // [R]IGHT: GetAll returns all registered machines
    [Fact]
    public void GetAll_ReturnsAllMachinesAsDtos()
    {
        // Arrange
        _pairManager.Register("Pair1", CreateDummyMachine("Pair1"));
        _pairManager.Register("Pair2", CreateDummyMachine("Pair2"));

        // Act
        var result = _sut.GetAll();

        // Assert
        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var dtos = Assert.IsAssignableFrom<IEnumerable<PairStatusDto>>(okResult.Value).ToList();

        Assert.Equal(2, dtos.Count);
        Assert.Contains(dtos, d => d.PairName == "Pair1");
        Assert.Contains(dtos, d => d.PairName == "Pair2");
    }

    // [R]IGHT: GetByName returns specific machine
    [Fact]
    public void GetByName_ReturnsSpecificMachineDto_WhenExists()
    {
        // Arrange
        _pairManager.Register("Pair1", CreateDummyMachine("Pair1"));

        // Act
        var result = _sut.GetByName("Pair1");

        // Assert
        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var dto = Assert.IsType<PairStatusDto>(okResult.Value);

        Assert.Equal("Pair1", dto.PairName);
    }

    // [B]OUNDARY: GetByName returns NotFound when missing
    [Fact]
    public void GetByName_ReturnsNotFound_WhenDoesNotExist()
    {
        // Act
        var result = _sut.GetByName("UnknownPair");

        // Assert
        var notFoundResult = Assert.IsType<NotFoundObjectResult>(result.Result);
        Assert.Contains("No monitor pair with name 'UnknownPair' found", notFoundResult.Value?.ToString());
    }

    // [R]IGHT: GetHistory returns the newest changes of this pair
    [Fact]
    public void GetHistory_ReturnsNewestChangesOfThePair()
    {
        // Arrange
        _pairManager.Register("Pair1", CreateDummyMachine("Pair1"));
        _history.Add(new HistoryEntry("Pair1", DateTimeOffset.UnixEpoch, PairState.Startup, PairState.Healthy, "First"));
        _history.Add(new HistoryEntry("Pair1", DateTimeOffset.UnixEpoch.AddHours(1), PairState.Healthy, PairState.Degraded, "Second"));
        _history.Add(new HistoryEntry("Pair1", DateTimeOffset.UnixEpoch.AddHours(2), PairState.Degraded, PairState.FallbackActive, "Third"));
        _history.Add(new HistoryEntry("Pair2", DateTimeOffset.UnixEpoch.AddHours(3), PairState.Startup, PairState.Healthy, "Other pair"));

        // Act
        var result = _sut.GetHistory("Pair1", limit: 2);

        // Assert
        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(
            [
                new StateChangeDto(DateTimeOffset.UnixEpoch.AddHours(2), "Degraded", "FallbackActive", "Third"),
                new StateChangeDto(DateTimeOffset.UnixEpoch.AddHours(1), "Healthy", "Degraded", "Second")
            ],
            Assert.IsAssignableFrom<IEnumerable<StateChangeDto>>(okResult.Value));
    }

    // [B]OUNDARY: A pair that is no longer configured may still have a history, but it is not shown any more
    [Fact]
    public void GetHistory_ReturnsNotFound_WhenPairDoesNotExist()
    {
        // Arrange
        _history.Add(new HistoryEntry("OldPair", DateTimeOffset.UnixEpoch, PairState.Startup, PairState.Healthy, ""));

        // Act
        var result = _sut.GetHistory("OldPair");

        // Assert
        var notFoundResult = Assert.IsType<NotFoundObjectResult>(result.Result);
        Assert.Contains("No monitor pair with name 'OldPair' found", notFoundResult.Value?.ToString());
    }
}
