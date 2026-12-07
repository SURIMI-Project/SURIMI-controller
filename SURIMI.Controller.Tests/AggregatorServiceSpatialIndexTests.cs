using FluentAssertions;
using Grpc.Surimi;
using MathNet.Numerics.Statistics;
using SURIMI_controller.Services;

namespace SURIMI.Controller.Tests;

public class AggregatorServiceSpatialIndexTests
{
    [Theory]
    [InlineData(3.4, 6.7)]
    [InlineData(0.0, -0.0)]
    [InlineData(double.PositiveInfinity, double.NegativeInfinity)]
    [InlineData(double.NaN, 6.7)]
    [InlineData(3.4, double.NaN)]
    public void SpatialAggregation_WithDuplicateCoordinates_ShouldKeepFirstMatch(double latitude, double longitude)
    {
        // Arrange
        var service = new AggregatorService();
        var species = new Species { SpeciesCode = "COD" };
        var biomass = new BiomassSummary();
        var disposition = new CatchDispositionSummary();
        foreach (double value in new[] { 100.0, 900.0 })
        {
            biomass.BiomassGrids.Add(new BiomassGrid
            {
                Species = species,
                BiomassCells =
                {
                    new BiomassCell { Latitude = latitude, Longitude = longitude, Biomass = value },
                    new BiomassCell { Latitude = latitude, Longitude = longitude, Biomass = value + 1 }
                }
            });
            disposition.DispositionGrids.Add(new DispositionGrid
            {
                Species = species,
                DispositionCells =
                {
                    new DispositionCell
                    {
                        Latitude = latitude, Longitude = longitude,
                        GrossCatch = value, LiveDiscards = value / 10, DeadDiscards = value / 20
                    }
                }
            });
        }
        double expected = double.IsNaN(latitude) || double.IsNaN(longitude) ? 0 : 50;

        // Act
        var biomassResult = service.AddAggregateBiomass([biomass, null, new BiomassSummary()]);
        var dispositionResult = service.AddAggregateCatchDisposition([disposition, null, new CatchDispositionSummary()]);

        // Assert
        var biomassCell = biomassResult.BiomassGridsStatistics.Should().ContainSingle().Subject
            .BiomassCellsStatistics.Should().ContainSingle().Subject;
        var dispositionCell = dispositionResult.DispositionGridsStatistics.Should().ContainSingle().Subject
            .DispositionCellsStatistics.Should().ContainSingle().Subject;
        biomassCell.Biomass.Mean.Should().Be(expected);
        dispositionCell.GrossCatch.Mean.Should().Be(expected);
        dispositionCell.LiveDiscards.Mean.Should().Be(expected / 10);
        dispositionCell.DeadDiscards.Mean.Should().Be(expected / 20);
    }

    [Fact]
    public void SpatialAggregation_WithSparseGrids_ShouldPreserveOrderAndExactStatistics()
    {
        // Arrange
        var service = new AggregatorService();
        List<BiomassSummary?> biomass = [null];
        List<CatchDispositionSummary?> disposition = [null];
        for (int run = 0; run < 25; run++)
        {
            var biomassSummary = new BiomassSummary();
            var dispositionSummary = new CatchDispositionSummary();
            for (int speciesIndex = 0; speciesIndex < 2; speciesIndex++)
            {
                var species = new Species { SpeciesCode = $"SPECIES-{speciesIndex}" };
                var biomassGrid = new BiomassGrid { Species = species };
                var dispositionGrid = new DispositionGrid { Species = species };
                for (int cell = 0; cell < 40; cell++)
                {
                    if (run != 0 && (run + cell) % 7 == 0) continue;
                    double value = run * 7 + speciesIndex * 11 + cell;
                    biomassGrid.BiomassCells.Add(new BiomassCell
                    {
                        Latitude = cell / 8, Longitude = cell % 8, Biomass = value
                    });
                    dispositionGrid.DispositionCells.Add(new DispositionCell
                    {
                        Latitude = cell / 8, Longitude = cell % 8,
                        GrossCatch = value, LiveDiscards = value * 0.1, DeadDiscards = value * 0.05
                    });
                }
                biomassSummary.BiomassGrids.Add(biomassGrid);
                dispositionSummary.DispositionGrids.Add(dispositionGrid);
            }
            biomass.Add(biomassSummary);
            disposition.Add(dispositionSummary);
        }

        // Act
        var biomassResult = service.AddAggregateBiomass(biomass);
        var dispositionResult = service.AddAggregateCatchDisposition(disposition);

        // Assert
        biomassResult.BiomassGridsStatistics.Should().HaveCount(2);
        dispositionResult.DispositionGridsStatistics.Should().HaveCount(2);
        for (int speciesIndex = 0; speciesIndex < 2; speciesIndex++)
        {
            var biomassGrid = biomassResult.BiomassGridsStatistics[speciesIndex];
            var dispositionGrid = dispositionResult.DispositionGridsStatistics[speciesIndex];
            biomassGrid.Species.SpeciesCode.Should().Be($"SPECIES-{speciesIndex}");
            dispositionGrid.Species.SpeciesCode.Should().Be($"SPECIES-{speciesIndex}");
            biomassGrid.BiomassCellsStatistics.Should().HaveCount(40);
            dispositionGrid.DispositionCellsStatistics.Should().HaveCount(40);
            for (int cell = 0; cell < 40; cell++)
            {
                var values = Enumerable.Range(0, 25)
                    .Select(run => run != 0 && (run + cell) % 7 == 0 ? 0.0 : run * 7 + speciesIndex * 11 + cell)
                    .OrderBy(value => value).ToArray();
                var biomassCell = biomassGrid.BiomassCellsStatistics[cell];
                var dispositionCell = dispositionGrid.DispositionCellsStatistics[cell];
                biomassCell.Latitude.Should().Be(cell / 8);
                biomassCell.Longitude.Should().Be(cell % 8);
                dispositionCell.Latitude.Should().Be(cell / 8);
                dispositionCell.Longitude.Should().Be(cell % 8);
                AssertStatistics(biomassCell.Biomass, values);
                AssertStatistics(dispositionCell.GrossCatch, values);
                AssertStatistics(dispositionCell.LiveDiscards, values.Select(value => value * 0.1).ToArray());
                AssertStatistics(dispositionCell.DeadDiscards, values.Select(value => value * 0.05).ToArray());
            }
        }
    }

    private static void AssertStatistics(DoubleStatistics actual, double[] values)
    {
        actual.Mean.Should().Be(Statistics.Mean(values));
        actual.P05.Should().Be(Statistics.Percentile(values, 5));
        actual.P95.Should().Be(Statistics.Percentile(values, 95));
    }
}
