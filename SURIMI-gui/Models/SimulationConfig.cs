using System.ComponentModel.DataAnnotations;

namespace SURIMI_gui.Models
{
    public class ExperimentConfig : IValidatableObject
    {
        public string? ScenarioName {get;set;} = "northwestern_med";
        public string? ClimateScenario { get; set; }
        public DateTime? EndDateTime { get; set; }= new DateTime(2017, 01, 01);    // not all the way to 2050
        public bool IsMseRun { get; set; } = true;
        public string ExperimentId { get; set; } = "";
        public List<HarvestControlRule> HarvestControlRules { get; set; } = [];

        public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
        {
            foreach (var rule in HarvestControlRules.Where(rule => rule.Year <= 0))
            {
                yield return new ValidationResult(
                    $"Year for {rule.Species.SpeciesCode} {rule.Species.LengthClass} {rule.Species.Age} {rule.Species.LifeStage} must be an integer greater than zero.",
                    [nameof(HarvestControlRules)]);
            }
        }
    }
}
