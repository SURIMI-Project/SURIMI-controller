using Grpc.Surimi;
using System.ComponentModel.DataAnnotations;

namespace SURIMI_gui.Models;

public class HarvestControlRule
{
    public bool Selected { get; set; }
    public required Species Species { get; init; }

    [Range(1, int.MaxValue, ErrorMessage = "Year must be an integer greater than zero.")]
    public int Year { get; set; } = DateTime.Now.Year + 1;

    public double BiomassLimit { get; set; }
    public double BiomassBase { get; set; }
    public double FMax { get; set; }

    public static HarvestControlRule FromInitialData(InitialHCRData data) => new()
    {
        Species = (data.Species ?? throw new InvalidDataException("Initial HCR data is missing a species.")).Clone(),
        BiomassLimit = data.DefaultBiomassLimit,
        BiomassBase = data.DefaultBiomassBase,
        FMax = data.DefaultFMax
    };

    public TargetFishingMortality ToTargetFishingMortality() => new()
    {
        Species = Species.Clone(),
        StartYear = Year,
        BiomassLimit = BiomassLimit,
        BiomassBase = BiomassBase,
        FMax = FMax
    };
}
