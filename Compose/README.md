# Development infrastructure

`docker-compose.yml` here starts the infrastructure Backpack needs for development, and
none of the Backpack services: run those from your IDE or with `dotnet run` (see
[Development Setup](../docs/DevelopmentSetup.md)). For a stack that includes Backpack
itself, see [`example/`](../example/README.md).

```console
docker compose up -d
```

## What it runs

| Service | Address | Credentials |
| :--- | :--- | :--- |
| RabbitMQ (`masstransit/rabbitmq`) | `localhost:5672`, management UI <http://localhost:15672> | `guest` / `guest` |
| MongoDB 7.0 | `localhost:27017` | `root` / `example` |
| Mongo Express | <http://localhost:8081> | |
| Redis Stack | `localhost:6379`, RedisInsight <http://localhost:8001> | `default` / `myverylongpassword` |
| S3, SeaweedFS | `localhost:9000`, admin UI <http://localhost:9001> | `backpack-local` / `backpack-local` |
| Container registry | `localhost:6000` | none; it stores images in the `docker-registry` bucket |
| Keycloak 20 | <http://localhost:8090> | admin console `admin` / `admin`; realm user `admin` / `admin` |
| Prometheus | <http://localhost:9090> | |
| OpenTelemetry Collector | not published | |

These match the services' defaults and launch profiles, so nothing needs configuring.

## On first start

Data is kept under `./volumes/`. When a volume is empty:

- SeaweedFS creates the buckets `backpack` and `docker-registry` (add more to the
  `-bucket=` argument of `bp-s3`). The region isn't checked, so any `BP_S3_REGION` works.
- MongoDB runs `mongo-init.js`, which creates the `backpack` database and defines the
  processors `npm`, `nuget`, `pypi`, `container`, `rancher`, `helm`, `galaxy`,
  `jetbrains-plugins`, `jetbrains-ide`, the direct-collect `git` and `direct`, and `maven`,
  which has no processor service yet. `terraform`, `huggingface` and `github-releases`
  aren't defined; add them on the GUI's Processors page.
- Keycloak imports `backpack-realm.json`: the realm `backpack` with the public client
  `backpack` (redirect URIs and web origins `*`), its client role `Administrator`, and the
  user `admin` (password `admin`), who has it.

`mongo-init.js` and the Mongo credentials only take effect on an empty volume; delete
`./volumes/mongo_data` to start over.

`vars.env` is a sample environment for running Backpack services by hand; nothing reads it
automatically.

## Telemetry

The OpenTelemetry Collector's ports aren't published, and its configuration exports traces
to a Tempo service that isn't part of this file, so telemetry from services started with
`dotnet run` goes nowhere. Set `BP_OTEL_HOST` to an empty string to turn it off, or publish
the collector's gRPC port (4317) and point `BP_OTEL_HOST` there.

## Rootless Podman (Fedora)

The stack also runs with rootless Podman and Fedora's `docker-compose`:

```console
sudo dnf install podman podman-docker docker-compose
systemctl --user enable --now podman.socket
export DOCKER_HOST=unix:///run/user/$UID/podman/podman.sock
docker-compose up -d
```

Install only Fedora's packages: Docker RPMs from other repositories can conflict. Set
`DOCKER_HOST` in every terminal you run `docker-compose` from (or in `~/.bashrc`), and don't
use `sudo`.
