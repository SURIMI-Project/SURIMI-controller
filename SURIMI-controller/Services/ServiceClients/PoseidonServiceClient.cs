using Grpc.Core;
using Grpc.Net.ClientFactory;
using Grpc.Surimi;
using System.Collections.Concurrent;

namespace SURIMI_controller.Services
{
    /// <summary>
    /// Calls Poseidon only for simulations initialised with POSEIDON fleet segments.
    /// </summary>
    /// <remarks>
    /// When Poseidon is disabled, summary queries return explicit empty summaries with the
    /// requested date interval. Protobuf leaves omitted message fields null: an absent catch
    /// summary causes SimulationManager's request conversion to throw, while absent sales or
    /// fishing-activity summaries cannot count as received contributions during aggregation.
    /// Empty summaries represent no Poseidon activity, not missing simulation results.
    /// </remarks>
    public class PoseidonServiceClient(GrpcClientFactory clientFactory, ILogger<PoseidonServiceClient> logger)
        : GrpcServiceClientBase<PoseidonServiceClient>(logger), IPoseidonServiceClient
    {
        private readonly FisheryService.FisheryServiceClient _fisheryClient =
            clientFactory.CreateClient<FisheryService.FisheryServiceClient>("Poseidon");
        private readonly ConcurrentDictionary<string, bool> _usePoseidon = new();

        public AsyncUnaryCall<InitialiseSimulationResponse>? AddInitialise(List<Task<InitialiseSimulationResponse>> initialisationTasks, InitialiseSimulationRequest InitialiseSimulationRequest, CancellationToken cancellationToken = default)
        {
            var hasPoseidon = InitialiseSimulationRequest.Simulation?.Items?.FleetSegments
                .Any(fs => fs.Model == "POSEIDON") ?? false;

            _usePoseidon[InitialiseSimulationRequest.SimulationId] = hasPoseidon;

            if (hasPoseidon)
            {
                var InitialiseSimulationResponse = _fisheryClient.InitialiseSimulationAsync(InitialiseSimulationRequest, cancellationToken: cancellationToken);
                initialisationTasks.Add(InitialiseSimulationResponse.ResponseAsync);
                LogStep(InitialiseSimulationRequest.SimulationId, DateTime.UtcNow);
                return InitialiseSimulationResponse;
            }

            Logger.LogInformation("{SimulationId} has no POSEIDON fleet segments, skipping Poseidon initialisation", InitialiseSimulationRequest.SimulationId);
            return null;
        }

        public Task<CancelSimulationResponse> CancelSimulationAsync(CancelSimulationRequest cancelRequest, CancellationToken token)
        {
            if (!IsPoseidonEnabled(cancelRequest.SimulationId))
                return Task.FromResult(new CancelSimulationResponse() { SimulationId = cancelRequest.SimulationId });
            LogStep(cancelRequest.SimulationId, DateTime.UtcNow);
            return _fisheryClient.CancelSimulationAsync(cancelRequest, cancellationToken: token).ResponseAsync;
        }

        public Task<FinaliseSimulationResponse> FinaliseSimulationAsync(FinaliseSimulationRequest finaliseSimulationRequest, CancellationToken cancellationToken = default)
        {
            if (!IsPoseidonEnabled(finaliseSimulationRequest.SimulationId))
                return Task.FromResult(new FinaliseSimulationResponse() { SimulationId = finaliseSimulationRequest.SimulationId });
            LogStep(finaliseSimulationRequest.SimulationId, DateTime.UtcNow);
            return _fisheryClient.FinaliseSimulationAsync(finaliseSimulationRequest, cancellationToken: cancellationToken).ResponseAsync;
        }

        /// <summary>
        /// Gets catch disposition, or an empty summary for the requested interval when Poseidon is disabled.
        /// </summary>
        /// <remarks>
        /// The empty summary represents no Poseidon catches. Omitting it leaves a null protobuf
        /// message that SimulationManager cannot convert to an update request.
        /// </remarks>
        public Task<GetCatchDispositionResponse> GetCatchDispositionAsync(GetCatchDispositionRequest getCatchDispositionRequest, DateTime current, CancellationToken cancellationToken)
        {
            if (!IsPoseidonEnabled(getCatchDispositionRequest.SimulationId))
                return Task.FromResult(new GetCatchDispositionResponse
                {
                    SimulationId = getCatchDispositionRequest.SimulationId,
                    StartDateTime = getCatchDispositionRequest.StartDateTime,
                    EndDateTime = getCatchDispositionRequest.EndDateTime,
                    CatchDispositionSummary = new CatchDispositionSummary()
                });
            LogStep(getCatchDispositionRequest.SimulationId, current);
            return _fisheryClient.GetCatchDispositionAsync(getCatchDispositionRequest, cancellationToken: cancellationToken).ResponseAsync;
        }

        /// <summary>
        /// Gets fishing activity, or an empty summary for the requested interval when Poseidon is disabled.
        /// </summary>
        /// <remarks>
        /// An explicit empty summary counts as a received contribution during aggregation;
        /// a null summary would leave the simulation's contribution pending.
        /// </remarks>
        public Task<GetFishingActivityResponse> GetFishingActivityAsync(GetFishingActivityRequest fishingActivityRequest, DateTime current, CancellationToken cancellationToken)
        {
            if (!IsPoseidonEnabled(fishingActivityRequest.SimulationId))
                return Task.FromResult(new GetFishingActivityResponse
                {
                    SimulationId = fishingActivityRequest.SimulationId,
                    StartDateTime = fishingActivityRequest.StartDateTime,
                    EndDateTime = fishingActivityRequest.EndDateTime,
                    FishingActivitySummary = new FishingActivitySummary()
                });
            LogStep(fishingActivityRequest.SimulationId, current);
            return _fisheryClient.GetFishingActivityAsync(fishingActivityRequest, cancellationToken: cancellationToken).ResponseAsync;
        }

        /// <summary>
        /// Gets sales, or an empty summary for the requested interval when Poseidon is disabled.
        /// </summary>
        /// <remarks>
        /// The empty summary represents no Poseidon sales and can be forwarded to Market
        /// and counted as a received contribution during aggregation, unlike a null summary.
        /// </remarks>
        public Task<GetSalesResponse> GetSalesAsync(GetSalesRequest getSalesRequest, DateTime current, CancellationToken cancellationToken)
        {
            if (!IsPoseidonEnabled(getSalesRequest.SimulationId))
                return Task.FromResult(new GetSalesResponse
                {
                    SimulationId = getSalesRequest.SimulationId,
                    StartDateTime = getSalesRequest.StartDateTime,
                    EndDateTime = getSalesRequest.EndDateTime,
                    SalesSummary = new SalesSummary()
                });
            LogStep(getSalesRequest.SimulationId, current);
            return _fisheryClient.GetSalesAsync(getSalesRequest, cancellationToken: cancellationToken).ResponseAsync;
        }

        public Task<SimulateStepResponse> SimulateStepAsync(SimulateStepRequest simulationStepRequest, DateTime current, CancellationToken cancellationToken)
        {
            if (!IsPoseidonEnabled(simulationStepRequest.SimulationId))
                return Task.FromResult(new SimulateStepResponse() { SimulationId = simulationStepRequest.SimulationId });
            LogStep(simulationStepRequest.SimulationId, current);
            return _fisheryClient.SimulateStepAsync(simulationStepRequest, cancellationToken: cancellationToken).ResponseAsync;
        }

        public Task<UpdateBiomassResponse> UpdateBiomassAsync(UpdateBiomassRequest updateBiomassRequest, DateTime current, CancellationToken cancellationToken)
        {
            if (!IsPoseidonEnabled(updateBiomassRequest.SimulationId))
                return Task.FromResult(new UpdateBiomassResponse() { SimulationId = updateBiomassRequest.SimulationId });
            LogStep(updateBiomassRequest.SimulationId, current);
            return _fisheryClient.UpdateBiomassAsync(updateBiomassRequest, cancellationToken: cancellationToken).ResponseAsync;
        }

        public Task<UpdateRegulationsResponse> UpdateRegulationsAsync(UpdateRegulationsRequest updateRegulationsRequest, DateTime current, CancellationToken cancellationToken)
        {
            if (!IsPoseidonEnabled(updateRegulationsRequest.SimulationId))
                return Task.FromResult(new UpdateRegulationsResponse() { SimulationId = updateRegulationsRequest.SimulationId });
            LogStep(updateRegulationsRequest.SimulationId, current);
            return _fisheryClient.UpdateRegulationsAsync(updateRegulationsRequest, cancellationToken: cancellationToken).ResponseAsync;
        }

        public Task<UpdateSpeciesPricesResponse> UpdateSpeciesPricesAsync(UpdateSpeciesPricesRequest updateSpeciesPricesRequest, DateTime current, CancellationToken cancellationToken)
        {
            if (!IsPoseidonEnabled(updateSpeciesPricesRequest.SimulationId))
                return Task.FromResult(new UpdateSpeciesPricesResponse() { SimulationId = updateSpeciesPricesRequest.SimulationId });
            LogStep(updateSpeciesPricesRequest.SimulationId, current);
            return _fisheryClient.UpdateSpeciesPricesAsync(updateSpeciesPricesRequest, cancellationToken: cancellationToken).ResponseAsync;
        }

        private bool IsPoseidonEnabled(string simulationId) =>
            _usePoseidon.TryGetValue(simulationId, out var enabled) && enabled;
    }
}