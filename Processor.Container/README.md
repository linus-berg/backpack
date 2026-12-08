# Processor.Container

Mirrors a container image repository: every tag becomes a version, and Collector.Container
copies each tagged image into your registry. Nothing is stored in S3.

| | |
| :--- | :--- |
| Processor ID | `container` |
| Artifact ID | An image repository without tag or digest, as skopeo takes it after `docker://`: `nginx`, `library/nginx`, `docker.io/library/nginx`, `ghcr.io/<owner>/<image>` |
| Settings | None; `skopeo` must be on `PATH` (the image installs it) |
| Files | `<id>:<tag>`, one per tag, copied by Collector.Container (`docker://`) |
| Dependencies | None |
| Image | `ghcr.io/linus-berg/backpack/processor/container` |

Queues, previews, shared settings and retries work the same for every processor; see
[What every processor has in common](../docs/ServiceInventory.md#what-every-processor-has-in-common).

## How it works

`skopeo list-tags docker://<id>` lists the tags. Every tag the artifact doesn't have yet
becomes a version, moving tags such as `latest` included. Its one file is
`docker://<repository>:<tag>`, where `<repository>` is the normalised name skopeo prints
(`nginx` becomes `docker.io/library/nginx`).

Collector.Container then copies `docker://docker.io/library/nginx:1.27` to
`<BP_COLLECTOR_CONTAINER_REGISTRY>/docker.io/library/nginx:1.27`, unless the target
registry already has it.

The processor passes no registry credentials; skopeo's own credential lookup applies.

## Failures

A failing `skopeo list-tags` (unknown repository, missing authentication, rate limit,
network) is logged and treated as "no tags": the artifact is returned unchanged, nothing
is retried, and nothing is reported as failed. A preview of an unknown image therefore
shows an artifact with no versions rather than an error.

## Limitations

- Every tag is mirrored unless the artifact's filter excludes it. For repositories with
  many tags, use a regular expression such as `^1\.27\.`.
- A `SEMVER_RANGE` filter fails on any tag that isn't semver (`latest`, `alpine`), and
  then nothing of the artifact is routed. Use a regular expression.
- Collector.Container copies one platform of a multi-platform image, and skips images the
  target registry already has, so a moving tag is copied once and never updated. To keep
  every platform with the upstream digests, collect the image as a direct-collect
  `docker-archive://` artifact instead (see
  [Collector.DockerArchive](../Collector.DockerArchive/README.md)).
