using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace SURIMI.Controller.Tests
{
    public class OpenTelemetryConfigurationTests
    {
        [Theory]
        [InlineData("aspire-service", "fallback", "aspire-service")]
        [InlineData(null, "fallback", "fallback")]
        [InlineData(null, null, "test-application")]
        [InlineData(" ", " ", "test-application")]
        public void ConfigureOpenTelemetry_UsesConfiguredOrFallbackServiceName(
            string? configuredName, string? fallbackName, string expectedName)
        {
            // Arrange
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
            {
                ApplicationName = "test-application"
            });
            builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = null;
            builder.Configuration["OTEL_SERVICE_NAME"] = configuredName;

            // Act
            var result = builder.ConfigureOpenTelemetry(fallbackName);
            using var host = builder.Build();
            var provider = host.Services.GetRequiredService<TracerProvider>();

            // Assert
            Assert.Same(builder, result);
            Assert.Equal(expectedName, provider.GetResource().Attributes.Single(pair => pair.Key == "service.name").Value);
        }

        [Fact]
        public void ConfigureOpenTelemetry_PreservesFormattedMessagePropertiesAndScopes()
        {
            // Arrange
            var builder = Host.CreateApplicationBuilder();
            builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = null;
            builder.Configuration["OTEL_SERVICE_NAME"] = "test-service";
            builder.ConfigureOpenTelemetry();
            var exporter = new RecordingExporter();
            builder.Logging.AddOpenTelemetry(options =>
                options.AddProcessor(new SimpleLogRecordExportProcessor(exporter)));
            using var host = builder.Build();
            var logger = host.Services.GetRequiredService<ILogger<OpenTelemetryConfigurationTests>>();

            // Act
            using (logger.BeginScope(new Dictionary<string, object?> { ["ExperimentId"] = "experiment-1" }))
            {
                logger.LogInformation("Request: {RequestSizeMB} MB", 12);
            }

            // Assert
            Assert.Equal("Request: 12 MB", exporter.Message);
            Assert.Equal(12, exporter.Attributes["RequestSizeMB"]);
            Assert.Equal("experiment-1", exporter.ScopeAttributes["ExperimentId"]);
        }

        private sealed class RecordingExporter : BaseExporter<LogRecord>
        {
            public string? Message { get; private set; }
            public Dictionary<string, object?> Attributes { get; } = [];
            public Dictionary<string, object?> ScopeAttributes { get; } = [];

            public override ExportResult Export(in Batch<LogRecord> batch)
            {
                foreach (var record in batch)
                {
                    Message = record.FormattedMessage;
                    foreach (var attribute in record.Attributes ?? [])
                    {
                        Attributes[attribute.Key] = attribute.Value;
                    }
                    record.ForEachScope((scope, state) =>
                    {
                        foreach (var attribute in scope)
                        {
                            state[attribute.Key] = attribute.Value;
                        }
                    }, ScopeAttributes);
                }
                return ExportResult.Success;
            }
        }
    }
}
