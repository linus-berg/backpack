# Collector.Router

Turns an artifact's versions into collect requests: for every version that passes the
artifact's filter, it sends one request per file to the collector for the file's URL
scheme.

| | |
| :--- | :--- |
| Queue | `collector-router` (`ArtifactRouteRequest`), 10 at a time |
| Sends to | `collector-<scheme of the file's URL>`, e.g. `collector-https` |
| Settings | Only the shared RabbitMQ and telemetry variables |
| Image | `ghcr.io/linus-berg/backpack/collector/router` |

Core.Gateway sends a route request when a processor reports an artifact that is new or
changed. A validation sends one for the stored artifact (for processors without
`direct_collect`).

## How a request is handled

1. The version filter is built from the artifact's `filter` and `filter_type`:
   - an empty `filter` lets every version through;
   - `REGEX` (the default): a .NET regular expression, not anchored, so `1\.2` also matches
     `11.2.0`. Use `^...$`.
   - `SEMVER_RANGE`: an npm-style range such as `>=4.0.0 <5.0.0` (the `semver` 3.0.0
     package). Versions are read leniently, so `v1.2` is `1.2.0`. As in npm, pre-releases
     are left out unless the range itself names a pre-release of that version:
     `>=1.0.0 <3.0.0` skips `2.0.0-rc.1`, while `>=2.0.0-rc.0 <3.0.0` includes it.
2. For each file of each passing version, it sends
   `{ location: file.uri, module: file.folder or the processor ID, force: false, storage_path: file.storage_path }`
   to `queue:collector-<scheme of file.uri>`.

```text
processor npm, file https://registry.npmjs.org/lodash/-/lodash-4.17.21.tgz
  → collector-https, module npm
processor container, file docker://docker.io/library/nginx:1.27
  → collector-docker, module container
```

## Failures

Requests go through MassTransit's in-memory outbox and are sent only if the whole message
is handled without an exception. If anything throws, nothing is sent for the artifact and
the route message is discarded. Typical causes:

- an invalid regular expression or semver range;
- under `SEMVER_RANGE`, a version that isn't semver even leniently (`latest`, a commit
  hash);
- a file URI without `scheme://`.

## Limitations

- `force` is always false, so routed files never replace what's already stored.
- Every passing version is sent again on each route, and the collectors decide what to
  skip: Collector.Http and Collector.DockerArchive by key, Collector.Huggingface by ETag,
  Collector.Container by tag. Collector.Git and Collector.Wget download again.
- The router doesn't know which collectors are running: requests for a scheme without a
  collector wait in `collector-<scheme>` until one starts.
