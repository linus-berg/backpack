# Tracker.Scheduler

Re-tracks processors on cron schedules, so new releases are picked up without anyone
asking. Schedules are stored in MongoDB and run with
[Quartz.NET](https://www.quartz-scheduler.net/) 3.22 (in-memory store). Each schedule
belongs to one processor; when it fires, that processor's root artifacts are re-tracked.

| | |
| :--- | :--- |
| Consumes | `ReloadSchedules` (`ReloadSchedulesRequest`) |
| Sends | `gateway-ingest-unprocessed`, `collector-<scheme>` (direct collect), `system-event` |
| Stores | MongoDB: `backpack-schedules`, `backpack-jobs` |
| Image | `ghcr.io/linus-berg/backpack/tracker/scheduler` |

**Run exactly one.** It has no locking of its own, so every replica would fire every
schedule. The Helm chart doesn't deploy it; run it yourself if you want schedules in a
Kubernetes deployment.

## Startup

1. If `backpack-schedules` is empty and `SCHEDULE_FILE` names an existing file, each entry
   of the file is inserted as a schedule. Once the collection has a schedule, the file is
   ignored.
2. The Quartz triggers are built from the schedules (see below).
3. The Quartz scheduler and the MassTransit bus start.

## Reloading schedules

Reloading removes every trigger in the Quartz group `backpack`, reads all schedules, and
creates one cron trigger per schedule, keyed `backpack.tracking-<processor>`. A schedule
that can't be scheduled (an invalid expression, or a second schedule for the same
processor) is logged as `Failed to schedule <processor>` and skipped.

It happens at startup and whenever a `ReloadSchedulesRequest` arrives, which Integration.API
publishes after adding, changing or deleting a schedule.

## When a schedule fires

The firing runs as a background re-track job, the same kind the GUI starts, so it shows up
on the Jobs page with `started_by: Scheduler` (see
[Background jobs](../Core.Infrastructure/README.md#background-jobs-mongojobservice-jobrunner)).

- Only one job runs at a time. If another is running (a validation started in the GUI, or a
  run of another schedule), the firing is added as `waiting` and checks every 15 seconds
  whether it can start. After three hours it ends as `skipped`; if the scheduler stops
  meanwhile, as `interrupted`. Either way the next firing runs normally.
- Each firing adds its own waiting run, even while an earlier run of the same schedule is
  still waiting or running. Leave schedules enough time between firings.
- For each root artifact: an `ArtifactIngestRequest` to the gateway, or an
  `ArtifactCollectRequest` for the artifact ID (without `force`) for a `direct_collect`
  processor. Non-root artifacts aren't tracked directly; the gateway visits them when an
  artifact that depends on them changes.
- When the job succeeds, `last_run` of the processor's schedule is set to the current time.
  A schedule for a processor that doesn't exist ends as a `failed` job; any other error is
  logged as critical and the run ends.

## Cron format

Quartz cron expressions: `seconds minutes hours day-of-month month day-of-week [year]`, with
exactly one of the two day fields `?`. Triggers use the time zone of the scheduler's host or
container (`TZ`).

| Expression | Meaning |
| :--- | :--- |
| `0 * * * * ?` | Every minute, at second 0 |
| `0 0 3 * * ?` | Daily at 03:00 |
| `0 0 2 ? * SUN` | Sundays at 02:00 |

Integration.API checks expressions with another library, Cronos, and shows `next_run` in
UTC. The two differ:

- Cronos accepts `*` in both day fields (`0 0 * * * *`); Quartz rejects it, so such a
  schedule is saved and shows a `next_run` but never runs. Check the scheduler's log for
  `Failed to schedule`.
- Numeric days of the week mean different days (Quartz: 1 to 7 from Sunday; Cronos: 0 to 6
  from Sunday). Use names: `MON`, `SUN`.
- The API rejects Quartz's optional seventh field (the year).

## SCHEDULE_FILE

A JSON array of objects with `schedule` (the cron expression) and `processor`, like
`schedule.json` in this directory:

```json
[
  { "schedule": "0 0 3 * * ?", "processor": "npm" },
  { "schedule": "0 0 4 * * ?", "processor": "nuget" }
]
```

`schedule.json` isn't part of the published image; in a container, mount your file and point
`SCHEDULE_FILE` at it. (The sample in this directory fires every minute, which is for
development only.)

## Settings

| Variable | Default | Meaning |
| :--- | :--- | :--- |
| `SCHEDULE_FILE` | — | Initial schedules, imported only into an empty collection. The launch profile sets `schedule.json`. |
| `BP_MONGO_STR` | — | **Required** at startup |
| `BP_RABBIT_MQ_HOST`, `BP_RABBIT_MQ_USER`, `BP_RABBIT_MQ_PASS` | `localhost`, `guest`, `guest` | RabbitMQ, vhost `/` |
| `BP_REDIS_HOST`, `BP_REDIS_USER`, `BP_REDIS_PASS` | `localhost`, `default`, `myverylongpassword` | Connected at startup, which fails if Redis is unreachable; tracking writes no Redis keys |
| `BP_OTEL_HOST` | `http://localhost:4318` | OTLP export (gRPC) of traces and metrics; logs go to the console only |
| `BP_HEALTH_PORT` | `8080` | `/healthz/live` and `/healthz/ready` (RabbitMQ, MongoDB, Redis); empty turns them off |

## Things to know

- Only one schedule per processor takes effect, because the trigger key is the processor.
- Triggers live in memory and are rebuilt from MongoDB on every start; firings missed while
  the service was down aren't run.
- `POST /api/scheduler/trigger/{processor}` starts the same job from the API, without this
  service, and doesn't update `last_run`.
