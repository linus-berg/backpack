# Service Inventory

Every Backpack service: what it does, its queues, and what it needs. Images are published to
`ghcr.io/linus-berg/backpack/<image>` for linux/amd64. How the services fit together is in
[Architecture](ArchitectureDiagrams.md).

## Core services

| Service | Image | Does | Consumes | Needs |
| :--- | :--- | :--- | :--- | :--- |
| [Integration.API](../Integration.API/README.md) | `integration/api` | The REST API behind the GUI and scripts | — (sends work, asks for previews) | MongoDB, Redis, RabbitMQ and its management API, the OIDC provider; S3 optionally, to show its status |
| [Core.Gateway](../Core.Gateway/README.md) | `core/gateway` | Drives ingestion: processors, change detection, routing, dependencies | `gateway-ingest-unprocessed`, `gateway-ingest-processed`, `gateway-ingest-processed-raw`, `system-event` | MongoDB, Redis, RabbitMQ |
| [Collector.Router](../Collector.Router/README.md) | `collector/router` | Applies version filters and sends each file to its collector | `collector-router` | RabbitMQ |
| [Tracker.Scheduler](../Tracker.Scheduler/README.md) | `tracker/scheduler` | Re-tracks processors on cron schedules; run exactly one | `ReloadSchedules` | MongoDB, Redis, RabbitMQ |
| GUI ([backpack-gui](https://github.com/linus-berg/backpack-gui)) | `gui` | The web interface | — | The API and the OIDC provider |

## Processors

### What every processor has in common

- **Queues**: `processor-<id>` for work from the gateway and `processor-<id>-preview` for
  the GUI's previews. Each replica takes 10 messages at a time from each; replicas share
  the queues.
- **Definition**: the processor needs a definition with `_id: "<id>"` in MongoDB
  (`backpack-processors`), or the GUI doesn't offer it and the gateway can't send it work;
  see [Processor definitions](Configuration.md#processor-definitions).
- **What it does**: it receives the artifact as stored, fills in what's new (most
  processors only fetch details of versions the artifact doesn't have yet), and replies to
  the gateway with every version, its files' URLs, and the direct dependencies. It never
  reads MongoDB or the bucket.
- **Preview**: the same lookup on an artifact that isn't stored; the result, or the error
  message, goes back to the GUI, and nothing is stored. The API waits 30 seconds for it.
- **Settings**: `BP_RABBIT_MQ_HOST`, `BP_RABBIT_MQ_USER`, `BP_RABBIT_MQ_PASS`,
  `BP_OTEL_HOST`, and `BP_HEALTH_PORT` for the [health endpoint](DeploymentGuide.md#health-checks)
  (ready while RabbitMQ is reachable). Anything else is in the processor's README.
- **Failures**:

  | A processor README says | Meaning |
  | :--- | :--- |
  | Retried | 5 more tries at once, then redelivery after 5, 15 and 30 minutes |
  | Retried later | Only the redelivery after 5, 15 and 30 minutes (rate limits) |
  | Not retried | The message is discarded, and the stored artifact stays as it was |

  A discarded message can't be inspected or replayed; fix the cause and re-track the
  artifact. Most processors handle all versions of an artifact in one message, so a failure
  part-way through loses that run.

### Processors

| ID | Image | Artifact ID example | Files go to | Dependencies | Notes |
| :--- | :--- | :--- | :--- | :--- | :--- |
| [`npm`](../Processor.Npm/README.md) | `processor/npm` | `express`, `@types/node` | Collector.Http | `dependencies`, `peerDependencies` | |
| [`nuget`](../Processor.Nuget/README.md) | `processor/nuget` | `Newtonsoft.Json` | Collector.Http | every dependency group | IDs are case-sensitive in Backpack |
| [`pypi`](../Processor.Pypi/README.md) | `processor/pypi` | `requests` | Collector.Http | `requires_dist` | Skips yanked files and macOS wheels; no telemetry |
| [`galaxy`](../Processor.Galaxy/README.md) | `processor/galaxy` | `community.general` | Collector.Http | `metadata.dependencies` | Ansible collections, not roles |
| [`terraform`](../Processor.Terraform/README.md) | `processor/terraform` | `hashicorp/aws` | Collector.Http | — | Providers only, linux/amd64 |
| [`helm`](../Processor.Helm/README.md) | `processor/helm` | `bitnami/nginx` (Artifact Hub) | Collector.Http (charts), Collector.Container (images) | chart dependencies | Optional Artifact Hub API key |
| [`container`](../Processor.Container/README.md) | `processor/container` | `nginx`, `ghcr.io/owner/image` | Collector.Container | — | Every tag |
| [`rancher`](../Processor.Rancher/README.md) | `processor/rancher` | `rancher/rancher` | Collector.Container | — | The images in a release's image list; config `file` |
| [`github-releases`](../Processor.Github.Releases/README.md) | `processor/github-releases` | `cli/cli` | Collector.Http | — | Config `files` (regexes) and `include_source`; optional `GITHUB_API_KEY` |
| [`huggingface`](../Processor.HuggingFace/README.md) | `processor/huggingface` | `openai-community/gpt2` | Collector.Huggingface | — | Latest commit only |
| [`jetbrains-ide`](../Processor.Jetbrains.IDE/README.md) | `processor/jetbrains-ide` | `IIU` | Collector.Http | — | Linux downloads only |
| [`jetbrains-plugins`](../Processor.Jetbrains.Plugins/README.md) | `processor/jetbrains-plugins` | `7724` | Collector.Http | — | Config `channels` |
| [`php`](../Processor.Php/README.md) | — | `monolog/monolog` | Collector.Http | — | Not built or shipped; known bugs |

### Direct-collect processors

A definition with `direct_collect: true` has no service: the artifact ID is itself a URL,
which the API sends straight to the collector for its scheme, with the processor ID as the
module. The Compose seed data defines two:

| ID | Artifact ID example | Collected by |
| :--- | :--- | :--- |
| `git` | `git://github.com/owner/repo` | Collector.Git |
| `direct` | `https://example.com/tool.tar.gz`, `docker-archive://docker.io/library/alpine:3.18` | Collector.Http (stored as `direct/<host><path>`), Collector.DockerArchive |

Re-tracking a direct-collect artifact sends it to its collector again, which skips what is
already stored (Collector.Git fetches every time). **Force collect** in the GUI downloads it
again and replaces what's stored, e.g. to refresh a moving tag (see
[Moving tags](../Collector.DockerArchive/README.md#moving-tags-and-force)); for a Git
repository it uploads a full bundle.

## Collectors

### What every collector has in common

- **Chosen by URL scheme**: a file at `https://...` goes to `collector-https`, one at
  `git://...` to `collector-git`. Requests for a scheme no collector consumes wait in its
  queue until one starts.
- **Module**: each request names a module, the file's folder or else the processor ID. It's
  the first part of the object key (`npm/registry.npmjs.org/...`).
- **S3**: the collectors that write to the bucket need the `BP_S3_*` settings and temp space
  for the largest file they download; see [Collector.Kernel](../Collector.Kernel/README.md).
  [Storage](../STORAGE.md) describes the keys and delta links.
- **Settings**: the shared RabbitMQ and telemetry variables, and `BP_HEALTH_PORT` for the
  health endpoint (ready while RabbitMQ, and S3 where it's used, are reachable).
- **Failures**: the same rules as processors, plus storage failures. While S3 fails, a
  storage call waits for it for up to 10 minutes, holding up that request; after that, the
  message is redelivered every 15 minutes for a day. A message that still fails is
  discarded.
- **Long downloads**: RabbitMQ redelivers a message that isn't finished within its
  `consumer_timeout` (30 minutes by default), so a collector would start such a download
  again. Raise it if you collect files, images or repositories that take longer.

### Collectors

| Service | Image | Queues (at a time) | Handles | Stores | Needs |
| :--- | :--- | :--- | :--- | :--- | :--- |
| [Collector.Http](../Collector.Http/README.md) | `collector/http` | `collector-http`, `collector-https` (10 each) | Single files | S3 | — |
| [Collector.Huggingface](../Collector.Huggingface/README.md) | `collector/huggingface` | `collector-hf` (10) | Model files, re-downloaded when their ETag changes | S3 | `BP_HF_TOKEN` for gated and private models |
| [Collector.Git](../Collector.Git/README.md) | `collector/git` | `collector-git` (10) | Repositories, as bundles | S3 | `git`; a persistent volume for its mirrors |
| [Collector.DockerArchive](../Collector.DockerArchive/README.md) | `collector/docker-archive` | `collector-docker-archive` (1) | Images with every platform, as OCI archives | S3 | Disk for the largest image (skopeo is in the image) |
| [Collector.Container](../Collector.Container/README.md) | `collector/container` | `collector-docker`, `collector-oci` (5 each) | Images, one platform | A registry | `skopeo`, `BP_COLLECTOR_CONTAINER_REGISTRY` |
| [Collector.Wget](../Collector.Wget/README.md) | `collector/wget` | `collector-wget` (10) | Websites | S3 | Doesn't mirror anything through normal routing; see its README |
| [Collector.Rsync](../Collector.Rsync/README.md) | — | `collector-rsync` (10) | `rsync://` | — | Not built or shipped |

## Libraries and tools

| Project | What it is |
| :--- | :--- |
| [Core.Kernel](../Core.Kernel/README.md) | Messages, models, configuration, queue names, retry policy, health endpoint, telemetry: used by every service |
| [Core.Services](../Core.Services/README.md), [Core.Infrastructure](../Core.Infrastructure/README.md) | The core services' interfaces and their MongoDB, Redis and RabbitMQ implementations, background jobs |
| [Collector.Kernel](../Collector.Kernel/README.md) | S3 storage, object keys and delta links for collectors |
| [Library.Skopeo](../Library.Skopeo/README.md), [Library.Github](../Library.Github/README.md) | Wrappers for `skopeo` and GitHub's release API |
| [Backpack.GitUnpack](../Backpack.GitUnpack/README.md) | Image `git-unpack`: applies Git bundles to mirrors on the other side of the air gap |
| [Backpack.Tester](../Backpack.Tester/README.md) | A console program for trying processors and collectors by hand |
| [Templates/ProcessorTemplate](../Templates/ProcessorTemplate/README.md) | The `dotnet new` template for new processors |
