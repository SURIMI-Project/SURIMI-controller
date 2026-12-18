using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Surimi;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using SURIMI_gui.Services;

namespace SURIMI.Controller.Tests
{
    public class SurimiGUIServiceTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task GetSimulationsAsync_UsesEndpointMatchingExperimentIds(bool hasExperimentIds)
        {
            // Arrange
            using var cancellation = new CancellationTokenSource();
            var client = new Mock<ControllerService.ControllerServiceClient>(MockBehavior.Strict);
            var status = new SimulationStatus
            {
                SimulationId = "simulation-1",
                ExperimentId = "experiment-1",
                ScenarioName = "scenario",
                StartDateTime = Timestamp.FromDateTime(DateTime.UnixEpoch),
                EndDateTime = Timestamp.FromDateTime(DateTime.UnixEpoch.AddDays(1))
            };
            if (hasExperimentIds)
            {
                var response = new GetSimulationStatusesResponse { SimulationStatuses = { status } };
                client.Setup(c => c.GetSimulationStatusesAsync(
                    It.Is<GetSimulationStatusesRequest>(r => r.ExperimentIds.SequenceEqual(new[] { "experiment-1", "experiment-2" })),
                    null, null, cancellation.Token)).Returns(CreateCall(response));
            }
            else
            {
                var response = new GetAllSimulationStatusesResponse { SimulationStatuses = { status } };
                client.Setup(c => c.GetAllSimulationStatusesAsync(
                    It.IsAny<GetAllSimulationStatusesRequest>(), null, null, cancellation.Token)).Returns(CreateCall(response));
            }

            var enumerations = 0;
            IEnumerable<string> Ids()
            {
                enumerations++;
                if (hasExperimentIds)
                {
                    yield return "experiment-1";
                    yield return "experiment-2";
                }
            }

            var service = new SurimiGUIService(client.Object, Mock.Of<ILogger<SurimiGUIService>>());

            // Act
            var result = await service.GetSimulationsAsync(Ids(), cancellation.Token);

            // Assert
            var actual = Assert.Single(result);
            Assert.Equal(status.SimulationId, actual.SimulationId);
            Assert.Equal(status.ExperimentId, actual.ExperimentId);
            Assert.Equal(status.ScenarioName, actual.ScenarioName);
            Assert.Equal(status.StartDateTime.ToDateTime(), actual.StartDateTime);
            Assert.Equal(status.EndDateTime.ToDateTime(), actual.EndDateTime);
            Assert.Equal(1, enumerations);
            client.VerifyAll();
        }

        [Fact]
        public async Task HcrDefaultsAndSubmission_PreserveSpeciesAndSendOnlySelectedEdits()
        {
            // Arrange
            using var cancellation = new CancellationTokenSource();
            var species = new Species { SpeciesCode = "COD", LengthClass = "large", Age = "3", LifeStage = "adult" };
            var response = new GetInitialHCRDataResponse
            {
                InitialHcrDataSummary = new InitialHCRDataSummary
                {
                    InitialHcrData =
                    {
                        new InitialHCRData { Species = species, DefaultBiomassLimit = 10, DefaultBiomassBase = 40, DefaultFMax = 0.3 },
                        new InitialHCRData { Species = new Species { SpeciesCode = "HAD" }, DefaultBiomassLimit = 1, DefaultBiomassBase = 2, DefaultFMax = 0.2 },
                        new InitialHCRData { Species = new Species { SpeciesCode = "WHG" } }
                    }
                }
            };
            SubmitExperimentRequest? submitted = null;
            var client = new Mock<ControllerService.ControllerServiceClient>();
            client.Setup(c => c.GetInitialHCRDataAsync(It.Is<GetInitialHCRDataRequest>(r => r.ScenarioName == "scenario"), null, null, cancellation.Token))
                .Returns(CreateCall(response));
            client.Setup(c => c.SubmitExperimentAsync(It.IsAny<SubmitExperimentRequest>(), null, null, cancellation.Token))
                .Callback<SubmitExperimentRequest, Metadata, DateTime?, CancellationToken>((request, _, _, _) => submitted = request)
                .Returns(CreateCall(new SubmitExperimentResponse { ExperimentId = "experiment" }));
            var service = new SurimiGUIService(client.Object, Mock.Of<ILogger<SurimiGUIService>>());

            // Act
            var earliestDefaultYear = DateTime.Now.Year + 1;
            var rules = await service.GetInitialHCRDataAsync("scenario", cancellation.Token);
            var latestDefaultYear = DateTime.Now.Year + 1;
            Assert.All(rules, rule =>
            {
                Assert.False(rule.Selected);
                Assert.InRange(rule.Year, earliestDefaultYear, latestDefaultYear);
            });
            Assert.Equal(species, rules[0].Species);
            Assert.NotSame(species, rules[0].Species);
            Assert.Equal(10, rules[0].BiomassLimit);
            Assert.Equal(40, rules[0].BiomassBase);
            Assert.Equal(0.3, rules[0].FMax);
            rules[0].Selected = true;
            rules[0].Year = 2042;
            rules[0].BiomassLimit = 11;
            rules[0].BiomassBase = 44;
            rules[0].FMax = 0.4;
            rules[1].Selected = true;
            rules[1].Year = 2050;
            var config = new SURIMI_gui.Models.ExperimentConfig { ScenarioName = "scenario", ClimateScenario = "climate", ExperimentId = "experiment", HarvestControlRules = rules };
            var result = await service.Submit(config, cancellation.Token);

            // Assert
            Assert.Equal("experiment", result);
            Assert.NotNull(submitted);
            Assert.Equal("scenario", submitted.ScenarioName);
            Assert.Equal("climate", submitted.ClimateScenario);
            var targets = submitted.RegulationsDefinitionsSummary.TargetFishingMortalities;
            Assert.Equal(2, targets.Count);
            var target = targets[0];
            Assert.Equal(species, target.Species);
            Assert.NotSame(rules[0].Species, target.Species);
            Assert.Equal(2042, target.StartYear);
            Assert.Equal(11, target.BiomassLimit);
            Assert.Equal(44, target.BiomassBase);
            Assert.Equal(0.4, target.FMax);
            Assert.Equal("HAD", targets[1].Species.SpeciesCode);
            Assert.Equal(2050, targets[1].StartYear);
            client.VerifyAll();
        }

