# Core.Infrastructure

Implementations of the [Core.Services](../Core.Services/README.md) interfaces, backed by
MongoDB, Redis, MassTransit and the RabbitMQ management API, plus the background job runner
and the host builder for processors. Used by Core.Gateway, Integration.API and
Tracker.Scheduler; several processors reference it for `ProcessorHost`.

## MongoDatabase (`ICoreDatabase`)

Connects with `BP_MONGO_STR` (no default) and always uses the database `backpack`. It's
registered per scope, so in Core.Gateway and Integration.API a missing or malformed
connection string only shows when the first message or request needs the database;
Tracker.Scheduler uses it at startup and fails at once.

| Collection | Contents | `_id` |
| :--- | :--- | :--- |
| `<processor id>`, e.g. `npm` | The `Artifact`s of that processor, roots and dependencies | artifact ID |
| `backpack-processors` | `Processor` definitions | processor ID |
| `backpack-schedules` | `Schedule`s | GUID string |
| `backpack-jobs` | `Job`s: background re-tracks and validations | GUID string |
| `backpack-events` | The `Event` audit log, read newest first (100 by default) | GUID string |
| `pending-approvals` | `PendingArtifact`s waiting for approval | artifact ID |
| `backpack-api-keys` | `ApiKey`s; the key is stored in plain text in `key` | GUID string |
| `backpack-news` | `NewsPost`s, read newest first (50 by default) | GUID string |

- `UpdateArtifact`, `UpdateProcessor` and `UpdateSchedule` replace the document with the same
  `_id` and don't insert one, so updating a document that doesn't exist does nothing.
- A file's `storage_path` is only written when it's set, so artifacts without one are stored
  as before the field existed.
- The only indexes are those of `backpack-jobs` (see below). `GetApiKey(key)` looks a key
  up by an exact match on `key`.

## CoreCache (`ICoreCache`)

Records which artifacts an ingest has processed already, so the gateway processes each
dependency once per tree.

| Key | Type | Members | TTL |
| :--- | :--- | :--- | :--- |
| `<context GUID>` | Set | artifact IDs | 2 days, set when the context is created |

- `InitKey(id)` creates a GUID, adds `id` and sets the expiry.
- `AddToCache(id, ctx)` adds `id` and leaves the expiry as it is.
- `InCache(id, ctx)` is `false` if the key doesn't exist, otherwise set membership.

Keys have no prefix and use database 0.

## ArtifactService (`IArtifactService`)

Sends messages through the calling scope's send endpoint provider, so inside a gateway
consumer they go through its outbox.

| Method | Does |
| :--- | :--- |
| `AddArtifact(id, processor, filter, config, root)` | Returns the stored artifact unchanged, or inserts a new one |
| `Ingest(artifact)` | `ArtifactIngestRequest` to `gateway-ingest-unprocessed` |
| `Process(artifact, ctx?)` | Creates a context (or adds to `ctx`) and sends `ArtifactProcessRequest` to `processor-<processor>` |
| `Route(artifact)` | `ArtifactRouteRequest` to `collector-router` |
| `Collect(...)` | `ArtifactCollectRequest` to `collector-<scheme>`; `InvalidCollectLocationException` for a location without a scheme |
| `Track(id, processor)` / `Track(artifact, processor)` | Re-tracks one stored artifact, root or not: collects `artifact.id` for a `direct_collect` processor, ingests it otherwise. `Track(id, ...)` returns `false` if it isn't stored. |
| `Validate(id, processor, force)` / `Validate(artifact, processor, force)` | Collects `artifact.id` with `force` for a `direct_collect` processor, routes the stored artifact otherwise. `ArgumentException` if it isn't stored. |

The overloads without an artifact (`Track()`, `Track(processor)`, `Validate()`,
`Validate(processor)`) are no longer called; bulk runs go through `JobRunner`. Processor IDs
aren't checked: for an unknown one `GetProcessor` returns null and `Track`/`Validate` throw.

## Background jobs (`MongoJobService`, `JobRunner`)

Re-tracking or validating many artifacts (the API's bulk actions, the Jobs page,
Tracker.Scheduler) runs as a job stored in `backpack-jobs`, so every API replica and the
scheduler see the same jobs and only one runs at a time.

- `TryStart(kind, processor, user)` starts a job unless one is running: a unique partial index
  on `lock_key` lets only one job hold the lock, and a second start is refused (the API
  answers 409).
- Scheduled runs are added as `waiting` (`AddWaiting`) and start when nothing else runs
  (`TryRun`).
- `JobRunner` streams the artifacts (roots for a re-track, every artifact for a validation),
  calls `Track` or `Validate` for each, saves progress every second and a heartbeat every
  10 seconds, and stops when cancelled.
- A job whose service sent no heartbeat for 2 minutes is marked `interrupted` and its lock
  released, the next time anything uses the job service.
- Each job writes a start and an end event (source `Jobs`).
- Indexes: `one_running_job` (unique, partial on `lock_key`), `newest_first`, and
  `expire_finished`, which removes finished jobs after 90 days.

## RabbitMqStatusService (`IStatusService`)

Uses the management API at `BP_RABBIT_MQ_API` with basic auth (`BP_RABBIT_MQ_USER`,
`BP_RABBIT_MQ_PASS`).

- `QueueStatus()` reads `GET api/queues`, keeps queues whose names start with `collector`,
  `gateway`, `processor` or `system`, and skips names containing `error`. Egress is the ack
  rate, ingress the publish rate.
- `PurgeQueue(name)` sends `DELETE api/queues/%2F/<name>/contents` (vhost `/`), for any
  queue name.

## Health checks

`AddMongo` and `AddRedis` add the `mongodb` and `redis` readiness checks used by
`/healthz/ready`, each with a 3-second timeout.

## ProcessorHost

`ProcessorHost.Create(args, registration, configure)` builds a processor host with logging
(to OTLP when it's configured), telemetry, `Register(registration)` and an idle heartbeat
worker. Processors generated from the template, such as Processor.Galaxy, use it.

The project file also references `Dapper`, `Dapper.Contrib` and `Microsoft.Data.SqlClient`,
which nothing uses.
