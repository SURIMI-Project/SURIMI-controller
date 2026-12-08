using FluentAssertions;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Surimi;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SURIMI_controller.Services;

namespace SURIMI.Controller.Tests
{
    public class SimulationManagerFailureTests
    {
        private const string ExperimentId = "experiment";
        private const string SimulationId = "simulation";

        private readonly Mock<IMarketServiceClient> _market = new();
        private readonly Mock<IPoseidonServiceClient> _poseidon = new();
        private readonly Mock<IEcopathServiceClient> _ecopath = new();
        private readonly Mock<IFisheriesAuthorityServiceClient> _fisheriesAuthority = new();

        private async Task<SimulationManager> CreateInitialisedManagerAsync()
        {
            var manager = new SimulationManager(NullLogger<SimulationManager>.Instance, _market.Object, _poseidon.Object, _ecopath.Object, _fisheriesAuthority.Object);
            var simulation = new Grpc.Surimi.Simulation
            {
                StartDateTime = Timestamp.FromDateTime(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
                MaximumEndDateTime = Timestamp.FromDateTime(new DateTime(2020, 12, 1, 0, 0, 0, DateTimeKind.Utc)),
                TimeStep = "P1M"
            };
            await manager.InitSimulationAsync(SimulationId, ExperimentId, "scenario", null, simulation, "climate", true, CancellationToken.None);
            return manager;
        }

        private void SetupFirstStepCall(Func<Task<GetRegulationsResponse>> result) =>
            _fisheriesAuthority
                .Setup(c => c.GetRegulationsAsync(It.IsAny<GetRegulationsRequest>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .Returns(result);

        private void VerifyDownstreamSimulationCancelled()
        {
            _poseidon.Verify(c => c.CancelSimulationAsync(It.Is<CancelSimulationRequest>(r => r.SimulationId == SimulationId), CancellationToken.None), Times.Once);
            _ecopath.Verify(c => c.CancelSimulationAsync(It.Is<CancelSimulationRequest>(r => r.SimulationId == SimulationId), CancellationToken.None), Times.Once);
            _market.Verify(c => c.CancelSimulationAsync(It.Is<CancelSimulationRequest>(r => r.SimulationId == SimulationId), CancellationToken.None), Times.Once);
            _fisheriesAuthority.Verify(c => c.CancelSimulationAsync(It.Is<CancelSimulationRequest>(r => r.SimulationId == SimulationId), CancellationToken.None), Times.Once);
        }

        [Fact]
        public async Task RunSimulationAsync_StepFails_CancelsDownstreamSimulationAndRethrows()
        {
            // Arrange
            var manager = await CreateInitialisedManagerAsync();
            var cancelledRaised = false;
            manager.SimulationCancelled += (_, _) => cancelledRaised = true;
            var failure = new RpcException(new Status(StatusCode.Internal, "OutOfMemoryException"));
            SetupFirstStepCall(() => Task.FromException<GetRegulationsResponse>(failure));

            // Act
            var act = () => manager.RunSimulationAsync(SimulationId, "scenario", new RegulationDefinitionsSummary(), CancellationToken.None);

            // Assert
            (await act.Should().ThrowAsync<RpcException>()).Which.Should().BeSameAs(failure);
            VerifyDownstreamSimulationCancelled();
            cancelledRaised.Should().BeFalse();
        }

        [Fact]
        public async Task RunSimulationAsync_StepFailsAndDownstreamCancelFails_RethrowsOriginalFailure()
        {
            // Arrange
            var manager = await CreateInitialisedManagerAsync();
            var failure = new RpcException(new Status(StatusCode.Internal, "boom"));
            SetupFirstStepCall(() => Task.FromException<GetRegulationsResponse>(failure));
            _ecopath
                .Setup(c => c.CancelSimulationAsync(It.IsAny<CancelSimulationRequest>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new RpcException(new Status(StatusCode.Unavailable, "down")));

            // Act
            var act = () => manager.RunSimulationAsync(SimulationId, "scenario", new RegulationDefinitionsSummary(), CancellationToken.None);

            // Assert
            (await act.Should().ThrowAsync<RpcException>()).Which.Should().BeSameAs(failure);
        }

        [Fact]
        public async Task RunSimulationAsync_ExperimentCancelledMidCall_CancelsDownstreamAndRaisesSimulationCancelled()
        {
            // Arrange
            var manager = await CreateInitialisedManagerAsync();
            var cancelledRaised = false;
            manager.SimulationCancelled += (_, _) => cancelledRaised = true;
            using var experimentCts = new CancellationTokenSource();
            SetupFirstStepCall(() =>
            {
                // Another simulation of the experiment failed, so the experiment is cancelled during this call
                experimentCts.Cancel();
                return Task.FromException<GetRegulationsResponse>(new RpcException(new Status(StatusCode.Cancelled, "cancelled")));
            });

            // Act
            await manager.RunSimulationAsync(SimulationId, "scenario", new RegulationDefinitionsSummary(), experimentCts.Token);

            // Assert
            VerifyDownstreamSimulationCancelled();
            cancelledRaised.Should().BeTrue();
        }
    }
}
