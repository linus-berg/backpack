# Processor.Galaxy

Resolves Ansible collections from [Galaxy](https://galaxy.ansible.com). Each version of a
collection becomes a version that holds the collection's tarball, and the collections it
depends on become further `galaxy` artifacts. Image:
`ghcr.io/linus-berg/backpack/processor/galaxy`.

## Queues

| Queue | Handles | Concurrency |
| :--- | :--- | :--- |
| `processor-galaxy` | `ArtifactProcessRequest`, replies `ArtifactProcessedRequest` to `gateway-ingest-processed` | 10 |
| `processor-galaxy-preview` | `ArtifactPreviewRequest`, responds with `ArtifactPreviewResponse` | 10 |

The processor document in `backpack-processors` must have `_id: "galaxy"`:

```json
{ "_id": "galaxy", "config": {}, "direct_collect": false, "description": "" }
```

## Artifact ID

The collection's full name, `<namespace>.<name>`, as `ansible-galaxy collection install`
takes it: `community.general`, `ansible.posix`. Galaxy names are lower case letters, digits
and `_`. Anything else (`Community.General`, `community`, `community/general`) is
refused before any request, with a message saying what's expected.

## Configuration

None. The processor reads no `artifact.config` keys.

## What it reports

All requests go to `<api>/v3/plugin/ansible/content/published/collections/index/`, where
`<api>` is `https://galaxy.ansible.com/api/` unless `BP_GALAXY_API_URL` says otherwise.

1. `GET <namespace>/<name>/` checks that the collection exists. This is needed
   because the version list of a collection that doesn't exist is an empty list with
   status 200, not a 404.
2. `GET <namespace>/<name>/versions/?limit=100&offset=0`, then each `links.next` until
   there is none. Galaxy returns at most 100 versions per page, newest published first;
   every page is read on every run.
3. For each version the artifact doesn't have yet, `GET <namespace>/<name>/versions/<version>/`.

`community.general` (251 versions) takes 255 requests on its first run and 4 on later
runs without new versions.

- **Versions**: the version strings of the list, e.g. `14.1.0`.
- **`collection` file**: the version's `download_url`, with an empty folder, so the
  module is `galaxy`. It is stable and redirects to a signed URL that expires; the
  collector follows the redirect, and the key comes from the stable URL:
  `https://galaxy.ansible.com/api/v3/plugin/ansible/content/published/collections/artifacts/community-general-14.1.0.tar.gz`
  is stored as
  `galaxy/galaxy.ansible.com/api/v3/plugin/ansible/content/published/collections/artifacts/community-general-14.1.0.tar.gz`.
  Every collection's tarballs end up in that one `artifacts/` folder.
- **Dependencies**: the keys of each new version's `metadata.dependencies`, e.g.
  `community.library_inventory_filtering_v1`, with processor `galaxy`. Their version
  ranges are not used, because Backpack collects every version of a dependency. A key
  that isn't a collection name is logged and skipped, as is a collection naming itself.
- **Skipped versions**: a version Galaxy lists but has no details for (404), or whose
  download URL isn't an `http`/`https` URL, is logged as a warning and left out. As it
  isn't recorded, it is tried again on the next run.
- **collect_requests**: none.

A deprecated collection is collected like any other; the processor logs that it is
deprecated.

## Preview

The preview reads the collection and every page of its versions, and the details of the
newest version only (Galaxy's `highest_version`): about 5 requests for
`community.general`. It shows every version, the newest one with its tarball, and the
dependencies of the newest version. An unknown or badly written name is shown as an
error.

## Using the collections offline

`ansible-galaxy` installs the tarballs without a server. A collection's dependencies have
to be among the tarballs given, or already installed:

```bash
ansible-galaxy collection install --offline -p <collections path> \
  community-general-14.1.0.tar.gz community-library_inventory_filtering_v1-1.1.5.tar.gz
```

A `requirements.yml` whose entries have `type: file` works the same way. Alternatively,
publish the tarballs into a private Galaxy NG or Automation Hub with
`ansible-galaxy collection publish`, and install from it as usual.

## Environment

| Variable | Meaning |
| :--- | :--- |
| `BP_GALAXY_API_URL` | Optional. The API root, default `https://galaxy.ansible.com/api/`. Read once at startup; a value that isn't an absolute URL stops the service. Only the public Galaxy's API layout is tested. |

The shared `BP_RABBIT_MQ_*` and `BP_OTEL_HOST` variables also apply.

## Failure behaviour

Requests have a 60 second timeout. Every answer is checked:

| Galaxy's answer | Exception | What happens |
| :--- | :--- | :--- |
| No answer in time, or 408 | `ArtifactTimeoutException` | Retried 5 times at once, then redelivered after 5, 15 and 30 minutes. |
| No answer (DNS, connection, TLS), 425 or 5xx | `ArtifactUpstreamException` | As above. |
| 429, or 503 with `Retry-After` | `ArtifactRateLimitedException` | Redelivered after 5, 15 and 30 minutes. |
| 404 for the collection, another 4xx, an unreadable answer, a next page on another server, more than 1,000 pages | `ArtifactMetadataException` | Not retried. |

All versions are handled within one message, so a failure part-way through loses the run
and a retry starts over.

## Limitations

- Collections only. Roles use Galaxy's older v1 API and are Git repositories; collect
  those with a direct-collect `git://` artifact.
- Signatures of certified content are not collected.
- No credentials are sent, so private servers that need a token, and Red Hat's hosted
  Automation Hub, are not supported.
- Collector.Http doesn't verify the tarballs' checksums; Galaxy publishes one per version
  (`artifact.sha256`).
