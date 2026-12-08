# Core.Services

The interfaces of the core services, without implementations; those are in
[Core.Infrastructure](../Core.Infrastructure/README.md). Core.Gateway, Integration.API and
Tracker.Scheduler register the implementations and depend on these interfaces.

| Interface | Implementation | Purpose |
| :--- | :--- | :--- |
| `IArtifactService` | `ArtifactService` | Add artifacts; send ingest, process, route and collect messages; track and validate |
| `ICoreDatabase` | `MongoDatabase` | Artifacts (including streaming, counts and summaries for large collections), processors, schedules, events, pending approvals, API keys, news posts |
| `ICoreCache` | `CoreCache` | The Redis sets of ingest contexts |
| `IStatusService` | `RabbitMqStatusService` | Queue statistics and purging through the RabbitMQ management API |
| `IJobService` | `MongoJobService` | Background jobs: start (`JobStart`), progress and cancellation (`JobSignal`, `JobCancel`) |

Core.Infrastructure's README describes what each implementation does, the MongoDB
collections and the Redis keys.

The project file references `Dapper` and `Dapper.Contrib` (one of them through a `HintPath`
into a local NuGet cache), `MassTransit` and `StackExchange.Redis`; nothing here uses
Dapper.
