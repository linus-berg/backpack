# Collector.DockerArchive

Copies one image from a registry with skopeo, with every platform and byte for byte, and
uploads it to S3 as an OCI image layout tarball (the format of `skopeo copy ...
oci-archive:`). Every manifest, index and blob keeps the digest the registry serves, so
images pinned by digest and signatures over digests still match on the other side.

## Queue

| Queue                      | Concurrency |
|----------------------------|-------------|
| `collector-docker-archive` | 1           |

Locations look like `docker-archive://<registry>/<repository>:<tag>`, e.g.
`docker-archive://docker.io/nginx:1.27`. A digest can be added or used instead of the tag:
`docker-archive://ghcr.io/org/app@sha256:<hex>` or `...:1.0@sha256:<hex>`. The registry may
have a port (`registry.internal:5000/team/app:1.0`).

## How a request is handled

1. The reference after `docker-archive://` is parsed with the grammar of the distribution
   project and normalised like Docker does: `docker.io/nginx` (and `index.docker.io`,
   `registry-1.docker.io`) become `docker.io/library/nginx`. An invalid reference, or one
   without tag and digest, is logged as a warning and the request ends.
2. If the archive's key (see [Storage layout](#storage-layout)) is already in the bucket and
   the request doesn't have `force`, the request ends there without contacting the
   registry (logged at Debug: `Skipped <location>: <key> is already stored`). When the
   message is being handled again (a retry or redelivery), the delta link is written
   first, in case an earlier attempt stored the archive and failed before its link.
3. `skopeo inspect --raw docker://<reference>` reads the manifest digest; the source
   registry's TLS certificate is verified.
4. `skopeo --tmpdir <work>/tmp copy --all --preserve-digests docker://<reference>
   dir:<work>/image` copies the index and every platform's manifest and blobs unchanged.
   `<work>` is a new directory below `<BP_COLLECTOR_DIRECTORY>/docker-archive/` for each
   attempt. A reference with a digest is copied by digest.
5. skopeo's exit code is checked. The directory is then checked against the manifests:
   every child manifest and blob must be there with the size its descriptor says.
6. The archive is streamed to S3 while it is assembled from the directory's files; no tar
   file is written to disk. A delta link is written, and the working directory is deleted.
   If the link can't be written, `ArtifactStorageException` is thrown and the request is
   retried; a retry within the same delivery only writes the link and doesn't copy again.

The request's `module` field is ignored.

### Moving tags and `force`

A stored archive is never compared with the registry, so scheduled re-tracks and
validations of stored images make no registry requests (and use none of a registry's pull
limit). The other side of this is that a tag that moves upstream, such as `latest`, stays
at the version first collected.

To refresh one, use **Force collect** on the direct-collect artifact (for example a
`direct` artifact `docker-archive://docker.io/library/nginx:latest`). It sends the request
with `force`, which copies the image again, replaces the archive under the same key and
writes a new delta link, so the next transfer carries it. Only that action sends `force`;
re-tracks, validations, adding an artifact and files routed from processors never do.

Archives stored under the flat keys of earlier releases are not recognised, so each of
those images is copied once more under its current key.

## Archive format

An OCI image layout in an uncompressed tar file:

```text
oci-layout                         {"imageLayoutVersion":"1.0.0"}
index.json                         one descriptor: the image's index or manifest
blobs/                             folders, so that any tool can unpack it
blobs/sha256/
blobs/sha256/<hex>                 the top-level index or manifest, then every
...                                child manifest, then configs and layers
```

Docker media types (manifest lists, schema 2 manifests) are stored as they are; the OCI
image layout allows that. skopeo's own `oci-archive:` cannot be used, because with
`--preserve-digests` it refuses to write Docker media types. The descriptor in
`index.json` carries three annotations:

| Annotation | Value |
|------------|-------|
| `org.opencontainers.image.ref.name` | The full reference, e.g. `docker.io/library/nginx:1.27` |
| `io.github.linus-berg.bento.reference` | The same full, normalised reference |
| `io.github.linus-berg.bento.exported` | When the copy finished, UTC, e.g. `2026-12-06T13:26:52.505Z`. Orders several exports of a tag that moves. |

`index.json` is not content addressed, so the annotations change no digest. It is the
second entry, so a reader knows the reference before the blobs arrive. Entries larger than
8 GiB get a pax header with their size. `skopeo copy oci-archive:<file> ...` reads the
archives back, also those with Docker media types.

## Storage layout

```text
docker-archive/<registry>/<repository>/<tag>.oci.tar
docker-archive/<registry>/<repository>/@sha256-<hex>.oci.tar          (by digest)
docker-archive/<registry>/<repository>/<tag>@sha256-<hex>.oci.tar     (tag and digest)
```

