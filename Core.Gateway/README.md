# Core.Gateway

The worker that drives ingestion. It sends artifacts to their processor, compares each reply
with MongoDB, stores what changed, hands the files to the collectors, and walks the
dependency tree. A Redis set per ingest makes sure each artifact is processed once per
tree. It also stores system events.

| | |
| :--- | :--- |
| Consumes | `gateway-ingest-unprocessed`, `gateway-ingest-processed`, `gateway-ingest-processed-raw`, `system-event` |
| Sends | `processor-<id>`, `collector-router`, `collector-<scheme>` |
| Stores | MongoDB (artifact collections, `backpack-events`), Redis (ingest contexts) |
| Image | `ghcr.io/linus-berg/backpack/core/gateway` |

## Queues

| Queue | Message | Does |
| :--- | :--- | :--- |
| `gateway-ingest-unprocessed` | `ArtifactIngestRequest` | Starts a new ingest |
| `gateway-ingest-processed` | `ArtifactProcessedRequest` | Handles a processor's reply |
| `gateway-ingest-processed-raw` | `ArtifactProcessedRequest` | The same, for plain JSON without a MassTransit envelope (see [Raw Integration](../docs/RawIntegration.md)) |
| `system-event` | `SystemEventMessage` | Stores an `Event` in `backpack-events` |

## Flow

1. **Ingest.** A new context GUID is created in Redis: a set holding the artifact's ID,
   expiring after 2 days. An `ArtifactProcessRequest { ctx, artifact }` goes to
   `processor-<processor>`.
2. **Reply.** The processor answers with `ArtifactProcessedRequest { context, artifact,
   collect_requests }`.
3. **Change check.** The stored artifact is loaded from the collection named after the
   processor. The reply counts as changed if nothing is stored, or if any of these differ:
   `id`, `processor`, `filter`, `root`, `config`, the version keys, each version's `status`
   and files (name, `uri`, `folder`, `storage_path`), or the set of dependency IDs.
   `filter_type` and the dependencies' `processor` and `config` aren't compared.
4. **Unchanged:** processing stops. Nothing is collected, and the dependencies are not
   visited.
5. **Changed:** the stored document is replaced by the reply's artifact. Every entry of
   `collect_requests` goes to `collector-<scheme>`, and an `ArtifactRouteRequest` goes to
   `collector-router`, which sends the files of the versions that match the filter.
6. **Dependencies** (changed artifacts only): for each dependency whose ID isn't in the
   context set yet, the stored artifact is loaded, or a new non-root one is inserted with no
   filter; its ID is added to the set, and an `ArtifactProcessRequest` with the same context
   continues at step 2.

## Retries and failures

The four endpoints take 10 messages at a time, retry any exception after 100, 200, 500, 800
and 1000 ms, and use an in-memory outbox, so the messages a consumer sends are delivered only
once it completes. Unlike processors and collectors, a message that still fails is moved to
`<queue>_error` (e.g. `gateway-ingest-processed_error`) rather than discarded. The GUI's
Status page hides those queues; look in RabbitMQ's management UI.

The MongoDB update and the Redis writes aren't part of the outbox. If an attempt fails after
the artifact was saved (for example on an invalid location in `collect_requests`), the retry
finds the artifact unchanged and stops at step 4: that attempt's collect requests, route
request and dependency messages are never sent. Validating the artifact routes it again, but
doesn't resend `collect_requests` or visit dependencies.

## Settings

| Variable | Default | Meaning |
| :--- | :--- | :--- |
| `BP_RABBIT_MQ_HOST`, `BP_RABBIT_MQ_USER`, `BP_RABBIT_MQ_PASS` | `localhost`, `guest`, `guest` | RabbitMQ, vhost `/` |
| `BP_REDIS_HOST`, `BP_REDIS_USER`, `BP_REDIS_PASS` | `localhost`, `default`, `myverylongpassword` | Redis; connected at startup, which fails if it's unreachable |
| `BP_MONGO_STR` | — | **Required.** Read when the first message is handled, not at startup. |
| `BP_OTEL_HOST` | `http://localhost:4318` | OTLP export (gRPC) of logs, traces and metrics; empty turns it off |
| `BP_HEALTH_PORT` | `8080` | `/healthz/live` and `/healthz/ready` (RabbitMQ, MongoDB, Redis); empty turns them off |

`dotnet run --project Core.Gateway` uses `Properties/launchSettings.json` (RabbitMQ and Redis
on localhost, `mongodb://root:example@localhost:27017`).

## Things to know

- The reply's artifact replaces the stored document completely, so a processor has to
  return `root`, `filter`, `filter_type` and `config` as it received them. Otherwise a root
  artifact can, for example, become a non-root one.
- If no document is stored (it was deleted during processing), the update doesn't insert
  one, but collection and dependencies still run.
- Dependencies are only visited below artifacts that changed, and re-tracks start from root
  artifacts, so a dependency is processed again only when something that depends on it
  changes.
- The context set holds artifact IDs only: two dependencies with the same ID but different
  processors in one tree are processed once.
- Adding to a context doesn't renew its expiry. If an ingest outlives its 2 days, the next
  dependency recreates the set without one.
