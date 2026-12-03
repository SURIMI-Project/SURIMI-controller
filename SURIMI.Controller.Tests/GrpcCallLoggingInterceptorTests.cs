using System.Diagnostics;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.Extensions.Logging;
using SURIMI_controller.Services;

namespace SURIMI.Controller.Tests
{
    public class GrpcCallLoggingInterceptorTests
    {
        private static readonly Method<StringValue, StringValue> Method = new(
            MethodType.Unary,
            "test.Service",
            "Call",
            Marshallers.Create<StringValue>(message => message.ToByteArray(), data => StringValue.Parser.ParseFrom(data)),
            Marshallers.Create<StringValue>(message => message.ToByteArray(), data => StringValue.Parser.ParseFrom(data)));

        private static ClientInterceptorContext<StringValue, StringValue> CreateContext()
            => new(Method, "localhost", new CallOptions());

        [Fact]
        public async Task AsyncUnaryCall_LogsAfterCompletionWithSizeAndDurationAndPreservesCall()
        {
            // Arrange
            var logger = new RecordingLogger();
            var sut = new GrpcCallLoggingInterceptor(logger);
            var request = new StringValue { Value = new string('x', 1_000_000) };
            var response = new StringValue { Value = "response" };
            var source = new TaskCompletionSource<StringValue>(TaskCreationOptions.RunContinuationsAsynchronously);
            var headers = Task.FromResult(new Metadata { { "header", "value" } });
            var trailers = new Metadata { { "trailer", "value" } };
            var disposed = false;
            var original = new AsyncUnaryCall<StringValue>(
                source.Task, headers, () => Status.DefaultSuccess, () => trailers, () => disposed = true);
            var context = CreateContext();

            // Act
            var wrapped = sut.AsyncUnaryCall(request, context, (message, forwardedContext) =>
            {
                Assert.Same(request, message);
                Assert.Equal(context, forwardedContext);
                return original;
            });
            Assert.Empty(logger.Entries);
            Assert.False(wrapped.ResponseAsync.IsCompleted);
            var waitingStarted = Stopwatch.GetTimestamp();
            await Task.Delay(20);
            var minimumDuration = Stopwatch.GetElapsedTime(waitingStarted).TotalSeconds;
            source.SetResult(response);
            var actual = await wrapped.ResponseAsync;
            wrapped.Dispose();

            // Assert
            Assert.Same(response, actual);
            Assert.Same(headers, wrapped.ResponseHeadersAsync);
            Assert.Equal(Status.DefaultSuccess, wrapped.GetStatus());
            Assert.Same(trailers, wrapped.GetTrailers());
            Assert.True(disposed);
            var entry = Assert.Single(logger.Entries);
            Assert.Equal(LogLevel.Information, entry.Level);
            Assert.Equal("Service/Call", entry.Properties["Method"]);
            Assert.Equal("OK", entry.Properties["Outcome"]);
            Assert.Equal(1.000004d, Assert.IsType<double>(entry.Properties["RequestSizeMB"]), 9);
            Assert.True(Assert.IsType<TimeSpan>(entry.Properties["Duration"]).TotalSeconds >= minimumDuration - 0.5);
            Assert.Matches(@"^Service/Call finished with OK\. Request: 1 MB; Duration: (\d+\.)?\d{2}:\d{2}:\d{2}$", entry.Message);
        }

        [Theory]
        [InlineData(StatusCode.Unavailable)]
        [InlineData(StatusCode.Cancelled)]
        public async Task AsyncUnaryCall_RpcFailureLogsStatusAndPreservesException(StatusCode statusCode)
        {
            // Arrange
            var logger = new RecordingLogger();
            var sut = new GrpcCallLoggingInterceptor(logger);
            var exception = new RpcException(new Status(statusCode, "test failure"));
            using var original = CreateCall(Task.FromException<StringValue>(exception));

            // Act
            using var wrapped = sut.AsyncUnaryCall(new StringValue(), CreateContext(), (_, _) => original);
            var actual = await Assert.ThrowsAsync<RpcException>(() => wrapped.ResponseAsync);

            // Assert
            Assert.Same(exception, actual);
            var entry = Assert.Single(logger.Entries);
            Assert.Equal(LogLevel.Information, entry.Level);
            Assert.Equal(statusCode.ToString(), entry.Properties["Outcome"]);
            Assert.Equal(0d, entry.Properties["RequestSizeMB"]);
        }

