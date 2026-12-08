# Collector.Container

Copies container images from their source registry into a registry you run, with
`skopeo copy`. It doesn't use S3; for image archives in S3, see
[Collector.DockerArchive](../Collector.DockerArchive/README.md). Its images come from
Processor.Container (one per tag), Processor.Rancher and the images Processor.Helm finds.

| | |
| :--- | :--- |
| Queues | `collector-docker` and `collector-oci`, 5 requests at a time each |
| Locations | `docker://docker.io/library/nginx:1.27` |
| Stores | Your registry, at `<BP_COLLECTOR_CONTAINER_REGISTRY>/<host><path>` |
| Copies | When the target registry doesn't have the image yet |
| Delta links | None |
| Image | `ghcr.io/linus-berg/backpack/collector/container` |

## How a request is handled

1. The destination is `docker://<BP_COLLECTOR_CONTAINER_REGISTRY>/<host><path>` of the
   location (host lower-cased, port dropped).
2. `skopeo inspect --tls-verify=false <destination>`: if it finds a manifest, the image is
   already there and the request ends.
3. Otherwise `skopeo copy --dest-tls-verify=false <location> <destination>`.

```text
BP_COLLECTOR_CONTAINER_REGISTRY=registry.internal:5000
docker://docker.io/library/nginx:1.27
→ docker://registry.internal:5000/docker.io/library/nginx:1.27
```

The request's `module` and `force` are ignored.

## Settings

| Variable | Default | Meaning |
| :--- | :--- | :--- |
| `BP_COLLECTOR_CONTAINER_REGISTRY` | — | **Required.** `host[:port]` of the target registry. Read on every request: if it's unset the service starts, but every request fails. |

The shared RabbitMQ and telemetry variables apply; no S3 variables are read.

- `skopeo` must be on `PATH`; the image installs Debian's package.
- No registry credentials are passed. skopeo's own lookup applies (`REGISTRY_AUTH_FILE`,
  `~/.docker/config.json`), so mount an auth file if a registry needs a login.
- TLS isn't verified for the target registry, which also allows a plain-HTTP registry. The
  source registry's TLS is verified.

## Failures

| Situation | Result |
| :--- | :--- |
| `skopeo inspect` of the destination fails for any reason | Counted as "not there yet"; the error is logged and a copy is attempted |
| `skopeo copy` fails | skopeo's output is logged; not retried |

skopeo runs without a time limit.

## Limitations

- Existence is checked per tag, so a tag that moves upstream (`latest`) is never copied
  again, and `force` has no effect.
- `skopeo copy` runs without `--all`: of a multi-platform image only the collector's own
  platform is copied (the published image is `linux/amd64`).
- An `oci://` location is passed to skopeo unchanged, and skopeo reads `oci:` as a local
  OCI layout directory, not a registry. Registry images must use `docker://`.
- The source port is dropped from the destination, so `myreg:5000/app` and `myreg/app`
  end up in the same place.
