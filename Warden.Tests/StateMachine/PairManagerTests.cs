using System.Linq;
using Moq;
using Warden.Monitoring;
using Warden.StateMachine;
using Xunit;

namespace Warden.Tests.StateMachine
{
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

        // [B]OUNDARY: Empty string key
        [Fact]
        public void Register_And_Get_WithEmptyString_Works()
        {
            // Arrange
            var machine = new PairStateMachine("", Mock.Of<IMonitorTarget>(), Mock.Of<IMonitorTarget>());

            // Act
            _sut.Register("", machine);
            var result = _sut.Get("");

            // Assert
            Assert.NotNull(result);
            Assert.Equal("", result!.Name);
        }
    }
}
