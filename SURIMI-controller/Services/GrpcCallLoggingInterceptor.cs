using System.Diagnostics;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Core.Interceptors;

namespace SURIMI_controller.Services
{
    /// <summary>
    /// Logs unary RPC outcomes, uncompressed protobuf request sizes in decimal MB,
    /// and client-observed durations. Experiment progress is logged separately by LogStep.
    /// </summary>
    public sealed class GrpcCallLoggingInterceptor(ILogger<GrpcCallLoggingInterceptor> logger) : Interceptor
    {
        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
            TRequest request,
            ClientInterceptorContext<TRequest, TResponse> context,
            AsyncUnaryCallContinuation<TRequest, TResponse> continuation)
        {
            var requestBytes = GetRequestSize(request);
            var started = Stopwatch.GetTimestamp();
            var call = continuation(request, context);

            return new AsyncUnaryCall<TResponse>(
                responseAsync: LogResponseAsync(call.ResponseAsync, context.Method.FullName, requestBytes, started),
                responseHeadersAsync: call.ResponseHeadersAsync,
                getStatusFunc: call.GetStatus,
                getTrailersFunc: call.GetTrailers,
                disposeAction: call.Dispose);
        }

        public override TResponse BlockingUnaryCall<TRequest, TResponse>(
            TRequest request,
            ClientInterceptorContext<TRequest, TResponse> context,
            BlockingUnaryCallContinuation<TRequest, TResponse> continuation)
        {
            var requestBytes = GetRequestSize(request);
            var started = Stopwatch.GetTimestamp();
            var outcome = "Failed";

            try
            {
                var response = continuation(request, context);
                outcome = "OK";
                return response;
            }
            catch (RpcException ex)
            {
                outcome = ex.StatusCode.ToString();
                throw;
            }
            catch (OperationCanceledException)
            {
                outcome = "Cancelled";
                throw;
            }
            finally
            {
                LogCall(context.Method.FullName, outcome, requestBytes, started);
            }
        }

        private async Task<TResponse> LogResponseAsync<TResponse>(
            Task<TResponse> responseTask, string method, int requestBytes, long started)
        {
            var outcome = "Failed";

            try
            {
                var response = await responseTask.ConfigureAwait(false);
                outcome = "OK";
                return response;
            }
            catch (RpcException ex)
            {
                outcome = ex.StatusCode.ToString();
                throw;
            }
            catch (OperationCanceledException)
            {
                outcome = "Cancelled";
                throw;
            }
            finally
            {
                LogCall(method, outcome, requestBytes, started);
            }
        }

        private static int GetRequestSize<TRequest>(TRequest request)
            => request is IMessage message
                ? message.CalculateSize()
                : throw new NotSupportedException("Request-size logging requires a protobuf message.");

        private void LogCall(string method, string outcome, int requestBytes, long started)
        {
            var elapsed = Stopwatch.GetElapsedTime(started);
            var serviceAndMethod = method.TrimStart('/');
            serviceAndMethod = serviceAndMethod[(serviceAndMethod.LastIndexOf('.', serviceAndMethod.IndexOf('/')) + 1)..];
            var roundedDuration = TimeSpan.FromSeconds(Math.Round(elapsed.TotalSeconds));
            logger.LogInformation(
                "{Method} finished with {Outcome}. Request: {RequestSizeMB:F0} MB; Duration: {Duration:c}",
                serviceAndMethod,
                outcome,
                requestBytes / 1_000_000d,
                roundedDuration);

        }
    }
}
