# Processor.Helm

Mirrors Helm charts listed on [Artifact Hub](https://artifacthub.io): the chart archive of
every version, the container images Artifact Hub lists for it, and the chart's
dependencies.

| | |
| :--- | :--- |
| Processor ID | `helm` |
| Artifact ID | `<Artifact Hub repository>/<chart>`, as in `https://artifacthub.io/packages/helm/<repository>/<chart>`: `bitnami/nginx` |
| Settings | Optional `ARTIFACTHUB_API_KEY_ID` and `ARTIFACTHUB_API_KEY_SECRET` |
| Files | `chart` per version (Collector.Http), plus one file per listed image (Collector.Container) |
| Dependencies | Chart dependencies that Artifact Hub maps to a repository it knows |
| Image | `ghcr.io/linus-berg/backpack/processor/helm` |

Queues, previews, shared settings and retries work the same for every processor; see
[What every processor has in common](../docs/ServiceInventory.md#what-every-processor-has-in-common).

## How it works

1. `GET https://artifacthub.io/api/v1/packages/helm/<id>` lists the chart's versions.
2. For each version the artifact doesn't have yet, `GET .../packages/helm/<id>/<version>`
   reads its details. A chart with 300 versions takes 301 requests on its first run;
   later runs fetch only new versions.

- **`chart` file**: the version's `content_url`, in the module `helm`:

  ```text
  https://charts.bitnami.com/bitnami/nginx-15.0.0.tgz
  → helm/charts.bitnami.com/bitnami/nginx-15.0.0.tgz
  ```
- **Image files**: one per entry in the version's `containers_images`, which Artifact Hub
  takes from the chart's `artifacthub.io/images` annotation (charts without it list no
  images). The URI is `docker://<image>` when the reference contains a host (`\w+\.\w+/`,
  e.g. `ghcr.io/`), otherwise `docker://docker.io/<image>`. Collector.Container copies
  them into your registry.
- **Dependencies**: each entry of `data.dependencies` becomes `<artifacthub_repository_name>/<name>`.
  Entries with no repository, a `file://` repository or no Artifact Hub repository name
  are skipped; a repository that isn't an absolute URL (e.g. `@bitnami`) is logged and
  skipped.

If both API key variables are set, they are sent as `X-API-KEY-ID` and
`X-API-KEY-SECRET` on every request. A preview fetches the details of every version, so
previewing a chart with many versions is slow.

## Failures

| Problem | Result |
| :--- | :--- |
| HTTP errors (404 for an unknown chart, 429), network errors, timeouts | Not retried |
| An empty answer for the chart | Not retried |
| A version whose details come back empty | That version is skipped |

All versions are handled in one message, so a failure part-way through loses the run.

## Limitations

- Only charts and versions that Artifact Hub has indexed can be added.
- Only the images a chart declares in its annotation are collected.
- An image whose registry has no dot, such as `localhost:5000/img`, gets `docker.io/` in
  front.
- The scheme of `content_url` picks the collector and isn't checked.
