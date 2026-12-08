# Backpack example stack

`docker-compose.yml` runs a small but complete Backpack on one machine: the infrastructure
it needs, and enough Backpack services to mirror npm packages into S3.

> [!WARNING]
> For evaluation only. The passwords are well known, the services run with defaults, and
> nothing is backed up. See the [Deployment Guide](../docs/DeploymentGuide.md) for real
> deployments.

## What it runs

| Service | Image | Address on the host |
| :--- | :--- | :--- |
| `gui` | `ghcr.io/linus-berg/backpack/gui` | <http://localhost:3000> |
| `api` | `ghcr.io/linus-berg/backpack/integration/api` | <http://localhost:8004> |
| `gateway`, `scheduler`, `collector-router` | `ghcr.io/linus-berg/backpack/...` | — |
| `processor-npm`, `collector-http` | `ghcr.io/linus-berg/backpack/...` | — |
| `keycloak` (OIDC) | Keycloak 24 | <http://keycloak:8090> (needs the hosts entry below) |
| `rabbitmq` | `masstransit/rabbitmq` | management UI <http://localhost:15672> |
| `s3` | SeaweedFS | S3 API `localhost:9000`, admin UI <http://localhost:9001> |
| `mongo`, `mongo-express` | MongoDB 7 | Mongo Express <http://localhost:8081> |
| `redis` | Redis 7 | — |

Telemetry is off (`BP_OTEL_HOST` is empty in `vars.env`).

## Credentials

| What | Default | Change with |
| :--- | :--- | :--- |
| GUI sign-in | `admin` / `backpack_pass` (from the realm file) | the Keycloak admin console |
| Keycloak admin console | `admin` / `backpack_pass` | `KC_USER`, `KC_PASS` |
| MongoDB | `backpack` / `backpack_pass` | `MONGO_USER`, `MONGO_PASS` |
| RabbitMQ | `backpack` / `backpack_pass` | `RABBIT_USER`, `RABBIT_PASS` |
| Redis | `default` / `backpack_pass` | `REDIS_PASS` |
| S3 | `backpack` / `backpack_pass` | `S3_ACCESS_KEY`, `S3_SECRET_KEY` |

Set the variables when you start Compose, and change the same values in `vars.env`, which
configures the Backpack services. MongoDB's credentials and `mongo-init.js` only take effect
on an empty volume.

## Start it

1. Make `keycloak` resolve to your machine by adding this line to `/etc/hosts` (Windows:
   `C:\Windows\System32\drivers\etc\hosts`):

   ```text
   127.0.0.1 keycloak
   ```

   The browser and the API both reach Keycloak at the URL in `BP_OIDC_AUTHORITY`, because
   the tokens' issuer has to match it, and inside Compose that host is `keycloak`.
2. Start the stack:

   ```bash
   docker compose up -d
   ```

   The API, gateway and scheduler exit until Redis is up; Compose restarts them.
3. Open <http://localhost:3000> and sign in as `admin` / `backpack_pass`.
4. Add an npm package, e.g. `left-pad`. Its tarballs appear in the `backpack` bucket under
   `npm/registry.npmjs.org/...`.

## Add more ecosystems

For each ecosystem:

1. Add its processor service, e.g. `ghcr.io/linus-berg/backpack/processor/pypi`, with
   `env_file: vars.env`.
2. Add the collectors its files need. Collectors are chosen by URL scheme: `http`/`https`
   (`collector/http`), `git` (`collector/git`), `docker`/`oci` (`collector/container`, which
   also needs a registry in `BP_COLLECTOR_CONTAINER_REGISTRY`), and so on; see the
   [Service Inventory](../docs/ServiceInventory.md).
3. Define the processor, with an `_id` matching its ID, on the GUI's Processors page, or in
   `mongo-init.js` before the first start (it defines only `npm`, with a `git` example
   commented out).

## Files

- `docker-compose.yml`: the stack.
- `vars.env`: the environment of every Backpack service ([reference](../docs/Configuration.md)).
- `mongo-init.js`: defines the processors on first start.
- `backpack-realm.json`: the Keycloak realm `backpack`, with the public client `backpack`,
  its client role `Administrator`, and the user `admin`.
