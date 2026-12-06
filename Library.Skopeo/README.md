# Library.Skopeo

Small wrapper around the `skopeo` CLI, run through CliWrap. Used by Processor.Container
(listing tags), Collector.Container (copying images to a registry) and
Collector.DockerArchive (copying images to directories it archives). It runs `skopeo` from `PATH`; the
image of the service that uses it has to provide the binary.

## SkopeoClient

| Method | skopeo command | Result |
|--------|----------------|--------|
| `GetTags(image)` | `list-tags docker://<image>` | `SkopeoListTagsOutput` (`Repository`, `Tags`), or null on any failure (logged). |
| `ImageExists(location)` | `inspect --tls-verify=false docker://<registry>/<host><path>` | `SkopeoManifest` (only `Name` is parsed), or null on any failure (logged). |
| `CopyToRegistry(location)` | `copy --dest-tls-verify=false <location> docker://<registry>/<host><path>` | `true`. A non-zero exit logs stderr and throws CliWrap's `CommandExecutionException`. |
| `GetDigest(reference)` | `inspect --raw docker://<reference>` (TLS verified) | The digest of the manifest or index as the registry serves it, computed from the raw bytes. |
| `CopyToDirectory(reference, dir, temp_dir)` | `--tmpdir <temp_dir> copy --all --preserve-digests --quiet docker://<reference> dir:<dir>` | Nothing; the image with every platform is in `dir`, every manifest and blob byte for byte as upstream. |

`<registry>` is `BP_COLLECTOR_CONTAINER_REGISTRY`. `<host><path>` comes from `Models/Image`:
host and path of the location, percent-decoded, without the port, e.g.
`docker://docker.io/library/nginx:1.27` gives `docker.io/library/nginx:1.27`.

`GetDigest` and `CopyToDirectory` take a `Models/ImageReference`:
`[registry[:port]/]repository[:tag][@sha256:<hex>]`, parsed with the grammar of the
distribution project and normalised like Docker: no registry means `docker.io`,
`index.docker.io` and `registry-1.docker.io` become `docker.io`, and single component
Docker Hub names get `library/` (`nginx:1.27` is `docker.io/library/nginx:1.27`). A
reference with a digest is copied by digest. Both throw `SkopeoImageMissingException`
when skopeo's error says the image does not exist (`manifest unknown`, `name unknown`,
`not found`, or Docker Hub's `requested access to the resource is denied`), and
`SkopeoCommandException` with skopeo's stderr for any other non-zero exit.

## Configuration

| Variable                          | Default | Effect |
|-----------------------------------|---------|--------|
| `BP_COLLECTOR_CONTAINER_REGISTRY` | none    | Read on each call to `ImageExists` and `CopyToRegistry`; throws `NoNullAllowedException` when unset. Not used by `GetTags` or `CopyToTar`. |

## Behaviour to be aware of

- Only `GetDigest` and `CopyToDirectory` take a cancellation token (it kills skopeo); no
  call has a timeout of its own.
- No credentials are passed; skopeo's default credential lookup applies.
- TLS verification is off for `ImageExists` and for the destination of `CopyToRegistry`,
  which address the internal target registry (it may be plain HTTP). The source registry's
  certificate is always verified.
- `CopyToRegistry` runs `copy` without `--all`, so for multi-arch images only the image for
  the host's platform is copied. `CopyToDirectory` copies every platform.
- The `dir:` destination of `CopyToDirectory` reuses nothing from an earlier, failed copy
  into the same directory; callers should start with an empty one.
