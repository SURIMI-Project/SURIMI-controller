using FluentAssertions;
using Grpc.Surimi;
using SURIMI_controller.Models;
using SURIMI_controller.Services;

namespace SURIMI.Controller.Tests
{
    public class ExperimentManagerTests
    {
        [Fact]
        public void ClearPendingSummaries_ShouldDropAllIncompleteBuckets()
        {
            // Arrange
            var date = new DateTime(2014, 11, 1);
            var experiment = new Experiment { SimulationIds = ["a", "b"] };
            experiment.BiomassSummary[date] = new() { ["a"] = new BiomassSummary(), ["b"] = null };
            experiment.SalesSummary[date] = new() { ["a"] = new SalesSummary(), ["b"] = null };
            experiment.SimulateStepCalled[date] = new() { ["a"] = true, ["b"] = null };

            // Act
            ExperimentManager.ClearPendingSummaries(experiment);

            // Assert
            experiment.BiomassSummary.Should().BeEmpty();
            experiment.SalesSummary.Should().BeEmpty();
            experiment.SimulateStepCalled.Should().BeEmpty();
        }
    }
}
