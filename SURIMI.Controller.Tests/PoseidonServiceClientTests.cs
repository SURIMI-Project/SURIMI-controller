using FluentAssertions;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.ClientFactory;
using Grpc.Surimi;
using Microsoft.Extensions.Logging;
using Moq;
using SURIMI_controller.Services;

namespace SURIMI.Controller.Tests
{
    public class PoseidonServiceClientTests
    {
        private readonly Mock<FisheryService.FisheryServiceClient> _fisheryClient =
            new(MockBehavior.Strict, Mock.Of<CallInvoker>());
        private readonly PoseidonServiceClient _sut;

        public PoseidonServiceClientTests()
        {
            var factory = new Mock<GrpcClientFactory>();
            factory.Setup(f => f.CreateClient<FisheryService.FisheryServiceClient>("Poseidon"))
                .Returns(_fisheryClient.Object);
            _sut = new PoseidonServiceClient(factory.Object, Mock.Of<ILogger<PoseidonServiceClient>>());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GetSummaries_WithoutPoseidon_ReturnsEmptySummariesAndRequestedIntervals(bool initialise)
        {
            // Arrange
            const string simulationId = "no-poseidon";
            if (initialise)
            {
                var tasks = new List<Task<InitialiseSimulationResponse>>();
                _ = _sut.AddInitialise(tasks, new InitialiseSimulationRequest
                {
                    SimulationId = simulationId,
                    Simulation = new Simulation()
                });
                tasks.Should().BeEmpty();
            }
            var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).ToTimestamp();
            var end = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc).ToTimestamp();

            // Act
            var catchDisposition = await _sut.GetCatchDispositionAsync(new GetCatchDispositionRequest
            {
                SimulationId = simulationId,
                StartDateTime = start,
                EndDateTime = end
            }, start.ToDateTime(), CancellationToken.None);
            var fishingActivity = await _sut.GetFishingActivityAsync(new GetFishingActivityRequest
            {
                SimulationId = simulationId,
                StartDateTime = start,
                EndDateTime = end
            }, start.ToDateTime(), CancellationToken.None);
            var sales = await _sut.GetSalesAsync(new GetSalesRequest
            {
                SimulationId = simulationId,
                StartDateTime = start,
                EndDateTime = end
            }, start.ToDateTime(), CancellationToken.None);

            // Assert
            catchDisposition.SimulationId.Should().Be(simulationId);
            catchDisposition.StartDateTime.Should().Be(start);
            catchDisposition.EndDateTime.Should().Be(end);
            catchDisposition.CatchDispositionSummary.Should().Be(new CatchDispositionSummary());
            catchDisposition.CatchDispositionSummary.DispositionGrids.Should().BeEmpty();
            fishingActivity.SimulationId.Should().Be(simulationId);
            fishingActivity.StartDateTime.Should().Be(start);
            fishingActivity.EndDateTime.Should().Be(end);
            fishingActivity.FishingActivitySummary.Should().Be(new FishingActivitySummary());
            sales.SimulationId.Should().Be(simulationId);
            sales.StartDateTime.Should().Be(start);
            sales.EndDateTime.Should().Be(end);
            sales.SalesSummary.Should().Be(new SalesSummary());
            _fisheryClient.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task GetCatchDisposition_WithPoseidon_ForwardsRequestAndCancellationAndPreservesResponse()
        {
            // Arrange
            const string simulationId = "with-poseidon";
            var initialise = new InitialiseSimulationRequest
            {
                SimulationId = simulationId,
                Simulation = new Simulation
                {
                    Items = new()
                    {
                        FleetSegments = { new FleetSegment { Model = "POSEIDON" } }
                    }
                }
            };
            _fisheryClient.Setup(c => c.InitialiseSimulationAsync(initialise, null, null, It.IsAny<CancellationToken>()))
                .Returns(CreateCall(new InitialiseSimulationResponse { SimulationId = simulationId }));
            var tasks = new List<Task<InitialiseSimulationResponse>>();
            _ = _sut.AddInitialise(tasks, initialise);
            await Task.WhenAll(tasks);
            using var cts = new CancellationTokenSource();
            var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var request = new GetCatchDispositionRequest
            {
                SimulationId = simulationId,
                StartDateTime = start.ToTimestamp(),
                EndDateTime = start.AddMonths(1).ToTimestamp()
            };
            var response = new GetCatchDispositionResponse
            {
                SimulationId = simulationId,
                StartDateTime = request.StartDateTime,
                EndDateTime = request.EndDateTime,
                CatchDispositionSummary = new CatchDispositionSummary
                {
                    DispositionGrids = { new DispositionGrid() }
                }
            };
            _fisheryClient.Setup(c => c.GetCatchDispositionAsync(request, null, null, cts.Token))
                .Returns(CreateCall(response));

            // Act
            var result = await _sut.GetCatchDispositionAsync(request, start, cts.Token);

            // Assert
            result.Should().BeSameAs(response);
            result.CatchDispositionSummary.DispositionGrids.Should().ContainSingle();
            _fisheryClient.Verify(c => c.GetCatchDispositionAsync(request, null, null, cts.Token), Times.Once);
        }

        private static AsyncUnaryCall<T> CreateCall<T>(T response) => new(
            Task.FromResult(response),
            Task.FromResult(new Metadata()),
            () => Status.DefaultSuccess,
            () => new Metadata(),
            () => { });
    }
}
