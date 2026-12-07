using FluentAssertions;
using Grpc.Surimi;
using SURIMI_controller.Services;

namespace SURIMI.Controller.Tests
{
    public class SimulationManagerTests
    {
        private static FishingActivitySummary MakeFishingActivity(string model, double ratio) => new()
        {
            FishingActivities =
            {
                new FishingActivity { FleetSegment = new FleetSegment { GearCode = "OTB", Model = model }, FishingActivityRatio = ratio }
            }
        };

        [Fact]
        public void CombineSummaries_WithBothSummaries_ShouldConcatenateEntriesWithoutMutatingInputs()
        {
            // Arrange
            var ecopath = MakeFishingActivity("ECOPATH", 0.2);
            var poseidon = MakeFishingActivity("POSEIDON", 0.7);

            // Act
            var combined = SimulationManager.CombineSummaries(ecopath, poseidon);

            // Assert
            combined.FishingActivities.Select(a => (a.FleetSegment.Model, a.FishingActivityRatio))
                .Should().Equal(("ECOPATH", 0.2), ("POSEIDON", 0.7));
            ecopath.FishingActivities.Should().HaveCount(1);
            poseidon.FishingActivities.Should().HaveCount(1);
        }

        [Fact]
        public void CombineSummaries_WithNulls_ShouldReturnNonNullSummary()
        {
            // Arrange
            var ecopath = MakeFishingActivity("ECOPATH", 0.2);

            // Act
            var onlyFirst = SimulationManager.CombineSummaries(ecopath, null);
            var bothNull = SimulationManager.CombineSummaries<SalesSummary>(null, null);

            // Assert
            onlyFirst.Should().Be(ecopath);
            bothNull.Should().NotBeNull();
            bothNull.MarketSales.Should().BeEmpty();
        }

        [Fact]
        public void CombineSummaries_AggregatedAcrossSimulations_ShouldKeepModelsSeparate()
        {
            // Arrange
            var sim1 = SimulationManager.CombineSummaries(MakeFishingActivity("ECOPATH", 0.2), MakeFishingActivity("POSEIDON", 0.6));
            var sim2 = SimulationManager.CombineSummaries(MakeFishingActivity("ECOPATH", 0.4), MakeFishingActivity("POSEIDON", 0.8));

            // Act
            var result = new AggregatorService().AddAggregateFishingActivity([sim1, sim2]);

            // Assert
            result.FishingActivitiesStatistics.Should().HaveCount(2);
            result.FishingActivitiesStatistics.Single(s => s.FleetSegment.Model == "ECOPATH").FishingActivityRatio.Mean.Should().BeApproximately(0.3, 1e-9);
            result.FishingActivitiesStatistics.Single(s => s.FleetSegment.Model == "POSEIDON").FishingActivityRatio.Mean.Should().BeApproximately(0.7, 1e-9);
        }
    }
}
