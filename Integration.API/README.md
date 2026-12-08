# Integration.API

The ASP.NET Core 8 REST API behind the GUI and scripts. It reads and writes MongoDB directly,
sends work to the gateway and the collectors over RabbitMQ, asks processors for previews
(request/response), and reads queue statistics from the RabbitMQ management API.

| | |
| :--- | :--- |
| Routes | Under `/api` (case-insensitive), plus `/healthz/live`, `/healthz/ready` and, in Development, `/swagger` |
| Port | 8080 in the container; the GUI expects the API on port 8004 of its own host name |
| Image | `ghcr.io/linus-berg/backpack/integration/api` |

## Running and ports

`dotnet run --project Integration.API` uses `Properties/launchSettings.json`: it listens on
`https://localhost:4000`, `http://localhost:4001` and `http://localhost:8004`, sets
`ASPNETCORE_ENVIRONMENT=Development`, and points at RabbitMQ, Redis and MongoDB on localhost.

The GUI calls the API at `<protocol>//<GUI host name>:8004/api`, so the API has to be
reachable on port 8004 of the host that serves the GUI. The image is based on
`mcr.microsoft.com/dotnet/aspnet:8.0` and listens on 8080 (`ASPNETCORE_HTTP_PORTS`; the
Dockerfile's `EXPOSE 80` and `443` don't change that): publish 8004 to container port 8080.

## Settings

| Variable | Default | Meaning |
| :--- | :--- | :--- |
| `BP_MONGO_STR` | — | **Required.** Read on the first request that needs MongoDB. |
| `BP_REDIS_HOST`, `BP_REDIS_USER`, `BP_REDIS_PASS` | `localhost`, `default`, `myverylongpassword` | Connected at startup, which fails if Redis is unreachable; the API writes no Redis keys itself |
| `BP_RABBIT_MQ_HOST`, `BP_RABBIT_MQ_USER`, `BP_RABBIT_MQ_PASS` | `localhost`, `guest`, `guest` | RabbitMQ, vhost `/`; the user also signs in to the management API |
| `BP_RABBIT_MQ_API` | `http://localhost:15672` | The management API, for queue statistics and purging |
| `BP_OIDC_AUTHORITY` | `http://localhost:8090/realms/backpack` | Token issuer and metadata source |
| `BP_OIDC_AUDIENCE` | `backpack` | The OIDC client ID; selects the client roles in the token |
| `BP_LOGS` | `logs/` | Directory of the log file `backpack_api.log` |
| `BP_OTEL_HOST` | `http://localhost:4318` | OTLP export (gRPC) of traces and metrics, not logs; empty turns it off |
| `ASPNETCORE_ENVIRONMENT` | `Production` | `Development` turns Swagger on |
| `BP_S3_ENDPOINT`, `BP_S3_REGION`, `BP_S3_BUCKET`, `BP_S3_ACCESS_KEY`, `BP_S3_SECRET_KEY` | — | Optional: with all five set, the Status page shows whether the bucket is reachable. The API never writes to it. |

An empty `BP_OIDC_AUTHORITY` or `BP_OIDC_AUDIENCE` stops startup with "OIDC is not
configured."

## Authentication

**Bearer token** (`Authorization: Bearer <jwt>`), the default scheme:

- The issuer must equal `BP_OIDC_AUTHORITY`, with or without a trailing slash, and the
  lifetime is checked. Metadata is fetched from the authority, which may be plain HTTP.
- The audience is **not** checked: any unexpired token from that issuer is accepted.
- The user name is the `preferred_username` claim.
- Every entry of `resource_access.<BP_OIDC_AUDIENCE>.roles` and every `roles` claim becomes a
  role; realm roles (`realm_access.roles`) aren't read. In Keycloak, give administrators the
  client role `Administrator` on the client whose ID is `BP_OIDC_AUDIENCE`.

**API key** (`X-API-KEY: <key>`, scheme `ApiKey`):

