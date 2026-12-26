using Moq;
using Warden.Application.Monitoring;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Application.Monitoring;

public class PairManagerTests
{
    private readonly PairManager _sut;

    public PairManagerTests()
    {
        _sut = new PairManager();
    }

    // [R]IGHT: Happy Path
    [Fact]
    public void Register_And_Get_WorksCorrectly()
    {
        // Arrange
        var machine = new PairStateMachine("TestPair", Mock.Of<IMonitorTarget>(), Mock.Of<IMonitorTarget>());

        // Act
        _sut.Register("TestPair", machine);
        var result = _sut.Get("TestPair");

        // Assert
        Assert.NotNull(result);
        Assert.Equal("TestPair", result!.Name);
    }

    // [R]IGHT: GetAll returns all elements
    [Fact]
    public void GetAll_ReturnsAllRegisteredMachines()
    {
        // Arrange
        _sut.Register("Pair1", new PairStateMachine("Pair1", Mock.Of<IMonitorTarget>(), Mock.Of<IMonitorTarget>()));
        _sut.Register("Pair2", new PairStateMachine("Pair2", Mock.Of<IMonitorTarget>(), Mock.Of<IMonitorTarget>()));

        // Act
        var all = _sut.GetAll().ToList();

        // Assert
        Assert.Equal(2, all.Count);
        Assert.Contains(all, m => m.Name == "Pair1");
        Assert.Contains(all, m => m.Name == "Pair2");
    }

    // [B]OUNDARY: Overwriting existing pair
    [Fact]
    public void Register_ExistingName_OverwritesMachine()
    {
        // Arrange
        var machine1 = new PairStateMachine("TestPair", Mock.Of<IMonitorTarget>(), Mock.Of<IMonitorTarget>());
        var machine2 = new PairStateMachine("TestPair", Mock.Of<IMonitorTarget>(), Mock.Of<IMonitorTarget>());

        _sut.Register("TestPair", machine1);

        // Act
        _sut.Register("TestPair", machine2); // Overwrite

        // Assert
        var result = _sut.Get("TestPair");
        Assert.Same(machine2, result); // Must be the new instance
    }

    // [B]OUNDARY: Getting non-existent returns null
    [Fact]
    public void Get_NonExistentName_ReturnsNull()
    {
        // Act
        var result = _sut.Get("DoesNotExist");

        // Assert
        Assert.Null(result);
    }

    // [R]IGHT: Pair names are unique regardless of upper and lower case, so the API finds a pair with any spelling
    [Fact]
    public void Get_IgnoresUpperAndLowerCase()
    {
        // Arrange
        var machine = new PairStateMachine("Shop", Mock.Of<IMonitorTarget>(), Mock.Of<IMonitorTarget>());
        _sut.Register("Shop", machine);

        // Act & Assert
        Assert.Same(machine, _sut.Get("SHOP"));
        Assert.Same(machine, _sut.Get("shop"));
    }

    // [R]IGHT: A pair that is no longer monitored is no longer shown
    [Fact]
    public void Remove_RemovesPair()
    {
        // Arrange
        _sut.Register("Shop", new PairStateMachine("Shop", Mock.Of<IMonitorTarget>(), Mock.Of<IMonitorTarget>()));
        _sut.Register("Payment", new PairStateMachine("Payment", Mock.Of<IMonitorTarget>(), Mock.Of<IMonitorTarget>()));

        // Act
        _sut.Remove("shop");

        // Assert
        Assert.Null(_sut.Get("Shop"));
        Assert.Equal(["Payment"], _sut.GetAll().Select(machine => machine.Name));
    }
}
