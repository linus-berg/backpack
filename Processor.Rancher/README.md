# Processor.Rancher

Mirrors the container images listed in a GitHub release asset, such as Rancher's
`rancher-images.txt`. Each release becomes a version, and every image in its list is copied
into your registry by Collector.Container. Nothing is stored in S3.

| | |
| :--- | :--- |
| Processor ID | `rancher` |
| Artifact ID | The GitHub repository, `<owner>/<repo>`: `rancher/rancher` |
| Settings | `file` (required, per artifact); optional `GITHUB_API_KEY` |
| Files | One per image in the list, copied by Collector.Container (`docker://`) |
| Dependencies | None |
| Image | `ghcr.io/linus-berg/backpack/processor/rancher` |

Queues, previews, shared settings and retries work the same for every processor; see
[What every processor has in common](../docs/ServiceInventory.md#what-every-processor-has-in-common).

## Settings

| `artifact.config` key | Meaning |
| :--- | :--- |
| `file` | The exact, case-sensitive name of the release asset that lists the images, e.g. `rancher-images.txt` |

The Compose seed data defines it like this:

```json
{
  "_id": "rancher",
  "config": {
    "file": { "key": "file", "type": "string", "name": "File name in github release", "placeholder": "" }
  },
  "direct_collect": false,
  "description": ""
}
```

`GITHUB_API_KEY` is only used to list releases (see [Library.Github](../Library.Github/README.md));
the image list itself is downloaded anonymously.

## How it works

Library.Github lists the releases, newest first, without drafts and prereleases, up to
about 100. For each release whose tag the artifact doesn't have and that has an asset
named `file`, the processor downloads that asset.

- **Versions**: the release's `tag_name`. A release without the asset isn't recorded, so
  it's checked again on every run.
- **Files**: one per non-empty line, named after the line. The URI is `docker://<line>`
  when the line contains `docker.io`, otherwise `docker://docker.io/<line>`. For example,
  `rancher/rancher:v2.9.0` is copied to
  `<BP_COLLECTOR_CONTAINER_REGISTRY>/docker.io/rancher/rancher:v2.9.0`.

## Failures

All releases are handled in one message, so one failure loses the run. Nothing here is
retried:

| Problem | Result |
| :--- | :--- |
| GitHub API errors | Not retried |
| The image list can't be downloaded | Not retried |
| An empty answer for the list | Not retried |
| No `file` key | Not retried |

## Limitations

- **Preview doesn't work.** It ignores the request's config, so every preview fails with
  "The given key 'file' was not present in the dictionary." (once GitHub has answered).
- An image from another registry gets the wrong prefix unless its line contains
  `docker.io`: `quay.io/org/img:1` becomes `docker://docker.io/quay.io/org/img:1`.
- Lines are split on `\n` only and not trimmed.
- Collector.Container skips images the registry already has.