        [Theory]
        [InlineData(-1, false)]
        [InlineData(0, false)]
        [InlineData(1, true)]
        [InlineData(int.MaxValue, true)]
        public void ExperimentConfig_ValidatesRuleYears(int year, bool expectedValid)
        {
            // Arrange
            var rule = new SURIMI_gui.Models.HarvestControlRule { Species = new Species { SpeciesCode = "COD" }, Year = year };
            var config = new SURIMI_gui.Models.ExperimentConfig { HarvestControlRules = [rule] };
            using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
            var editContext = new EditContext(config);
            using var validation = editContext.EnableDataAnnotationsValidation(services);

            // Act
            var valid = editContext.Validate();

            // Assert
            Assert.Equal(expectedValid, valid);
            if (!expectedValid)
            {
                var error = Assert.Single(editContext.GetValidationMessages());
                Assert.Contains("COD", error);
                Assert.Contains("greater than zero", error);
                rule.Year = 2027;
                Assert.True(editContext.Validate());
                Assert.Empty(editContext.GetValidationMessages());
            }
        }

        [Fact]
        public async Task Submit_WithNoSelectedRules_SendsEmptySummary()
        {
            // Arrange
            SubmitExperimentRequest? submitted = null;
            var client = new Mock<ControllerService.ControllerServiceClient>();
            client.Setup(c => c.SubmitExperimentAsync(It.IsAny<SubmitExperimentRequest>(), null, null, CancellationToken.None))
                .Callback<SubmitExperimentRequest, Metadata, DateTime?, CancellationToken>((request, _, _, _) => submitted = request)
                .Returns(CreateCall(new SubmitExperimentResponse { ExperimentId = "experiment" }));
            var service = new SurimiGUIService(client.Object, Mock.Of<ILogger<SurimiGUIService>>());
            var config = new SURIMI_gui.Models.ExperimentConfig
            {
                HarvestControlRules = [new SURIMI_gui.Models.HarvestControlRule { Species = new Species { SpeciesCode = "COD" } }]
            };

            // Act
            await service.Submit(config, CancellationToken.None);

            // Assert
            Assert.NotNull(submitted);
            Assert.Empty(submitted.RegulationsDefinitionsSummary.TargetFishingMortalities);
        }

        [Fact]
        public async Task GetInitialHCRDataAsync_RejectsMissingSummary()
        {
            // Arrange
            var client = new Mock<ControllerService.ControllerServiceClient>();
            client.Setup(c => c.GetInitialHCRDataAsync(It.IsAny<GetInitialHCRDataRequest>(), null, null, CancellationToken.None))
                .Returns(CreateCall(new GetInitialHCRDataResponse()));
            var service = new SurimiGUIService(client.Object, Mock.Of<ILogger<SurimiGUIService>>());

            // Act & Assert
            await Assert.ThrowsAsync<InvalidDataException>(() => service.GetInitialHCRDataAsync("scenario", CancellationToken.None));
        }

        private static AsyncUnaryCall<T> CreateCall<T>(T response) => new(
            Task.FromResult(response), Task.FromResult(new Metadata()),
            () => Status.DefaultSuccess, () => new Metadata(), () => { });
    }
}
