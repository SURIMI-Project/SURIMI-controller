using System.Collections.Concurrent;
using System.Reflection;
using FluentAssertions;
using Grpc.Surimi;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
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

        [Fact]
        public void CompletedBucket_LogsCombinedSerializedSizeInDecimalMegabytes()
        {
            // Arrange
            var simulationManager = new Mock<ISimulationManager>();
            var logger = new RecordingLogger();
            var manager = new ExperimentManager(simulationManager.Object, Mock.Of<ICmsyServiceClient>(), logger,
                Mock.Of<IAggregatorService>(), Mock.Of<IOutputCreatorServiceClient>(), Mock.Of<IValueChainServiceClient>(),
                null!, Options.Create(new ExperimentManagerOptions()));
            var experiment = new Experiment { SimulationIds = ["a", "b"] };
            var experiments = (ConcurrentDictionary<string, Experiment>)typeof(ExperimentManager)
                .GetField("_experiments", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
            experiments["experiment"] = experiment;
            var date = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var first = new BiomassSummary { BiomassGrids = { new BiomassGrid() } };
            for (var i = 0; i < 50_000; i++)
                first.BiomassGrids[0].BiomassCells.Add(new BiomassCell { Biomass = 1, Latitude = 2, Longitude = 3 });
            var second = new BiomassSummary { BiomassGrids = { new BiomassGrid { BiomassCells = { new BiomassCell { Biomass = 2, Latitude = 3 } } } } };
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            // Act
            simulationManager.Raise(m => m.BiomassUpdated += null, new BiomassEventArgs(first, new ExperimentEventArgs("experiment", "a", date, cts.Token)));
            logger.Entries.Should().BeEmpty();
            simulationManager.Raise(m => m.BiomassUpdated += null, new BiomassEventArgs(second, new ExperimentEventArgs("experiment", "b", date, cts.Token)));

            // Assert
            var entry = logger.Entries.Should().ContainSingle().Subject;
            entry["SummaryName"].Should().Be(nameof(BiomassSummary));
            entry["Date"].Should().Be("2020-01-01");
            entry["ExperimentId"].Should().Be("experiment");
            var expectedSize = ((long)first.CalculateSize() + second.CalculateSize()) / 1_000_000d;
            expectedSize.Should().BeGreaterThan(1);
            entry["BucketSizeMB"].Should().Be(expectedSize);
            entry["{OriginalFormat}"].Should().Be("All simulations received {SummaryName} for date {Date}. ExperimentId={ExperimentId}; serialized bucket size: {BucketSizeMB:F2} MB");
            logger.Messages.Should().ContainSingle().Which.Should().EndWith($"serialized bucket size: {expectedSize.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)} MB");
            experiment.BiomassSummary.Should().BeEmpty();
        }

        private sealed class RecordingLogger : ILogger<ExperimentManager>
        {
            public List<Dictionary<string, object?>> Entries { get; } = [];
            public List<string> Messages { get; } = [];

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Information;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                Entries.Add(((IEnumerable<KeyValuePair<string, object?>>)state!).ToDictionary(pair => pair.Key, pair => pair.Value));
                Messages.Add(formatter(state, exception));
            }
        }
    }
}