- The key is looked up by exact match in `backpack-api-keys`, where it's stored in plain
  text. Without the header the scheme does nothing; an unknown key gives 401 unless a valid
  bearer token is also sent.
- The caller's name is the key's `name`, and its role `Administrator` if `is_admin` is set,
  otherwise `User`.
- `POST /api/apikey` creates keys (32 hex characters). Only that response contains the full
  key.

The default policy accepts an authenticated user from either scheme, wherever a controller
has a plain `[Authorize]`, including actions that add `[Authorize(Roles = "Administrator")]`.
`ApiKeyController` and `DELETE /api/status/queue/{queue_name}` have only the role attribute,
so only the bearer token is evaluated there, and an API key gets 401.

## Endpoints

**anon**: no authentication. **user**: any authenticated caller (bearer or API key).
**admin**: the `Administrator` role (bearer or admin API key). **admin, bearer**: the
`Administrator` role, bearer token only.

JSON property names arrive in camelCase (`message`, `valid`); snake_case ones such as
`processor_id` arrive as they are.

| Method | Route | Auth | Description |
| :--- | :--- | :--- | :--- |
| GET | `/healthz/live` | anon | 200 while the API runs; checks nothing |
| GET | `/healthz/ready` | anon | MongoDB, Redis and the MassTransit bus; RabbitMQ, its management API, S3 and the OIDC provider can only degrade it. 503 when one is unhealthy. See [Health checks](../docs/DeploymentGuide.md#health-checks). |
| GET | `/api/auth/oidc` | anon | `{ authority, client_id }`, which the GUI uses to sign in |
| GET | `/api/auth/me` | user | The caller's name and roles |
| GET | `/api/apikey` | admin, bearer | Keys: `id`, `name`, `key_preview` (first and last 4 characters), `is_admin`, `created_at`, `created_by` |
| POST | `/api/apikey` | admin, bearer | Body `{name, is_admin}`; creates a key and returns it in full |
| DELETE | `/api/apikey/{id}` | admin, bearer | Deletes a key; 400 if not found |
| GET | `/api/artifact/counts` | user | `[{processor, roots, total}]` for every processor |
| GET | `/api/artifact/all?processor=&only_roots=` | user | Summaries of a processor's artifacts (version and dependency counts) |
| GET | `/api/artifact?processor=&id=` | user | The full artifact; 404 if not found |
| POST | `/api/artifact/preview` | user | Body `{id, processor, filter, config}`; asks `processor-<processor in lower case>-preview` and returns the artifact, or 400 with the processor's error. Nothing is stored. |
| POST | `/api/artifact` | user | Body `{id, processor, filter, config}`; adds a root artifact (see below) |
| GET | `/api/artifact/pending` | admin | Requests waiting for approval |
| POST | `/api/artifact/approve` | admin | Body `{id, processor}`; creates the artifact from the request, deletes the request, starts the ingest or collect; 404 if there's no such request |
| POST | `/api/artifact/reject` | admin | Body `{id, processor, reason?}`; deletes the request, with the reason in the event log; 404 if there's no such request |
| POST | `/api/artifact/track` | user | Body `{id, processor}`; re-tracks the stored artifact (ingests it, or collects it for `direct_collect`); 400 if it isn't stored |
| POST | `/api/artifact/track/all` | admin | Starts a [job](#background-jobs) re-tracking the root artifacts of every processor; 202 with the job, or 409 while a job runs |
| POST | `/api/artifact/validate` | user | Body `{id, processor, force}`; routes the stored artifact to `collector-router`, or collects it with `force` for `direct_collect` (Force collect in the GUI) |
| POST | `/api/artifact/validate/all` | admin | Starts a job validating every artifact, dependencies included, of every processor; 202, or 409 while a job runs |
| DELETE | `/api/artifact` | admin | Body `{id, processor}`; deletes the metadata document and returns it; stored files stay |
| POST | `/api/artifact/collect` | user | Body `{location, module, storage_path?}`; sends an `ArtifactCollectRequest` to `collector-<scheme>`, without `force`. Only administrators may send a `storage_path` ([Storage path overrides](../STORAGE.md#storage-path-overrides)): anyone else gets 403 and a WARNING event, and an invalid one 400. |
| GET | `/api/container/container` | anon | A leftover test: collects `docker-archive://docker.io/nginx:latest`, without waiting for the send, so errors are lost |
| GET | `/api/event?limit=100` | user | The newest events |
| GET | `/api/news?limit=50` | user | The newest news posts |
| POST | `/api/news` | admin | Body `{title, content}`; the author is the caller |
| DELETE | `/api/news/{id}` | admin | Deletes a post; 404 if not found |
| GET | `/api/processor/processors` | user | Every processor; `config` as a JSON string |
| POST | `/api/processor` | admin | Body `{processor_id, requires_approval, multi_add, is_external, preview_enabled}`; `direct_collect` can't be set here. An existing ID gives 500 (duplicate key). |
| POST | `/api/processor/update` | admin | Body `{processor_id, description, config, direct_collect, requires_approval, multi_add, is_external, preview_enabled}`; `config` is a JSON string of extra fields |
| DELETE | `/api/processor/{id}` | admin | Deletes the processor definition (its artifacts stay); 400 if not found |
| GET | `/api/scheduler` | user | Schedules, with `next_run` (UTC) computed by Cronos |
| POST | `/api/scheduler` | admin | Body `{processor, cron, id?}`; adds a schedule (generating an ID if missing) and publishes `ReloadSchedulesRequest`; 400 for a missing or invalid cron, 500 for an existing ID |
| PUT | `/api/scheduler` | admin | Body `{id, processor, cron}`; replaces the schedule with that ID and publishes `ReloadSchedulesRequest`; an unknown ID answers 200 and changes nothing |
| DELETE | `/api/scheduler/{id}` | admin | Deletes a schedule (204, or 404) and publishes `ReloadSchedulesRequest` |
| POST | `/api/scheduler/validate` | admin | Body `{processor, cron}`; `{ valid, nextOccurrences }` (the next 5, UTC), or 400 with `{ valid: false, error }` |
| POST | `/api/scheduler/trigger/{processor}` | admin | Starts a job re-tracking one processor now; 202, 409 while a job runs, 404 for an unknown processor. `last_run` isn't updated. |
| GET | `/api/jobs?limit=` | admin | Jobs, newest first (50 by default, at most 200), waiting and running ones included |
| GET | `/api/jobs/{id}` | admin | One job; 404 if not found |
| POST | `/api/jobs` | admin | Body `{kind: "track" \| "validate", processor?}`; starts a job for one processor or, without `processor`, all of them. 202 with the job; 409 `{message, job}` with the running job; 400 for an unknown kind; 404 for an unknown processor. |
| POST | `/api/jobs/{id}/cancel` | admin | Cancels a waiting job, or asks the running one to stop after the artifact it's on. 202; 409 if it already ended; 404 if not found. |
| GET | `/api/status/status` | anon | Always `Backpack is OK.`; checks nothing |
| GET | `/api/status/queue` | anon | Each queue's messages, consumers and rates, from the management API |
| GET | `/api/status/health` | user | `{status, checked_at, checks: [{name, status, description, duration_ms}]}` for `rabbitmq`, `rabbitmq-management`, `mongodb`, `redis`, `s3` (only with the `BP_S3_*` settings) and `oidc`, for the Status page. A dependency that is down is `Unhealthy` here, even where it only degrades readiness. Results are shared for 10 seconds. |
| DELETE | `/api/status/queue/{queue_name}` | admin, bearer | Purges a queue, any queue; 400 if that fails |

Cron expressions are checked with Cronos, six fields with seconds first. Tracker.Scheduler
runs them with Quartz, which is stricter; see
[Schedules](../docs/Configuration.md#schedules).

### Adding an artifact (`POST /api/artifact`)

1. The processor is loaded. For a `direct_collect` processor the `id` has to be a URL with a
   scheme (`git://host/owner/repo`), otherwise the answer is 400.
2. If the artifact isn't stored yet, the processor has `requires_approval`, and the caller
   isn't an administrator, a `PendingArtifact` is added to `pending-approvals` and the
   request ends.
3. Otherwise a new artifact is stored with `root = true`, or an existing non-root one becomes
   a root. An existing root answers 200 with `"<processor>/<id> already Exists!"` and nothing
   is sent.
4. For an `is_external` processor nothing more happens. A `direct_collect` processor gets an
   `ArtifactCollectRequest` for the `id`, any other an `ArtifactIngestRequest`.

## Messages sent

| Trigger | Message | To |
| :--- | :--- | :--- |
| Add, approve or track (not direct), re-track jobs | `ArtifactIngestRequest` | `gateway-ingest-unprocessed` |
| Add, approve, track or validate (direct), validate jobs (direct), `/collect` | `ArtifactCollectRequest` | `collector-<scheme>` |
| Validate (not direct), validate jobs | `ArtifactRouteRequest` | `collector-router` |
| Preview | `ArtifactPreviewRequest`, a request with a 30-second timeout | `processor-<id>-preview` |
| Adding, changing or deleting a schedule | `ReloadSchedulesRequest` (published) | Tracker.Scheduler |
| Most write actions, and job start and end | `SystemEventMessage` | `system-event`, stored by the gateway in `backpack-events` |

## Errors

- Unhandled exceptions become a 500 `application/problem+json` (status, title, traceId) in
  every environment, without a stack trace.
- `InvalidCollectLocationException` becomes a 400 titled `Invalid artifact location`.
- A body that fails model binding (e.g. a missing required property) gets a 400 with the
  validation errors.
- Many actions answer 400 and 404 with a plain string, e.g. `Artifact not found`.
- A processor ID that isn't defined makes `POST /api/artifact`, `/approve`, `/validate` and
  `/api/processor/update` fail with 500. `/track` answers 400 instead, because it looks the
  artifact up first and finds nothing (500 only if the artifact exists but its processor
  doesn't). Validating an artifact that isn't stored is a 500 too.
- A preview whose processor doesn't answer within 30 seconds gives 500.

## Background jobs

Re-tracking or validating many artifacts runs as a background job, so the request that
starts it returns at once (`JobsController`, `Jobs/`, Core.Infrastructure's `JobRunner`).

- **One at a time.** Jobs are stored in `backpack-jobs`; the running job holds a lock field
  with a unique index, so no second job can start from any API replica or from
  Tracker.Scheduler. Starting one answers 409 with the running job.
- **What a job does.** It counts the artifacts, then streams them from MongoDB and sends each
  on: an ingest for a re-track (roots only), a route or collect for a validation (every
  artifact). Progress (`done` of `total`, `failed`, the current processor) is saved every
  second. A job ends once everything is sent; the processors and collectors then work
  through their queues.
- **Where it runs.** On the API replica that started it, in `JobWorker`.
- **Cancelling.** `POST /api/jobs/{id}/cancel` sets a flag the runner checks every second, so
  it works from any replica.
- **Stopping.** When the API shuts down (e.g. during a rolling update), its running job ends
  as `interrupted`. A replica that dies without shutting down stops sending heartbeats; after
  two minutes the job is marked `interrupted` and the lock released.
- **States.** `waiting` (a scheduled run waiting its turn), `running`, `succeeded`, `failed`,
  `cancelled`, `interrupted`, `skipped`. Finished jobs are deleted after 90 days.

## Other behaviour

- **CORS:** any origin, header and method, also on error responses.
- **Swagger:** only with `ASPNETCORE_ENVIRONMENT=Development`, at `/swagger` and
  `/swagger/v1/swagger.json`.
- **Logging:** Serilog to the console and `<BP_LOGS>/backpack_api.log` (one file, no
  rolling), with every request logged except the health probes. Logs aren't sent over OTLP.
- **Pending requests** use the artifact ID as their `_id`, so a second pending request for
  the same ID fails with a duplicate key (500), even for another processor.
