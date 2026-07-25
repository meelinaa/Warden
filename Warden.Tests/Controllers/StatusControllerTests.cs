using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Warden.Controllers;
using Warden.Models;
using Warden.Monitoring;
using Warden.Notification;
using Warden.StateMachine;
using Xunit;

namespace Warden.Tests.Controllers
{
    public class StatusControllerTests
    {
        private readonly PairManager _pairManager;
        private readonly StatusController _sut;

        public StatusControllerTests()
        {
            _pairManager = new PairManager();
            _sut = new StatusController(_pairManager);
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
    }
}
