# SURIMI controller

The SURIMI controller is the main component of the SURIMI system, responsible for managing and orchestrating the various services and components within the system. 

It's written in C# and .NET 10.

## Solution structure
The solution contains the following projects:
- SURIMI.AppHost: The Aspire application host project, which launches all necessary services and `simulates` the Kubernetes cluster.
- SURIMI.Controller: The main controller project, which contains the core logic and functionality of the SURIMI system.
- SURIMI.Conroller.Tests: The test project for the SURIMI.Controller, which contains unit tests and integration tests to ensure the correctness of the controller's behavior.
- SURIMI.Gui: The graphical user interface project, which provides a user-friendly interface for interacting with the SURIMI system.

## Simulation Architecture
[See detailed documentation](docs/simulation-architecture.md)

Simulations without POSEIDON fleet segments skip Poseidon calls. The client returns explicit empty catch-disposition, fishing-activity, and sales summaries with the requested date interval so downstream processing and aggregation can continue.

## Harvest control rules

The GUI loads the default harvest control rules for the selected scenario from the controller. Select **Add HCR** to open the rules dialog, select the species rows to include in an experiment and, if needed, edit their biomass limit, biomass base, and maximum fishing mortality. Close the dialog to return to the form; the count shows the selected rows. Unselected rows are not sent. Changing the scenario or submitting an experiment reloads the defaults and clears the selections.

## Outgoing gRPC logging

`GrpcCallLoggingInterceptor` logs each asynchronous or blocking unary RPC after completion with the RPC service/method (without the protobuf package prefix), outcome, request size in decimal MB (1,000,000 bytes), and client-observed duration. Messages look like `FisheryService/InitialiseSimulation finished with OK. Request: 0 MB; Duration: 00:00:05`. MB and seconds are rounded to whole numbers; duration uses `hh:mm:ss` with a day prefix for durations of 24 hours or more. Structured properties include the full-precision `RequestSizeMB` and rounded `Duration` TimeSpan. Size is the uncompressed protobuf payload, excluding transport headers; duration includes transport and waiting for the response, not just server execution. Failed and cancelled response tasks are measured without suppressing their exceptions; the existing error interceptor retains detailed failure logging and informational cancellation logging.

The interceptor is attached to centrally registered clients and `DynamicGrpcClientFactory` clients. The dynamic factory accepts an `ILoggerFactory` to create both interceptor loggers. Existing `LogStep` entries remain separate experiment-progress logs, preserving IDs and simulation dates. Disabled services returning local responses generate no RPC measurement. Streaming calls are not measured.

The controller and GUI call the shared `builder.ConfigureOpenTelemetry()` extension, which uses `OTEL_SERVICE_NAME` with a fallback to `builder.Environment.ApplicationName`, to register OpenTelemetry logging and tracing, and export logs when `OTEL_EXPORTER_OTLP_ENDPOINT` is configured (automatically supplied when launched through `SURIMI.AppHost`). Aspire's Structured logs view receives the message template properties, formatted message, and scopes via OTLP; console output alone does not populate that view. `OTEL_SERVICE_NAME` is preserved so telemetry is associated with the Aspire resource. Do not clear the logging providers after registering OpenTelemetry. The shared `AddServiceDefaults()` currently configures health checks, discovery, and resilience, but not telemetry logging.

## Contract sync

The scheduled and manually dispatched contract sync uses the repository secret
`SURIMI_SYNC_CSVS_TOKEN` to read `SURIMI-data_preprocessing` and create or update
pull requests in this repository. Configure it as a PAT with Contents read access
to `SURIMI-data_preprocessing` and Contents and Pull requests write access to
`SURIMI-controller` (or a classic PAT with `repo` scope). The token owner must
have the corresponding repository access, and any required organization SSO
authorization must be granted.

## Build Docker image

The Surimi-controller docker image will be built and pushed to the GitHub Container Registry (ghcr.io) as part of the CI/CD build process. 

The Surimi-gui docker image will NOT be built and pushed!!!

To build and push the Surimi-GUI docker image, run the following command in the terminal:

```bash
PS C:\Users\<user>\source\repos\SURIMI-controller\surimi-gui> dotnet build /t:BuildPushDockerImage -v:detailed
```

### Secrets
The GitHubToken and the BsrToken are used by this script as secrets. Add them to your secrets if they aren't already there and you get errors like:

```
warning : Your request could not be authenticated by the GitHub Packages service. Please ensure your access token is valid and has the appropriate scopes configured
```

And add the secrets using the following commands:
```bash
PS C:\Users\<user>\source\repos\SURIMI-controller\surimi-gui> dotnet user-secrets set "DockerBuild:GitHubToken" "<github token>"
PS C:\Users\<user>\source\repos\SURIMI-controller\surimi-gui> dotnet user-secrets set "DockerBuild:BsrToken" "<bsr token>"
```

You can see the secrets by right-clicking on the csproj file and selecting "Manage User Secrets". This will open a secrets.json file where you can view and edit your secrets.

If you still get the authentication error, clear the cache with:
```bash
docker builder prune -f
```
Then try to build and push the docker image again.


# Copy the configuration files from local to the S3 bucket

* go to the Developer Powershell
* Check if an alias is present:
`& "C:\Program Files\MinioClient\mc.exe" alias list`
* Add the alias with the following command:
`& "C:\Program Files\MinioClient\mc.exe" alias set surimi https://s3.waw3-1.cloudferro.com 78540c1dda814532a000c8430c9f2558 "YOUR_SECRET_ACCESS_KEY"`

* run the following command to copy the configuration files from your local machine to the S3 bucket:

```powershell
PS C:\Users\<user>\source\repos\SURIMI-controller> .\Sync_S3_Bucket.ps1
```

* The script will prompt you for the bucketname
