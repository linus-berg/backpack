# Development Setup

A local Backpack for development: the infrastructure in containers, the .NET services from
your IDE or the command line, and the GUI from its own repository.

## Prerequisites

- The .NET 8 SDK (`global.json` asks for 8.0.0 and rolls forward to newer SDKs).
- Docker with Compose, or rootless Podman with `docker-compose` (see
  [Compose](../Compose/README.md#rootless-podman-fedora)).
- For the GUI ([backpack-gui](https://github.com/linus-berg/backpack-gui)): Node 20.19+ and
  Yarn 1.
- Only for the services that need them, when you run them outside a container: `git` 2.31+
  (Collector.Git) and `skopeo` (Collector.Container, Collector.DockerArchive,
  Processor.Container) on your `PATH`.

## 1. Start the infrastructure

```bash
cd Compose
docker compose up -d
```

| Service | Address | Credentials |
| :--- | :--- | :--- |
| RabbitMQ | `localhost:5672`, management UI <http://localhost:15672> | `guest` / `guest` |
| MongoDB | `localhost:27017` | `root` / `example` |
| Mongo Express | <http://localhost:8081> | |
| Redis Stack | `localhost:6379`, RedisInsight <http://localhost:8001> | `default` / `myverylongpassword` |
| S3 (SeaweedFS) | `localhost:9000`, admin UI <http://localhost:9001> | `backpack-local` / `backpack-local` |
| Container registry | `localhost:6000` | none |
| Keycloak | <http://localhost:8090> | admin console `admin` / `admin` |

On first start, SeaweedFS creates the buckets, MongoDB defines the processors from
`mongo-init.js`, and Keycloak imports the realm `backpack` with the user `admin` (password
`admin`), who is an administrator. [Compose](../Compose/README.md) has the details.

## 2. Run the backend services

Most services have a launch profile (`<Project>/Properties/launchSettings.json`) that points
them at this stack, and `dotnet run`, Rider and Visual Studio all use it. Processor.Galaxy and
Processor.HuggingFace have none, but their defaults (`localhost`, `guest`) reach the same
stack.

```bash
dotnet run --project Integration.API     # http://localhost:8004, Swagger at /swagger
dotnet run --project Core.Gateway
dotnet run --project Collector.Router
dotnet run --project Processor.Npm       # the processors you need
dotnet run --project Collector.Http      # and the collectors their files go to
dotnet run --project Tracker.Scheduler   # only for scheduled re-tracks
```

The first five are the smallest set that takes an npm package from "added" to "in the
bucket". What a profile doesn't set falls back to the defaults in
[Configuration](Configuration.md).

- **Health ports.** Every service except the API serves its health endpoint on port 8080
  by default. On one machine only the first gets it; the others log
  `Health endpoint not started on port 8080` and run without it. Give each its own
  `BP_HEALTH_PORT` if you need them.
- **Telemetry.** The services try to export telemetry to a collector that isn't reachable
  (see [Compose](../Compose/README.md#telemetry)), which fails silently. Set `BP_OTEL_HOST`
  to an empty string to turn it off.

## 3. Run the GUI

```bash
cd ../backpack-gui
yarn install
yarn start        # http://localhost:3000
```

The GUI calls the API at `<same host>:8004/api` and signs in with the OIDC settings it gets
from `GET /api/auth/oidc`. Open it on `localhost` so both resolve.

## 4. Try it

1. Sign in as `admin` / `admin`.
2. On the Processors page, check that `npm` is defined. Its ID has to match the queue the
   processor reads (`processor-npm`).
3. Add an artifact, e.g. `left-pad` for `npm`.
4. Watch the Status page: messages pass through `processor-npm`,
   `gateway-ingest-processed`, `collector-router` and `collector-https`.
5. The files appear in the `backpack` bucket under `npm/registry.npmjs.org/...` (SeaweedFS's
   admin UI at <http://localhost:9001>).

If something stops along the way, see [Troubleshooting](Troubleshooting.md). To add an
ecosystem, see [Processor Development](ProcessorDevelopment.md).
