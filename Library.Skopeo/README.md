# Library.Skopeo

A small wrapper around the `skopeo` CLI, run through CliWrap. Processor.Container lists
tags with it, Collector.Container copies images into a registry, and
Collector.DockerArchive copies images into the directories it archives. The service using
it has to have `skopeo` on its `PATH`.

## SkopeoClient

| Method | skopeo command | Result |
| :--- | :--- | :--- |
| `GetTags(image)` | `list-tags docker://<image>` | `SkopeoListTagsOutput` (`Repository`, `Tags`), or null on any failure (logged) |
| `ImageExists(location)` | `inspect --tls-verify=false docker://<registry>/<host><path>` | `SkopeoManifest` (only `Name` is read), or null on any failure (logged) |
| `CopyToRegistry(location)` | `copy --dest-tls-verify=false <location> docker://<registry>/<host><path>` | `true`; a non-zero exit logs skopeo's output and throws CliWrap's `CommandExecutionException` |
| `GetDigest(reference)` | `inspect --raw docker://<reference>`, TLS verified | The digest of the manifest or index as the registry serves it, computed from the raw bytes |
| `CopyToDirectory(reference, dir, temp_dir)` | `--tmpdir <temp_dir> copy --all --preserve-digests --quiet docker://<reference> dir:<dir>` | Nothing; `dir` holds the image with every platform, every manifest and blob byte for byte |

`<registry>` is `BP_COLLECTOR_CONTAINER_REGISTRY`, read on each call to `ImageExists` and
`CopyToRegistry` (which fail when it's unset). `<host><path>` are the location's host and
path, percent-decoded and without the port: `docker://docker.io/library/nginx:1.27` gives
`docker.io/library/nginx:1.27`.

`GetDigest` and `CopyToDirectory` take an `ImageReference`,
`[registry[:port]/]repository[:tag][@sha256:<hex>]`, parsed with the distribution project's
grammar and normalised like Docker: no registry means `docker.io`, `index.docker.io` and
`registry-1.docker.io` become `docker.io`, and single-component Docker Hub names get
`library/` (`nginx:1.27` is `docker.io/library/nginx:1.27`). A reference with a digest is
copied by digest. Callers must give a tag or a digest; the library doesn't check.

Both throw `SkopeoImageMissingException` when skopeo says the image doesn't exist
(`manifest unknown`, `name unknown`, `not found`, or Docker Hub's
`requested access to the resource is denied`), and `SkopeoCommandException` with skopeo's
output for any other failure.

## Behaviour to be aware of

- Only `GetDigest` and `CopyToDirectory` can be cancelled (which kills skopeo); no call has
  a time limit of its own.
- No credentials are passed; skopeo's own credential lookup applies.
- TLS isn't verified for `ImageExists` and the destination of `CopyToRegistry`, which
  address your internal registry (it may be plain HTTP). The source registry's certificate
  is always verified.
- `CopyToRegistry` copies without `--all`, so only the host's platform of a multi-platform
  image; `CopyToDirectory` copies every platform.
- `CopyToDirectory` reuses nothing from an earlier failed copy into the same directory;
  start with an empty one.
