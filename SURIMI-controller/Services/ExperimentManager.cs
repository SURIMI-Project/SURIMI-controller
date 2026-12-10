using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Surimi;
using Microsoft.Extensions.Options;
using SURIMI_controller.Models;
using System.Collections.Concurrent;

namespace SURIMI_controller.Services
{
    /// <summary>
    /// Central orchestrator for SURIMI experiments.
    /// Wires <see cref="ISimulationManager"/> events, fans out downstream gRPC calls,
    /// and aggregates per-simulation summaries once all runs have reported in for a given date.
    /// </summary>
    public class ExperimentManager : IExperimentManager
    {
        /// <summary>Active experiments keyed by <c>ExperimentId</c>.</summary>
        private readonly ConcurrentDictionary<string, Experiment> _experiments = new();

        private readonly ISimulationManager _simulationManager;
        private readonly ILogger<ExperimentManager> _logger;
        private readonly IAggregatorService _aggregatorService;
        private readonly ICmsyServiceClient _cmsyServiceClient;
        private readonly IOutputCreatorServiceClient _outputCreatorClient;
        private readonly IValueChainServiceClient _valueChainServiceClient;
        private readonly VersionCheckerService _versionCheckerService;
        private readonly ExperimentManagerOptions _options;

        /// <summary>
        /// Initialises a new <see cref="ExperimentManager"/> and subscribes to all
        /// <see cref="ISimulationManager"/> events.
        /// </summary>
        public ExperimentManager(ISimulationManager simulationManager, ICmsyServiceClient cmsyServiceClient, ILogger<ExperimentManager> logger, IAggregatorService aggregatorService, IOutputCreatorServiceClient outputCreatorClient, IValueChainServiceClient valueChainServiceClient, VersionCheckerService versionCheckerService, IOptions<ExperimentManagerOptions> options)
        {
            _simulationManager = simulationManager;
            _cmsyServiceClient = cmsyServiceClient;
            _aggregatorService = aggregatorService;
            _logger = logger;
            _outputCreatorClient = outputCreatorClient;
            _valueChainServiceClient = valueChainServiceClient;
            _versionCheckerService = versionCheckerService;
            _options = options.Value;

            // Subscribe to all simulation lifecycle and data events
            _simulationManager.SimulateStep += OnSimulateStep;
            _simulationManager.SimulationFinalised += OnSimulationFinalised;
            _simulationManager.SimulationCancelled += OnSimulationCancelled;
            _simulationManager.BiomassUpdated += OnBiomassUpdated;
            _simulationManager.CatchDispositionUpdated += OnCatchDispositionUpdated;
            _simulationManager.SalesUpdated += OnSalesUpdated;
            _simulationManager.FishingActivityUpdated += OnFishingActivityUpdated;
            _simulationManager.SpeciesPriceUpdated += OnSpeciesPriceUpdated;
        }

        /// <summary>
        /// Registers a new experiment, initialises downstream services, and launches
        /// all simulation runs in a background task.
        /// Returns immediately — the experiment continues running in the background.
        /// </summary>
        /// <param name="request">Experiment configuration, including number of runs and scenario.</param>
        /// <param name="simulation">Shared simulation parameters forwarded to every run.</param>
        /// <param name="cancellationToken">Token used to cancel the background work.</param>
        public Task SubmitExperiment(SubmitExperimentRequest request, Grpc.Surimi.Simulation simulation, CancellationToken cancellationToken)
        {
            if (_experiments.ContainsKey(request.ExperimentId))
            {
                throw new RpcException(new Status(StatusCode.Internal, $"Experiment with Id {request.ExperimentId} is already submitteded"));
            }

            // Number of runs is derived from NR_OF_MSE_RUNS when this is an MSE run, otherwise a single run
            var numberOfRuns = request.IsMseRun ? _options.NrOfMseRuns : 1;

            // Generate a unique simulation ID for each requested run
            var simulationIds = Enumerable.Range(0, numberOfRuns)
                .Select(_ => Guid.NewGuid().ToString())
                .ToList();

            var experiment = _experiments[request.ExperimentId] = new Experiment { SimulationIds = simulationIds };

            // All summary dictionaries (BiomassSummary, CatchDispositionSummary, FishingActivitySummary, SalesSummary, SpeciesPriceSummary) are lazily initialised per date in OnSummaryUpdated

            // Run the rest of the logic in a background task after all initialisation calls complete
            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            experiment.Cts = cts;
            experiment.Task = Task.Run(() => RunExperimentAsync(request, simulation, experiment, cts.Token), cts.Token);

            // Return promptly, do not await the task to prevent the gRPC call from timing out. The simulation will continue to run in the background, and its progress can be tracked through the SimulationManager's state.
            return Task.CompletedTask;
        }

