# Collector.DockerArchive

Copies a container image, with every platform and byte for byte, and stores it in S3 as an
OCI image layout tarball. Every manifest, index and blob keeps the digest its registry
serves, so images pinned by digest, and signatures over digests, still match on the other
side.

| | |
| :--- | :--- |
| Queue | `collector-docker-archive`, one request at a time |
| Locations | `docker-archive://<registry>/<repository>:<tag>`, with or instead of the tag a digest: `docker-archive://ghcr.io/org/app@sha256:<hex>`, `...:1.0@sha256:<hex>`. The registry may have a port. |
| Stores | S3, at `docker-archive/<registry>/<repository>/<tag>.oci.tar` |
| Downloads | When the archive isn't stored yet, or the request has `force` |
| Delta links | Yes |
| Image | `ghcr.io/linus-berg/backpack/collector/docker-archive` |

Images reach it as direct-collect artifacts, e.g. a `direct` artifact
`docker-archive://docker.io/library/alpine:3.18`. The S3 settings, retries and other
behaviour shared by every collector are described under
[What every collector has in common](../docs/ServiceInventory.md#what-every-collector-has-in-common).

## How a request is handled

1. The reference is parsed with the distribution project's grammar and normalised like
   Docker does: `docker.io/nginx` (and `index.docker.io`, `registry-1.docker.io`) becomes
   `docker.io/library/nginx`. An invalid reference, or one with neither tag nor digest, is
   logged and the request ends.
2. If the archive's key is already in the bucket and the request isn't forced, the request
   ends without contacting the registry. When the message is being handled again, the delta
   link is written first, in case an earlier attempt stored the archive and failed before
   its link.
3. `skopeo inspect --raw` reads the manifest digest, with the source registry's TLS
   verified.
4. `skopeo copy --all --preserve-digests docker://<reference> dir:<work>/image` copies the
   index and every platform's manifests and blobs unchanged, into a new working directory
   below `<BP_COLLECTOR_DIRECTORY>/docker-archive/`. A reference with a digest is copied by
   digest.
5. skopeo's exit code is checked, and the directory is checked against the manifests:
   every child manifest and blob must be there with the size its descriptor says.
6. The archive is assembled from the directory while it streams to S3, so no tar file is
   written to disk. Then the delta link is written and the working directory deleted.

The request's `module` is ignored.

### Moving tags and `force`

A stored archive is never compared with the registry, so scheduled re-tracks and
validations of stored images make no registry requests and use none of a registry's pull
limit. The other side of this: a tag that moves upstream, such as `latest`, stays at the
version first collected.

To refresh one, use **Force collect** on the direct-collect artifact. It sends the request
with `force`, which copies the image again, replaces the archive under the same key and
writes a new delta link, so the next transfer carries it. Only that action sends `force`;
re-tracks, validations, adding an artifact and routed files never do.

## Storage layout

```text
docker-archive/<registry>/<repository>/<tag>.oci.tar
docker-archive/<registry>/<repository>/@sha256-<hex>.oci.tar          (by digest)
docker-archive/<registry>/<repository>/<tag>@sha256-<hex>.oci.tar     (tag and digest)
```

| Location | Object key |
| :--- | :--- |
| `docker-archive://docker.io/nginx:1.27` | `docker-archive/docker.io/library/nginx/1.27.oci.tar` |
| `docker-archive://registry.internal:5000/team/app:1.0` | `docker-archive/registry.internal_5000/team/app/1.0.oci.tar` |
| `docker-archive://ghcr.io/org/app@sha256:<hex>` | `docker-archive/ghcr.io/org/app/@sha256-<hex>.oci.tar` |

Registry and repository are the normalised ones. A port is written as `_<port>`, so keys
contain no `:`, and the digest is marked with `@`, which a tag can't contain;
`ArchiveKey.TryDecode` turns a key back into the reference. The delta link mirrors the key,
e.g. `delta/docker-archive/<yyyy_MM_dd>/docker.io/library/nginx/1.27.oci.tar`. The object's
metadata holds the `reference` and the manifest `digest`.

Archives written before commit `40edb53` (6 December 2026) are tarballs in the
`docker save` format, under
`docker-archive/<host>/<reference>.tar`, where the reference has `/` written as `_`, `:` as
`__COLON__` and `.` as `__DOT__`. Nothing renames or deletes them, and they aren't
recognised as stored, so each of those images is copied once more under its new key.

## Archive format

An OCI image layout in an uncompressed tar:

```text
oci-layout                         {"imageLayoutVersion":"1.0.0"}
index.json                         one descriptor: the image's index or manifest
blobs/sha256/<hex>                 the top-level index or manifest, then every
...                                child manifest, then configs and layers
```

Docker media types (manifest lists, schema 2 manifests) are stored as they are, which the
OCI image layout allows; skopeo's own `oci-archive:` refuses them with
`--preserve-digests`. skopeo reads the archives back, Docker media types included; to load
one into a registry on the other side with every platform and the upstream digests:

```console
skopeo copy --all --preserve-digests oci-archive:<file> docker://<registry>/<repository>:<tag>
```

The descriptor in `index.json`, the second entry of the tar, names the image:

| Annotation | Value |
| :--- | :--- |
| `org.opencontainers.image.ref.name` | The full reference, e.g. `docker.io/library/nginx:1.27` |
| `io.github.linus-berg.bento.reference` | The same normalised reference |
| `io.github.linus-berg.bento.exported` | When the copy finished, in UTC; tells several exports of a moving tag apart |

`index.json` isn't content addressed, so the annotations change no digest. Entries over
8 GiB get a pax header with their size.

## Settings

| Variable | Default | Meaning |
| :--- | :--- | :--- |
| `BP_COLLECTOR_DIRECTORY` | `/data/` | Working directories go to `<dir>/docker-archive/`; give it room for the largest image with all its platforms (an image of 30 GB for one platform can be 60 GB or more for all) |

skopeo writes its blobs and temporary files into the working directory, so nothing goes to
`/var/tmp` or the container's writable layer. Working directories left by a crash are
removed when the first request after a start is handled.

The image contains a static skopeo built from source (`SKOPEO_VERSION`, default 1.21.0)
and a `/etc/containers/policy.json` that accepts every image without signature
verification. No registry credentials are passed; skopeo's own credential lookup applies.

## Failures

The whole request runs inside a retry policy that tries up to 20 more times, 2 seconds
apart, on any exception except cancellation. Every attempt starts with an empty directory
and copies the whole image again.

| Situation | Result |
| :--- | :--- |
| The registry doesn't have the image (`manifest unknown`, `name unknown`, `not found`, or Docker Hub's `requested access to the resource is denied`) | Warning; not retried |
| A failed skopeo run or an incomplete directory, 21 times | The message is discarded |
| S3 failing | Each attempt first waits up to 10 minutes for S3; when the attempts run out, the message is redelivered every 15 minutes for a day. A long outage can reach the 180-minute consume timeout first. |

Nothing is uploaded unless skopeo succeeded and the directory is complete, and an upload
either replaces the object completely or leaves the previous one. MassTransit's
180-minute consume timeout stops skopeo.

## Limitations

- With one request at a time, a failing image holds the queue for its 21 attempts.
- RabbitMQ redelivers a message that isn't finished within its `consumer_timeout`
  (30 minutes by default): raise it for images that take longer to copy and upload.
- Signatures and attestations stored as separate tags or referrers (cosign's
  `sha256-<hex>.sig`, OCI referrers) aren't copied; attestations inside the index, as
  BuildKit writes them, are.
- Registries given by IPv6 address aren't supported.
- Tags differing only in case (`Latest`, `latest`) get keys that collide on
  case-insensitive file systems.
