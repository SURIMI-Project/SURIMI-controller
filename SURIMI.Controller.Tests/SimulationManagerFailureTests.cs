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

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CancelSimulationAsync_RepeatedRequests_CleansUpAndRaisesEventOnce(bool concurrent)
        {
            // Arrange
            var manager = await CreateInitialisedManagerAsync();
            var stepStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelledEvents = new List<SURIMI_controller.Models.ExperimentEventArgs>();
            manager.SimulationCancelled += (_, e) => cancelledEvents.Add(e);
            _fisheriesAuthority
                .Setup(c => c.GetRegulationsAsync(It.IsAny<GetRegulationsRequest>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .Returns(async (GetRegulationsRequest request, DateTime date, CancellationToken token) =>
                {
                    stepStarted.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return new GetRegulationsResponse();
                });
            var runTask = manager.RunSimulationAsync(SimulationId, "scenario", new RegulationDefinitionsSummary(), CancellationToken.None);

            // Act
            await stepStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (concurrent)
            {
                await Task.WhenAll(Enumerable.Range(0, 10)
                    .Select(_ => Task.Run(() => manager.CancelSimulationAsync(SimulationId))));
            }
            else
            {
                await manager.CancelSimulationAsync(SimulationId);
                await manager.CancelSimulationAsync(SimulationId);
            }
            await runTask.WaitAsync(TimeSpan.FromSeconds(10));
            await manager.CancelSimulationAsync(SimulationId);

            // Assert
            VerifyDownstreamSimulationCancelled();
            var cancelled = cancelledEvents.Should().ContainSingle().Subject;
            cancelled.ExperimentId.Should().Be(ExperimentId);
            cancelled.SimulationId.Should().Be(SimulationId);
            cancelled.Token.Should().Be(CancellationToken.None);
        }

        [Theory]
        [InlineData("unknown", "It is not found")]
        [InlineData(SimulationId, "It is not started")]
        public async Task CancelSimulationAsync_InvalidSimulation_StillRejectsRequest(string simulationId, string detail)
        {
            // Arrange
            var manager = await CreateInitialisedManagerAsync();

            // Act
            var act = () => manager.CancelSimulationAsync(simulationId);

            // Assert
            var exception = (await act.Should().ThrowAsync<RpcException>()).Which;
            exception.StatusCode.Should().Be(StatusCode.Internal);
            exception.Status.Detail.Should().Contain(detail);
            _ecopath.Verify(c => c.CancelSimulationAsync(It.IsAny<CancelSimulationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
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
