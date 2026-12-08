# Processor.Galaxy

Mirrors Ansible collections from [Galaxy](https://galaxy.ansible.com): the tarball of
every version, and the collections each version depends on.

| | |
| :--- | :--- |
| Processor ID | `galaxy` |
| Artifact ID | The collection's full name, `<namespace>.<name>`, as `ansible-galaxy collection install` takes it: `community.general`. Lower case letters, digits and `_` only; anything else is refused before any request. |
| Settings | Optional `BP_GALAXY_API_URL` |
| Files | `collection`, one per version, collected by Collector.Http |
| Dependencies | `metadata.dependencies` of each version |
| Image | `ghcr.io/linus-berg/backpack/processor/galaxy` |

Queues, previews, shared settings and retries work the same for every processor; see
[What every processor has in common](../docs/ServiceInventory.md#what-every-processor-has-in-common).
Roles aren't supported: they use Galaxy's older API and are Git repositories, so collect
them as direct-collect `git://` artifacts.

## How it works

All requests go to `<api>/v3/plugin/ansible/content/published/collections/index/`, where
`<api>` is `https://galaxy.ansible.com/api/` unless `BP_GALAXY_API_URL` says otherwise.

1. `GET <namespace>/<name>/` checks that the collection exists. This is needed because
   Galaxy answers the version list of a collection that doesn't exist with status 200
   and no versions.
2. `GET <namespace>/<name>/versions/?limit=100&offset=0`, then each `links.next`. Galaxy
   returns at most 100 versions per page, newest published first; every page is read on
   every run.
3. For each version the artifact doesn't have yet, `GET <namespace>/<name>/versions/<version>/`.

`community.general` (251 versions) takes 255 requests on its first run and 4 on later
runs without new versions.

- **Files**: `collection`, the version's `download_url`. That URL is stable and redirects
  to a signed one that expires; Collector.Http follows the redirect, and the key comes
  from the stable URL, so every collection's tarballs end up in one folder:

  ```text
  https://galaxy.ansible.com/api/v3/plugin/ansible/content/published/collections/artifacts/community-general-14.1.0.tar.gz
  → galaxy/galaxy.ansible.com/api/v3/plugin/ansible/content/published/collections/artifacts/community-general-14.1.0.tar.gz
  ```
- **Dependencies**: the keys of each new version's `metadata.dependencies`, e.g.
  `community.library_inventory_filtering_v1`. Their version ranges aren't used, because
  every version of a dependency is collected. A key that isn't a collection name is
  logged and skipped; a collection naming itself is skipped.
- **Skipped versions**: a version Galaxy lists without details (404), or without an
  `http`/`https` download URL, is logged and left out, and tried again on the next run.
- A deprecated collection is collected like any other; the log says it's deprecated.

The **preview** reads every page of versions but only the newest version's details,
about 5 requests: it shows every version, and the newest one with its tarball and
dependencies.

## Settings

| Variable | Meaning |
| :--- | :--- |
| `BP_GALAXY_API_URL` | The API root, default `https://galaxy.ansible.com/api/`. Read at startup; a value that isn't an absolute URL stops the service. Only the public Galaxy's layout is tested, and no credentials are sent, so servers that need a token (such as Red Hat's Automation Hub) aren't supported. |

## Using the collections offline

`ansible-galaxy` installs the tarballs without a server, as long as each collection's
dependencies are among the tarballs given or already installed:

```bash
ansible-galaxy collection install --offline -p <collections path> \
  community-general-14.1.0.tar.gz community-library_inventory_filtering_v1-1.1.5.tar.gz
```

A `requirements.yml` whose entries have `type: file` works the same way. Alternatively,
publish the tarballs into a private Galaxy NG or Automation Hub with
`ansible-galaxy collection publish`, and install from it as usual.

## Failures

Requests time out after 60 seconds.

| Galaxy's answer | Result |
| :--- | :--- |
| No answer in time, or 408 | Retried |
| No answer at all (DNS, connection, TLS), 425 or 5xx | Retried |
| 429, or 503 with `Retry-After` | Retried later |
| 404 for the collection, another 4xx, an unreadable answer, a next page on another server, more than 1,000 pages | Not retried |

All versions are handled within one message, so a failure part-way through loses the run
and a retry starts over.

## Limitations

- Signatures of certified content aren't collected.
- Collector.Http doesn't verify the tarballs' checksums, although Galaxy publishes one
  per version (`artifact.sha256`).