        [Fact]
        public async Task AsyncUnaryCall_CancelledTaskRemainsCancelled()
        {
            // Arrange
            var logger = new RecordingLogger();
            var sut = new GrpcCallLoggingInterceptor(logger);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            using var original = CreateCall(Task.FromCanceled<StringValue>(cts.Token));

            // Act
            using var wrapped = sut.AsyncUnaryCall(new StringValue(), CreateContext(), (_, _) => original);
            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wrapped.ResponseAsync);

            // Assert
            Assert.Equal(cts.Token, exception.CancellationToken);
            Assert.True(wrapped.ResponseAsync.IsCanceled);
            var entry = Assert.Single(logger.Entries);
            Assert.Equal(LogLevel.Information, entry.Level);
            Assert.Equal("Cancelled", entry.Properties["Outcome"]);
        }

        [Fact]
        public async Task AsyncUnaryCall_UnexpectedFailureIsNotSuppressed()
        {
            // Arrange
            var logger = new RecordingLogger();
            var sut = new GrpcCallLoggingInterceptor(logger);
            var exception = new InvalidOperationException("test failure");
            using var original = CreateCall(Task.FromException<StringValue>(exception));

            // Act
            using var wrapped = sut.AsyncUnaryCall(new StringValue(), CreateContext(), (_, _) => original);
            var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => wrapped.ResponseAsync);

            // Assert
            Assert.Same(exception, actual);
            Assert.Equal("Failed", Assert.Single(logger.Entries).Properties["Outcome"]);
        }

        [Fact]
        public void BlockingUnaryCall_LogsSizeAndReturnsOriginalResponse()
        {
            // Arrange
            var logger = new RecordingLogger();
            var sut = new GrpcCallLoggingInterceptor(logger);
            var request = new StringValue { Value = "payload" };
            var response = new StringValue { Value = "response" };
            var context = CreateContext();

            // Act
            var actual = sut.BlockingUnaryCall(request, context, (message, forwardedContext) =>
            {
                Assert.Same(request, message);
                Assert.Equal(context, forwardedContext);
                return response;
            });

            // Assert
            Assert.Same(response, actual);
            var entry = Assert.Single(logger.Entries);
            Assert.Equal("OK", entry.Properties["Outcome"]);
            Assert.Equal("Service/Call", entry.Properties["Method"]);
            Assert.Equal(0.000009d, entry.Properties["RequestSizeMB"]);
            Assert.True(Assert.IsType<TimeSpan>(entry.Properties["Duration"]) >= TimeSpan.Zero);
            Assert.Matches(@"^Service/Call finished with OK\. Request: 0 MB; Duration: (\d+\.)?\d{2}:\d{2}:\d{2}$", entry.Message);
        }

        [Theory]
        [InlineData(StatusCode.Unavailable)]
        [InlineData(StatusCode.Cancelled)]
        public void BlockingUnaryCall_RpcFailureLogsStatusAndPreservesException(StatusCode statusCode)
        {
            // Arrange
            var logger = new RecordingLogger();
            var sut = new GrpcCallLoggingInterceptor(logger);
            var exception = new RpcException(new Status(statusCode, "test failure"));

            // Act
            var actual = Assert.Throws<RpcException>(() => sut.BlockingUnaryCall(
                new StringValue(), CreateContext(), (_, _) => throw exception));

            // Assert
            Assert.Same(exception, actual);
            var entry = Assert.Single(logger.Entries);
            Assert.Equal(LogLevel.Information, entry.Level);
            Assert.Equal(statusCode.ToString(), entry.Properties["Outcome"]);
        }

        private static AsyncUnaryCall<StringValue> CreateCall(Task<StringValue> response)
            => new(response, Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(), () => { });

        private sealed record LogEntry(LogLevel Level, Dictionary<string, object?> Properties, string Message);

        private sealed class RecordingLogger : ILogger<GrpcCallLoggingInterceptor>
        {
            public List<LogEntry> Entries { get; } = [];

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var properties = Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(state);
                Entries.Add(new LogEntry(logLevel, properties.ToDictionary(pair => pair.Key, pair => pair.Value), formatter(state, exception)));
            }
        }
    }
}
