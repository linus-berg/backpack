# Core.Kernel

The shared library every Backpack service references: message contracts, data models,
environment-variable configuration, queue names, and the MassTransit, health-check and
OpenTelemetry setup that processors and collectors use. It isn't a service.

## Configuration

`Configuration.GetBackpackVariable(CoreVariables.X)` reads the environment variable named
like the enum member. An unset variable gets its default from `Configuration.cs`; without a
default it throws `NoNullAllowedException`. A variable set to an empty string is empty, not
the default.

| Variable | Default | Meaning |
| :--- | :--- | :--- |
| `BP_RABBIT_MQ_HOST` | `localhost` | RabbitMQ host; always vhost `/` |
| `BP_RABBIT_MQ_USER`, `BP_RABBIT_MQ_PASS` | `guest`, `guest` | RabbitMQ credentials, for AMQP and the management API |
| `BP_RABBIT_MQ_API` | `http://localhost:15672` | RabbitMQ management API |
| `BP_REDIS_HOST` | `localhost` | `host` or `host:port` |
| `BP_REDIS_USER`, `BP_REDIS_PASS` | `default`, `myverylongpassword` | Redis credentials |
| `BP_MONGO_STR` | — | MongoDB connection string, required where MongoDB is used |
| `BP_OTEL_HOST` | `http://localhost:4318` | OTLP endpoint, see [Telemetry](#telemetry-and-logging) |
| `BP_HEALTH_PORT` | `8080` | Port of the [health endpoint](#health-checks); empty turns it off |
| `BP_OIDC_AUTHORITY`, `BP_OIDC_AUDIENCE` | `http://localhost:8090/realms/backpack`, `backpack` | OIDC issuer and client ID (Integration.API) |
| `BP_S3_ENDPOINT`, `BP_S3_ACCESS_KEY`, `BP_S3_SECRET_KEY`, `BP_S3_BUCKET`, `BP_S3_REGION` | — | S3 storage, required where it's used |
| `BP_S3_SESSION_TOKEN` | empty | Session token of temporary S3 credentials |
| `BP_S3_TRACING` | `false` | S3 request tracing |
| `BP_COLLECTOR_DIRECTORY` | `/data/` | Collectors' local working directory |
| `BP_COLLECTOR_HTTP_DELTA` | `true` | Delta links of Collector.Http and Collector.Huggingface |
| `BP_COLLECTOR_HTTP_MODE` | `lake` | Read by Collector.Http, without effect |
| `BP_COLLECTOR_CONTAINER_REGISTRY` | — | Target registry of Collector.Container |
| `BP_API_HOST` | `http://localhost:4001` | Declared, but nothing reads it |

`BP_CREDENTIALS_FILE` isn't one of them: `HostCredentials.FromEnvironment` reads it directly
(see [Collector.Git](../Collector.Git/README.md) for its format).

## Queues

Fixed queues (`Endpoints.cs`):

| Queue | Message | Consumer |
| :--- | :--- | :--- |
| `gateway-ingest-unprocessed` | `ArtifactIngestRequest` | Core.Gateway |
| `gateway-ingest-processed` | `ArtifactProcessedRequest` | Core.Gateway |
| `gateway-ingest-processed-raw` | `ArtifactProcessedRequest` as plain JSON | Core.Gateway |
| `collector-router` | `ArtifactRouteRequest` | Collector.Router |
| `system-event` | `SystemEventMessage` | Core.Gateway |

Module queues come from `ModuleRegistration.AddEndpoint(name, concurrency = 10)` and are
named `<module type>-<name>` in lower case: `processor-npm`, `processor-npm-preview`,
`collector-git`. `ArtifactCollectRequest.GetCollectorModule(location)` maps a location to
`collector-<URI scheme>` (`git://...` goes to `collector-git`), and throws
`InvalidCollectLocationException` when the location has no `://` or isn't an absolute URI;
`TryGetCollectorModule` doesn't throw.

## Messages

| Message | Fields | Sent by, to |
| :--- | :--- | :--- |
| `ArtifactIngestRequest` | `artifact` | API, scheduler → `gateway-ingest-unprocessed` |
| `ArtifactProcessRequest` | `ctx` (GUID), `artifact` | Gateway → `processor-<id>` |
| `ArtifactProcessedRequest` | `context` (GUID), `artifact`, `collect_requests` | Processor → `gateway-ingest-processed` |
| `ArtifactPreviewRequest` / `ArtifactPreviewResponse` | `id`, `processor`, `config` / `artifact`, `error` | API (request/response) → `processor-<id>-preview` |
| `ArtifactRouteRequest` | `artifact` | Gateway, API → `collector-router` |
| `ArtifactCollectRequest` | `location`, `module`, `force`, `storage_path` | Gateway, router, API → `collector-<scheme>` |
| `ReloadSchedulesRequest` | none | Published by the API, consumed by Tracker.Scheduler |
| `SystemEventMessage` | `source`, `message`, `severity`, `user`, `timestamp` | `EventService.LogEvent` → `system-event` |

`MessageExtension` adds `ConsumeContext.Collect(location, module, storage_path)` and
`ConsumeContext<ArtifactProcessRequest>.ProcessorReply(artifact)`, which replies with the
request's `ctx` and no `collect_requests`.

## Models

`Artifact` has `id`, `processor`, `filter`, `filter_type` (`REGEX` or `SEMVER_RANGE`),
`status`, `root`, `config`, `versions` (version string → `ArtifactVersion`, whose `files` map
a name to `{ uri, folder, storage_path }`), and `dependencies`, a set of
`ArtifactDependency` (`id`, `processor`, `config`). Two dependencies are equal when their
`id` is; `processor` is ignored. The other models are `Processor`,
`ProcessorAuxiliaryField`, `Schedule`, `PendingArtifact`, `ApiKey`, `Event`, `NewsPost`,
`ArtifactSummary`, `QueueStatus`, and `Job` with `JobKinds` (`track`, `validate`) and
`JobStates`. The MongoDB driver stores every property named `id` as `_id`.
[Type Reference](../docs/TypeReference.md) describes the fields.

`StoragePath` holds the rules for a file's `storage_path` (see
[Storage path overrides](../STORAGE.md#storage-path-overrides)): `IsSet`, `AreEqual` (null
and empty are the same) and `Validate`, which throws `InvalidStoragePathException`.
`CollectorExtensions.WarnIfStoragePathIgnored` is for collectors that don't apply it.

## Module registration

Processors and collectors register their one consumer with:

```csharp
ModuleRegistration registration = new(ModuleType.PROCESSOR, typeof(Consumer));
registration.AddEndpoint("npm");          // queue processor-npm, 10 concurrent messages
registration.AddEndpoint("npm-preview");  // queue processor-npm-preview
services.Register(registration);
```

`Register` (`RegistrationUtils.cs`) also registers `IEventService` and the
[health endpoint](#health-checks). Each endpoint gets an in-memory outbox (messages the
consumer sends are delivered only once it succeeds), a 180-minute timeout, and this retry
policy:

| Exception | For | Retries |
| :--- | :--- | :--- |
| `ArtifactTimeoutException` | Something took too long | 5 at once, then redelivery after 5, 15 and 30 minutes |
| `ArtifactUpstreamException` | The upstream source failed: network, DNS, TLS, 5xx, a download that ended early | The same |
| `ArtifactRateLimitedException` | The upstream asked to slow down (429, or 503 with `Retry-After`) | Redelivery only, after 5, 15 and 30 minutes; retrying at once would hit the limit again |
| `ArtifactStorageException` | Backpack's own storage failed (S3, the temp disk); Collector.Kernel throws it after waiting up to 10 minutes for S3 | Redelivery only, every 15 minutes for a day, so an S3 outage loses no requests |
| `ArtifactMetadataException` and anything else | A problem that retrying won't fix | None |

The first four derive from `ArtifactTransientException`, the base for failures that may
succeed when tried again; throw the subtype that says what failed. A message that still
fails is discarded: module endpoints have no `_error` queues. Delayed redelivery needs
RabbitMQ's delayed message exchange plugin (the `masstransit/rabbitmq` image has it).

## Health checks

`services.AddHealthEndpoint()` starts `HealthEndpointService`, a minimal HTTP/1.1 listener
on `BP_HEALTH_PORT` (IPv4 and IPv6) for services without a web server, and returns the
health-checks builder. `Register` calls it, so every processor and collector has one;
Core.Gateway and Tracker.Scheduler call it themselves.

- `/healthz/live`: 200 from startup to shutdown, 503 before and after.
- `/healthz/ready`: runs the checks tagged `ready`; 503 if one is unhealthy or the
  MassTransit bus isn't healthy.
- A port that is taken logs a warning, and the service runs without the endpoint.

Add a readiness check with the `ready` tag and a timeout:

```csharp
services.AddHealthEndpoint()
        .AddCheck<MyCheck>("my-dependency", HealthStatus.Unhealthy,
                           new[] { HealthTags.READY }, TimeSpan.FromSeconds(3));
```

Core.Infrastructure adds `AddMongo()` and `AddRedis()`, Collector.Kernel's `AddStorage` the
`s3` check. `HealthReportJson` writes the response body, which Integration.API reuses.

## Telemetry and logging

- `AddTelemetry(registration)` exports traces (MassTransit, HttpClient, Redis) and metrics
  (HttpClient, .NET runtime, MassTransit) over OTLP. The service name is the entry assembly's
  name, and the version is `master`.
- `AddLogging(registration)` (on `IHostBuilder`) replaces the logging providers with
  OpenTelemetry logging, to OTLP and the console.

Both are skipped only when `BP_OTEL_HOST` is empty. It has a default, so telemetry is on
unless you set it to `""`. The exporter always uses gRPC, while the default URL has port
4318, the usual OTLP/HTTP port: point it at the collector's gRPC receiver (normally 4317).

## Other helpers

- `Bin.Execute` runs a binary through CliWrap, captures stdout and stderr, returns `true` when
  the exit code is the expected one, logs stderr as a warning otherwise, and takes extra
  environment variables for secrets.
- `WrapperExtensions.ExecuteWithResult<T>` reads a command's stdout as JSON;
  `ExecuteToConsole` pipes output to the console.
- `HostCredentials` gives per-host credentials from `BP_CREDENTIALS_FILE`.
- `EventService` sends audit events to `system-event`, which Core.Gateway stores in
  `backpack-events`.
- `ICollector` and `IProcessor` are the consumer interfaces modules implement.