        private async Task RunExperimentAsync(
            SubmitExperimentRequest request,
            Grpc.Surimi.Simulation simulation,
            Experiment experiment,
            CancellationToken cancellationToken)
        {
            _logger.LogInformation("Checking versions of connected services (retrying until all are available)...");
            await _versionCheckerService.WriteVersionsAsync(cancellationToken);

            var initRequest = new InitialiseExperimentRequest
            {
                ExperimentId = request.ExperimentId,
                ScenarioName = request.ScenarioName,
                EndDateTime = request.EndDateTime,
                Simulation = simulation,
                SimulationIds = { experiment.SimulationIds },
                ClimateScenario = request.ClimateScenario,
                IsMseRun = request.IsMseRun,
            };

            // Kick off initialisation on all experiments in parallel
            var experimentInitTasks = new List<Task<InitialiseExperimentResponse>>();
            _ = _cmsyServiceClient.AddInitialise(experimentInitTasks, initRequest, cancellationToken);
            _ = _outputCreatorClient.AddInitialise(experimentInitTasks, initRequest, cancellationToken);
            _ = _valueChainServiceClient.AddInitialise(experimentInitTasks, initRequest, cancellationToken);

            // A single failing simulation makes the whole experiment worthless (the statistics need every run),
            // so the first failure cancels all other simulations of the experiment.
            var failed = 0;
            void OnSimulationFailed(string simulationId, Exception ex)
            {
                if (Interlocked.Exchange(ref failed, 1) == 0)
                {
                    _logger.LogError("Simulation {SimulationId} failed; cancelling all simulations of ExperimentId={ExperimentId}. Message={Message}", simulationId, request.ExperimentId, ex.Message);
                    experiment.Cts?.Cancel();
                }
            }

            // Initialise the simulations in parallel, each wrapped in a try/catch that logs and rethrows on failure
            var initTasks = CreateSimulationTasks(
                experiment.SimulationIds,
                id => _simulationManager.InitSimulationAsync(
                    id,
                    request.ExperimentId,
                    request.ScenarioName,
                    request.EndDateTime?.ToDateTime(),
                    simulation,
                    request.ClimateScenario,
                    request.IsMseRun,
                    cancellationToken),
                "Init",
                OnSimulationFailed);

            try
            {
                // Wait for ALL initialisation (both experiment services and simulation inits) before running
                await Task.WhenAll(experimentInitTasks.Concat<Task>(initTasks));
                _logger.LogInformation("{NrOfTasks} initialisation calls completed for ExperimentId={ExperimentId}", experimentInitTasks.Count, request.ExperimentId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Exception in initialising simulations for ExperimentId={ExperimentId}. Message={Message}", request.ExperimentId, ex.Message);
                experiment.Cts?.Cancel();
                await AbortExperimentAsync(request.ExperimentId);
                throw;
            }

            // Kick off the simulation runs in parallel, each wrapped in a try/catch that logs and rethrows on failure
            var runTasks = CreateSimulationTasks(
                experiment.SimulationIds,
                id => _simulationManager.RunSimulationAsync(
                    id,
                    request.ScenarioName,
                    request.RegulationsDefinitionsSummary,
                    cancellationToken),
                "Run",
                OnSimulationFailed);

            try
            {
                await Task.WhenAll(runTasks);
                _logger.LogInformation("{NrOfTasks} run simulations calls completed for ExperimentId={ExperimentId}", runTasks.Count, request.ExperimentId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Exception in running simulations for ExperimentId={ExperimentId}. Message={Message}", request.ExperimentId, ex.Message);
                // The surviving simulations were cancelled, but the experiment-level cancel normally only fires once
                // ALL simulations report cancelled, which the failed one never does. Notify the services explicitly.
                await AbortExperimentAsync(request.ExperimentId);
                throw;
            }
            finally
            {
                // All runs have ended, so no more events will arrive. Release any date buckets that can
                // never complete (e.g. because a simulation failed) so their summaries can be collected.
                ClearPendingSummaries(experiment);
            }
        }

        /// <summary>
        /// Drops all per-date buckets of <paramref name="experiment"/> that are still waiting for simulations to report in.
        /// </summary>
        public static void ClearPendingSummaries(Experiment experiment)
        {
            lock (experiment.Lock)
            {
                experiment.BiomassSummary.Clear();
                experiment.CatchDispositionSummary.Clear();
                experiment.FishingActivitySummary.Clear();
                experiment.SalesSummary.Clear();
                experiment.SpeciesPriceSummary.Clear();
                experiment.SimulateStepCalled.Clear();
                experiment.SimulationFinalisedCalled.Clear();
                experiment.SimulationCancelledCalled.Clear();
            }
        }

        /// <summary>
        /// Creates a list of per-simulation tasks, each wrapping <paramref name="work"/> in a
        /// try/catch that logs and rethrows on failure.
        /// </summary>
        /// <param name="simulationIds">The simulation IDs to fan out over.</param>
        /// <param name="work">Async delegate to invoke for each simulation ID.</param>
        /// <param name="phase">Phase label used in the error log message (e.g. "Init", "Run").</param>
        /// <param name="onFailure">Invoked when a simulation fails for a reason other than cancellation.</param>
        private List<Task> CreateSimulationTasks(
            IReadOnlyList<string> simulationIds,
            Func<string, Task> work,
            string phase,
            Action<string, Exception> onFailure) =>
            simulationIds.Select(async simulationId =>
            {
                try { await work(simulationId); }
                catch (Exception ex)
                {
                    if (ex is OperationCanceledException or RpcException { StatusCode: StatusCode.Cancelled })
                    {
                        _logger.LogInformation("{Phase} simulation was cancelled. ID={SimulationId}", phase, simulationId);
                    }
                    else
                    {
                        _logger.LogError(ex, "Exception in {Phase} simulation. ID={SimulationId}", phase, simulationId);
                        onFailure(simulationId, ex);
                    }
                    throw;
                }
            }).ToList<Task>();

        /// <summary>
        /// Tells the experiment-level services that the experiment is cancelled because a simulation failed.
        /// Best effort: failures are logged, not thrown, so the original exception is preserved.
        /// </summary>
        private async Task AbortExperimentAsync(string experimentId)
        {
            var request = new CancelExperimentRequest() { ExperimentId = experimentId };
            try
            {
                await Task.WhenAll(
                    _cmsyServiceClient.CancelExperimentAsync(request, CancellationToken.None),
                    _outputCreatorClient.CancelExperimentAsync(request, CancellationToken.None),
                    _valueChainServiceClient.CancelExperimentAsync(request, CancellationToken.None));
                _logger.LogInformation("Experiment cancelled at downstream services after a simulation failure. ExperimentId={ExperimentId}", experimentId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to cancel experiment at downstream services. ExperimentId={ExperimentId}", experimentId);
            }
        }



        /// <summary>
        /// Cancels all simulation runs belonging to the specified experiment in parallel.
        /// </summary>
        public async Task CancelExperimentAsync(string experimentId, CancellationToken cancellationToken)
        {
            if (!_experiments.ContainsKey(experimentId))
            {
                throw new RpcException(new Status(StatusCode.Internal, $"Experiment with Id {experimentId} cannot be found and cannot cancel"));
            }

            var cancelTasks = _experiments[experimentId].SimulationIds.Select(async simulationId =>
            {
                try
                {
                    await _simulationManager.CancelSimulationAsync(simulationId);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Exception in canceling Simulation. ID={SimulationId}", simulationId);
                }
            }).ToList();

            // This will cause multiple simulations to cancel in parallel
            await Task.WhenAll(cancelTasks);
        }

        /// <inheritdoc/>
        public async Task<GetSimulationStatusesResponse> GetSimulationStatusesAsync(IEnumerable<string> experimentIds, CancellationToken cancellationToken)
        {
            return await _simulationManager.GetSimulationStatusesAsync(experimentIds, cancellationToken);
        }

        /// <inheritdoc/>
        public async Task<GetAllSimulationStatusesResponse> GetAllSimulationStatusesAsync( CancellationToken cancellationToken)
        {
            return await _simulationManager.GetAllSimulationStatusesAsync(cancellationToken);
        }

        // -------------------------------------------------------------------------
        // Flag event handlers — each delegates to OnFlagUpdated; fire-and-forget
        // downstream calls are intentionally not awaited.
        // -------------------------------------------------------------------------

        /// <summary>
        /// Raised when a simulation reports that the current time step is ready to advance.
        /// Fans out <see cref="IExperimentStepRequest"/> to CMSY and OutputCreator
        /// once all runs have checked in for the date.
        /// </summary>
        private void OnSimulateStep(object? sender, ExperimentEventArgs e) =>
            OnFlagUpdated(
                e,
                eventName: nameof(OnSimulateStep),
                getDictionary: experiment => experiment.SimulateStepCalled,
                onAllReceived: async (experimentId, current, token) =>
                {
                    var request = new ExperimentStepRequest() { ExperimentId = experimentId, CurrentDateTime = current.ToTimestamp() };

                    await Task.WhenAll(
                        _cmsyServiceClient.ExperimentStepAsync(request, current: current, token: token),
                        _outputCreatorClient.ExperimentStepAsync(request, current: current, token: token));
                });

        /// <summary>
        /// Raised when all simulations have completed successfully.
        /// Fans out <see cref="FinaliseExperimentRequest"/> to CMSY and OutputCreator.
        /// </summary>
        private void OnSimulationFinalised(object? sender, ExperimentEventArgs e) =>
            OnFlagUpdated(
                e,
                eventName: nameof(OnSimulationFinalised),
                getDictionary: experiment => experiment.SimulationFinalisedCalled,
                onAllReceived: async (experimentId, current, token) =>
                {
                    // Get stock assessment from CMSY
                    var stockAssessmentResponse = await _cmsyServiceClient.GetStockAssessmentAsync(new GetStockAssessmentRequest() { ExperimentId = experimentId }, token);

                    // send it to the output-creator
                    // TODO: Enable this!
                    await _outputCreatorClient.UpdateStockAssessmentAsync(new UpdateStockAssessmentRequest() { StockAssessmentSummary = stockAssessmentResponse.StockAssessmentSummary, ExperimentId = experimentId }, experimentId, token);
                    var request = new FinaliseExperimentRequest() { ExperimentId = experimentId };
                    await Task.WhenAll(
                        _cmsyServiceClient.FinaliseExperimentAsync(request, token),
                        _outputCreatorClient.FinaliseExperimentAsync(request, token),
                        _valueChainServiceClient.FinaliseExperimentAsync(request, token));
                });

        /// <summary>
        /// Raised when all simulations have been cancelled.
        /// Fans out <see cref="CancelExperimentRequest"/> to CMSY and OutputCreator.
        /// </summary>
        private void OnSimulationCancelled(object? sender, ExperimentEventArgs e) =>
            OnFlagUpdated(
                e,
                eventName: nameof(OnSimulationCancelled),
                getDictionary: experiment => experiment.SimulationCancelledCalled,
                onAllReceived: async (experimentId, current, token) =>
                {
                    var request = new CancelExperimentRequest() { ExperimentId = experimentId };
                    await Task.WhenAll(
                        _cmsyServiceClient.CancelExperimentAsync(request, token),
                        _outputCreatorClient.CancelExperimentAsync(request, token),
                        _valueChainServiceClient.CancelExperimentAsync(request, token));
                });

        // -------------------------------------------------------------------------
        // Summary event handlers — each delegates to OnSummaryUpdated; downstream
        // calls are fire-and-forget and intentionally not awaited.
        // -------------------------------------------------------------------------

        /// <summary>
        /// Aggregates <see cref="BiomassSummary"/> data across all runs for a date and
        /// forwards the resulting statistics to CMSY and OutputCreator.
        /// </summary>
        private void OnBiomassUpdated(object? sender, BiomassEventArgs e) =>
            OnSummaryUpdated(
                e,
                getSummary: e => e.BiomassSummary,
                getDictionary: experiment => experiment.BiomassSummary,
                onAllReceived: async (dateSummaries, experimentId, current, token) =>
                {
                    var statisticsSummary = _aggregatorService.AddAggregateBiomass(dateSummaries.Values.ToList());
                    var updateBomassStatisticsRequest = new UpdateBiomassStatisticsRequest()
                    {
                        ExperimentId = experimentId,
                        BiomassStatisticsSummary = statisticsSummary,
                        DateTime = current.ToTimestamp()
                    };
                    await Task.WhenAll(
                    _cmsyServiceClient.UpdateBiomassStatisticsAsync(updateBomassStatisticsRequest, experimentId, current, token),
                    _outputCreatorClient.UpdateBiomassStatisticsAsync(updateBomassStatisticsRequest, experimentId, current, token));
                });

        /// <summary>
        /// Aggregates <see cref="CatchDispositionSummary"/> data across all runs for a date and
        /// forwards the resulting statistics to CMSY and OutputCreator.
        /// </summary>
        private void OnCatchDispositionUpdated(object? sender, CatchDispositionEventArgs e) =>
            OnSummaryUpdated(
                e,
                getSummary: e => e.CatchDispositionSummary,
                getDictionary: experiment => experiment.CatchDispositionSummary,
                onAllReceived: async (dateSummaries, experimentId, current, token) =>
                {
                    var statisticsSummary = _aggregatorService.AddAggregateCatchDisposition(dateSummaries.Values.ToList());
                    var updateCatchDispositionStatisticsRequest = new UpdateCatchDispositionStatisticsRequest()
                    {
                        ExperimentId = experimentId,
                        CatchDispositionStatisticsSummary = statisticsSummary,
                        StartDateTime = current.ToTimestamp()
                    };
                    await Task.WhenAll(
                        _cmsyServiceClient.UpdateCatchDispositionStatisticsAsync(updateCatchDispositionStatisticsRequest, experimentId, current, token),
                        _outputCreatorClient.UpdateCatchDispositionStatisticsAsync(updateCatchDispositionStatisticsRequest, experimentId, current, token));
                });

        /// <summary>
        /// Aggregates <see cref="SalesSummary"/> data across all runs for a date and
        /// forwards the resulting statistics to OutputCreator.
        /// </summary>
        private void OnSalesUpdated(object? sender, SalesEventArgs e) =>
            OnSummaryUpdated(
                e,
                getSummary: e => e.SalesSummary,
                getDictionary: experiment => experiment.SalesSummary,
                onAllReceived: async (dateSummaries, experimentId, current, token) =>
                {
                    var statisticsSummary = _aggregatorService.AddAggregateSales(dateSummaries.Values.ToList());
                    await Task.WhenAll(
                        _outputCreatorClient.UpdateSalesStatisticsAsync(new UpdateSalesStatisticsRequest() { ExperimentId = experimentId, SalesStatisticsSummary = statisticsSummary, StartDateTime = current.ToTimestamp() }, experimentId, current, token),
                        _valueChainServiceClient.UpdateSalesStatisticsAsync(new UpdateSalesStatisticsRequest() { ExperimentId = experimentId, SalesStatisticsSummary = statisticsSummary, StartDateTime = current.ToTimestamp() }, current, token));
                });

        /// <summary>
        /// Aggregates <see cref="FishingActivitySummary"/> data across all runs for a date and
        /// forwards the resulting statistics to OutputCreator.
        /// </summary>
        private void OnFishingActivityUpdated(object? sender, FishingActivityEventArgs e) =>
            OnSummaryUpdated(
                e,
                getSummary: e => e.FishingActivitySummary,
                getDictionary: experiment => experiment.FishingActivitySummary,
                onAllReceived: async (dateSummaries, experimentId, current, token) =>
                {
                    var statisticsSummary = _aggregatorService.AddAggregateFishingActivity(dateSummaries.Values.ToList());
                    await _outputCreatorClient.UpdateFishingActivityStatisticsAsync(new UpdateFishingActivityStatisticsRequest() { ExperimentId = experimentId, FishingActivityStatisticsSummary = statisticsSummary, StartDateTime = current.ToTimestamp() }, experimentId, current, token);
                });

        /// <summary>
        /// Aggregates <see cref="SpeciesPriceSummary"/> data across all runs for a date and
        /// forwards the resulting statistics to OutputCreator.
        /// </summary>
        private void OnSpeciesPriceUpdated(object? sender, SpeciesPriceEventArgs e) =>
            OnSummaryUpdated(
                e,
                getSummary: e => e.SpeciesPriceSummary,
                getDictionary: experiment => experiment.SpeciesPriceSummary,
                onAllReceived: async (dateSummaries, experimentId, current, token) =>
                {
                    var statisticsSummary = _aggregatorService.AddAggregateSpeciesPrice(dateSummaries.Values.ToList());
                    await _outputCreatorClient.UpdateSpeciesPriceStatisticsAsync(new UpdateSpeciesPriceStatisticsRequest() { ExperimentId = experimentId, SpeciesPriceStatisticsSummary = statisticsSummary, DateTime = current.ToTimestamp() }, experimentId, current, token);
                });

        // -------------------------------------------------------------------------
        // Aggregation helpers
        // -------------------------------------------------------------------------

        /// <summary>
        /// Generic handler for Summary simulation events.
        /// <para>
        /// Lazily initialises a <c>(date → simulationId → TSummary?)</c> bucket, records the
        /// incoming summary, and calls <paramref name="onAllReceived"/> once every simulation
        /// in the experiment has reported in for the current date. The date bucket is then
        /// removed to free memory.
        /// </para>
        /// </summary>
        /// <typeparam name="TEventArgs">Event args type; must derive from <see cref="ExperimentEventArgs"/>.</typeparam>
        /// <typeparam name="TSummary">Summary type.</typeparam>
        /// <param name="e">The incoming event args.</param>
        /// <param name="getSummary">Extracts the summary from the event args.</param>
        /// <param name="getDictionary">Returns the per-date tracking dictionary from an <see cref="Experiment"/>.</param>
        /// <param name="onAllReceived">
        /// Callback invoked when all simulations have reported; receives the fully-populated
        /// date bucket, the experiment ID, the current date, and a cancellation token.
        /// </param>
        private void OnSummaryUpdated<TEventArgs, TSummary>(
                TEventArgs e,
                Func<TEventArgs, TSummary> getSummary,
                Func<Experiment, Dictionary<DateTime, Dictionary<string, TSummary?>>> getDictionary,
                Func<Dictionary<string, TSummary?>, string, DateTime, CancellationToken, Task> onAllReceived)
                where TEventArgs : ExperimentEventArgs
                where TSummary : class, IMessage
        {
            if (!_experiments.TryGetValue(e.ExperimentId, out Experiment? experiment))
            {
                _logger.LogWarning("Received {SummaryName} update for unknown experiment. ExperimentId={ExperimentId}, SimulationId={SimulationId}", typeof(TSummary).Name, e.ExperimentId, e.SimulationId);
                return;
            }

            if (!experiment.SimulationIds.Contains(e.SimulationId))
            {
                _logger.LogWarning("Received {SummaryName} update for unknown simulation. ExperimentId={ExperimentId}, SimulationId={SimulationId}", typeof(TSummary).Name, e.ExperimentId, e.SimulationId);
                return;
            }

            var dateKey = e.Current.Date;
            var dictionary = getDictionary(experiment);

            Dictionary<string, TSummary?>? completedBucket = null;
            lock (experiment.Lock)
            {
                // Lazily initialise the date entry with null slots for all simulations
                if (!dictionary.TryGetValue(dateKey, out var summaryForSpecificDate))
                {
                    summaryForSpecificDate = experiment.SimulationIds.ToDictionary(id => id, _ => (TSummary?)null);
                    dictionary[dateKey] = summaryForSpecificDate;
                }

                // Guard against duplicate events from the same simulation on the same date
                if (summaryForSpecificDate[e.SimulationId] != null)
                {
                    _logger.LogWarning("Received duplicate {SummaryName} update. ExperimentId={ExperimentId}, SimulationId={SimulationId}, Date={Date}", typeof(TSummary).Name, e.ExperimentId, e.SimulationId, dateKey);
                    return;
                }

                summaryForSpecificDate[e.SimulationId] = getSummary(e);

                // Check if all simulations have reported in for this date; if so, capture the bucket and free memory
                if (summaryForSpecificDate.All(kv => kv.Value != null))
                {
                    completedBucket = summaryForSpecificDate;
                    dictionary.Remove(dateKey);
                }
            }

            if (completedBucket != null && _logger.IsEnabled(LogLevel.Information))
            {
                var sizeBytes = completedBucket.Values.Sum(summary => (long)summary!.CalculateSize());
                _logger.LogInformation("All simulations received {SummaryName} for date {Date}. ExperimentId={ExperimentId}; serialized bucket size: {BucketSizeMB:F2} MB", typeof(TSummary).Name, dateKey.ToString("yyyy-MM-dd"), e.ExperimentId, sizeBytes / 1_000_000d);
            }

            // Fire the downstream call outside the lock to avoid holding it across async work.
            // Skip if the token is already cancelled — partial stats during a cancel should be dropped.
            // The ContinueWith also demotes Cancelled faults to Info to handle the race where the token
            // is cancelled after the guard but before (or during) the async gRPC call.
            if (completedBucket != null && !e.Token.IsCancellationRequested)
            {
                _ = onAllReceived(completedBucket, e.ExperimentId, e.Current, e.Token)
                    .ContinueWith(
                        t =>
                        {
                            var isCancelled = t.Exception?.Flatten().InnerExceptions.All(ex =>
                                ex is RpcException { StatusCode: StatusCode.Cancelled } or OperationCanceledException) ?? false;
                            if (isCancelled)
                                _logger.LogInformation("{SummaryName} aggregation fan-out was cancelled for ExperimentId={ExperimentId}, Date={Date}", typeof(TSummary).Name, e.ExperimentId, dateKey);
                            else
                                _logger.LogError(t.Exception, "{SummaryName} aggregation failed for ExperimentId={ExperimentId}, Date={Date}", typeof(TSummary).Name, e.ExperimentId, dateKey);
                        },
                        TaskContinuationOptions.OnlyOnFaulted);
            }
        }

        /// <summary>
        /// Generic handler for flag-only simulation events. (cancel, finalise, simulate step)
        /// <para>
        /// Lazily initialises a <c>(date → simulationId → bool?)</c> bucket, marks the
        /// simulation as having fired the event, and calls <paramref name="onAllReceived"/>
        /// once every simulation has checked in for the current date. The date bucket is then
        /// removed to free memory.
        /// </para>
        /// </summary>
        /// <param name="e">The incoming event args.</param>
        /// <param name="eventName">Name of the event, used for structured logging.</param>
        /// <param name="getDictionary">Returns the per-date flag dictionary from an <see cref="Experiment"/>.</param>
        /// <param name="onAllReceived">
        /// Callback invoked when all simulations have reported; receives the experiment ID,
        /// the current date, and a cancellation token.
        /// </param>
        private void OnFlagUpdated(
            ExperimentEventArgs e,
            string eventName,
            Func<Experiment, Dictionary<DateTime, Dictionary<string, bool?>>> getDictionary,
            Func<string, DateTime, CancellationToken, Task> onAllReceived)
        {
            if (!_experiments.TryGetValue(e.ExperimentId, out Experiment? experiment))
            {
                _logger.LogWarning("Received {EventName} for unknown experiment. ExperimentId={ExperimentId}, SimulationId={SimulationId}", eventName, e.ExperimentId, e.SimulationId);
                return;
            }

            if (!experiment.SimulationIds.Contains(e.SimulationId))
            {
                _logger.LogWarning("Received {EventName} for unknown simulation. ExperimentId={ExperimentId}, SimulationId={SimulationId}", eventName, e.ExperimentId, e.SimulationId);
                return;
            }

            var dateKey = e.Current.Date;
            var dictionary = getDictionary(experiment);

            bool shouldFire = false;
            lock (experiment.Lock)
            {
                // Lazily initialise the date entry with null slots for all simulations
                if (!dictionary.TryGetValue(dateKey, out var flagsForDate))
                {
                    flagsForDate = experiment.SimulationIds.ToDictionary(id => id, _ => (bool?)null);
                    dictionary[dateKey] = flagsForDate;
                }

                // Guard against duplicate events from the same simulation on the same date
                if (flagsForDate[e.SimulationId] != null)
                {
                    _logger.LogWarning("Received duplicate {EventName}. ExperimentId={ExperimentId}, SimulationId={SimulationId}, Date={Date}", eventName, e.ExperimentId, e.SimulationId, dateKey.ToString("yyyy-MM-dd"));
                    return;
                }

                flagsForDate[e.SimulationId] = true;

                // Check if all simulations have reported in for this date; if so, notify downstream and free memory
                if (flagsForDate.All(kv => kv.Value != null))
                {
                    _logger.LogInformation("All simulations received {EventName} for date {Date}. ExperimentId={ExperimentId}", eventName, dateKey.ToString("yyyy-MM-dd"), e.ExperimentId);
                    shouldFire = true;
                    dictionary.Remove(dateKey);
                }
            }

            // Fire the downstream call outside the lock to avoid holding it across async work.
            // Skip if the token is already cancelled — e.g. a SimulateStep event that raced with cancellation.
            // OnSimulationCancelled always carries CancellationToken.None so it is never suppressed here.
            // The ContinueWith also demotes Cancelled faults to Info to handle the race where the token
            // is cancelled after the guard but before (or during) the async gRPC call.
            if (shouldFire && !e.Token.IsCancellationRequested)
            {
                _ = onAllReceived(e.ExperimentId, e.Current, e.Token)
                    .ContinueWith(
                        t =>
                        {
                            var isCancelled = t.Exception?.Flatten().InnerExceptions.All(ex =>
                                ex is RpcException { StatusCode: StatusCode.Cancelled } or OperationCanceledException) ?? false;
                            if (isCancelled)
                                _logger.LogInformation("{EventName} fan-out was cancelled for ExperimentId={ExperimentId}, Date={Date}", eventName, e.ExperimentId, dateKey);
                            else
                                _logger.LogError(t.Exception, "{EventName} fan-out failed for ExperimentId={ExperimentId}, Date={Date}", eventName, e.ExperimentId, dateKey);
                        },
                        TaskContinuationOptions.OnlyOnFaulted);
            }
        }
        private static string GetProtoString<T>(object obj)
        {
#if DEBUG
            System.Text.Json.JsonSerializerOptions jsonOptions = new()
            {
                WriteIndented = true,
                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower,
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault
            };

            string resultaat = System.Text.Json.JsonSerializer.Serialize(obj, jsonOptions);

            resultaat = resultaat.Replace("unit_", "unit");
            return resultaat;
#else
            return string.Empty;
#endif
        }
    }
}