Registry and repository are the normalised ones and are used as they are: repository
paths only contain `a-z`, `0-9`, `.`, `_`, `-` and `/`. A port is written as `_<port>`
(host names cannot contain `_`), so keys contain no `:`. The digest is marked with `@`,
which a tag cannot contain. `ArchiveKey.TryDecode` turns a key back into the reference.

| Location | Object key |
|----------|------------|
| `docker-archive://docker.io/nginx:1.27` | `docker-archive/docker.io/library/nginx/1.27.oci.tar` |
| `docker-archive://ghcr.io/org/a_b__c.d-e/x:Tag_1.2-rc.3` | `docker-archive/ghcr.io/org/a_b__c.d-e/x/Tag_1.2-rc.3.oci.tar` |
| `docker-archive://registry.internal:5000/team/app:1.0` | `docker-archive/registry.internal_5000/team/app/1.0.oci.tar` |
| `docker-archive://ghcr.io/org/app@sha256:<hex>` | `docker-archive/ghcr.io/org/app/@sha256-<hex>.oci.tar` |

The delta link mirrors the key:
`delta/docker-archive/<yyyy_MM_dd>/docker.io/library/nginx/1.27.oci.tar`. A moving tag
(`latest`) that is collected again overwrites its object and gets a new delta link; the
export time inside the archive tells the copies apart. The object's metadata holds the
`reference` and the manifest `digest`.

Objects written by earlier releases (`docker-archive/<host>/<name>__COLON__<tag>.tar`, in
the `docker save` format, with decompressed layers and without the upstream manifests)
stay where they are; nothing renames or deletes them. Their keys never decode as new keys.

## Disk space

The working directory holds one copy of the image, with every platform (an image of 30 GB
for one platform can be 60 GB or more for all). skopeo writes blobs straight into the
directory and its temporary files into `<work>/tmp`, so nothing goes to `/var/tmp` or the
container's writable layer. The archive itself is never written to disk. Give
`BP_COLLECTOR_DIRECTORY` room for the largest image with all its platforms.

## Configuration

| Variable                 | Default  | Effect |
|--------------------------|----------|--------|
| `BP_COLLECTOR_DIRECTORY` | `/data/` | Working directories go to `<dir>/docker-archive/`. Needs room for the largest image with all its platforms. Everything in it is deleted when the service starts. |

Plus the S3 variables in [Collector.Kernel](../Collector.Kernel/README.md) and the shared
variables in [docs/Configuration.md](../docs/Configuration.md).
`BP_COLLECTOR_CONTAINER_REGISTRY` is not used. Logs go to the console only.

## Requirements

The Dockerfile builds a static skopeo (`SKOPEO_VERSION`, default 1.21.0) from source and
installs `policy.json` as `/etc/containers/policy.json`. That policy accepts every image
without signature verification. No registry credentials are passed by the collector;
skopeo's own credential lookup applies.

## Failure behaviour

- The whole request runs inside the `skopeo-retry` policy: any exception (a failed skopeo
  run, an incomplete directory, S3 errors after their own retries) is retried up to 20
  times, 2 seconds apart. After that the message is faulted and discarded.
- Every attempt starts with an empty directory and copies the whole image again: the
  `dir:` destination reuses nothing. Within one attempt, skopeo resumes a blob download
  whose connection broke.
- An image the registry does not have (skopeo reports `manifest unknown`, `name unknown`,
  `not found` or, for Docker Hub, `requested access to the resource is denied`) is logged
  as a warning and not retried.
- Nothing is uploaded unless skopeo exited with 0 and the directory is complete. The
  upload is a single S3 object written in one go (multipart for large archives), so a
  failed upload leaves the previous object, if any.
- MassTransit's consume timeout (180 minutes) stops skopeo.
- Working directories left by a crash are deleted when the service starts.

## Limitations

- With concurrency 1, a failing image holds the queue for its 21 attempts, each of which
  downloads the image again.
- A moving tag such as `latest` is only refreshed by Force collect (see
  [Moving tags and `force`](#moving-tags-and-force)).
- RabbitMQ closes a channel whose message is not acknowledged within its
  `consumer_timeout` (30 minutes by default), which redelivers the message. Raise
  `consumer_timeout` for images that take longer to copy and upload.
- Signatures and attestations stored as separate tags or referrers (cosign's
  `sha256-<hex>.sig`, OCI referrers) are not copied; attestations inside the index (as
  BuildKit writes them) are.
- Registries given by IPv6 address are not supported.
- Tags differing only in case (`Latest`, `latest`) get keys differing only in case, which
  collide on case-insensitive file systems.
