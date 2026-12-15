# Storage

Collectors write what they collect to one S3-compatible bucket (`BP_S3_BUCKET`), under keys
derived from where each file came from. Collector.Container is the exception: it copies
images into a container registry. The shared code is Collector.Kernel's `FileSystem` and
`S3Storage`.

## Object keys

```text
<module>/<host><path>
```

- `<module>` is the storage namespace: the processor ID (`npm`, `nuget`, `pypi`, ...)
  unless the processor gave the file another `folder`.
- `<host><path>` come from the file's URL: the scheme, port, query string and fragment are
  dropped, the host is lower-cased, the path is percent-decoded, and `/-/` becomes `/`.

| Source URL (processor) | Object key |
| :--- | :--- |
| `https://registry.npmjs.org/express/-/express-4.18.2.tgz` (npm) | `npm/registry.npmjs.org/express/express-4.18.2.tgz` |
| `https://api.nuget.org/v3-flatcontainer/newtonsoft.json/13.0.3/newtonsoft.json.13.0.3.nupkg` (nuget) | `nuget/api.nuget.org/v3-flatcontainer/newtonsoft.json/13.0.3/newtonsoft.json.13.0.3.nupkg` |
| `https://releases.hashicorp.com/terraform-provider-aws/5.31.0/terraform-provider-aws_5.31.0_linux_amd64.zip` (terraform) | `terraform/releases.hashicorp.com/terraform-provider-aws/5.31.0/terraform-provider-aws_5.31.0_linux_amd64.zip` |
| `hf://openai-community/gpt2/config.json?revision=<sha>` (huggingface) | `huggingface/openai-community/gpt2/config.json` |

So the bucket mirrors the upstream URLs, grouped by ecosystem, and the same URL always maps
to the same key. (Collector.Huggingface builds its key itself, without the `/-/` rule.)

### Storage path overrides

A processor can give a file a `storage_path` to store it somewhere other than its URL says,
typically a file downloaded from a mirror or CDN that belongs where the original would be.
The key is then `<module>/<storage_path>`, with the path used exactly as written (no
lower-casing, no `/-/` rule):

| Source URL | `storage_path` | Object key (processor `maven`) |
| :--- | :--- | :--- |
| `https://maven-mirror.google.com/file.txt` | `repo.maven.org/file.txt` | `maven/repo.maven.org/file.txt` |

- The file is still downloaded from its URL, and `folder` still picks the module.
- A `storage_path` must be a plain relative path: no leading `/`, no `\`, no empty, `.` or
  `..` segments, no control characters, and short enough that its delta link key fits in
  S3's 1024 bytes. A collector logs an invalid one and doesn't collect the file.
- Only Collector.Http and Collector.Huggingface apply overrides; the collectors with their
  own layout (below) log a warning and store the file where they always do.
- Changing a file's `storage_path` changes its key: the file is downloaded again to the new
  key and transferred again, and the object at the old key stays.

**Who may set one.** Without an override, a key always names the host a file came from.
An override removes that guarantee, since any URL can then be stored under any path, so only
trusted sources may set one:

- **Processors**, from upstream metadata or from settings only administrators control.
  Never from the artifact's `config`: any signed-in user sets those values when adding an
  artifact.
- **Administrators**, through `POST /api/artifact/collect`. Anyone else who sends a
  `storage_path` there gets 403.

### Collectors with their own layout

| Collector | Key | What's stored |
| :--- | :--- | :--- |
| [Collector.Git](Collector.Git/README.md) | `git/<host>/<path>@<id>`, e.g. `git/github.com/dotnet/runtime@20261215T120000123Z` | Git bundles: the first one of a repository in full, later ones with the changes of the [bundle window](Collector.Git/README.md#the-bundle-window). Earlier versions stored one full bundle at `git/<host>/<path>`, replaced on every run. |
| [Collector.DockerArchive](Collector.DockerArchive/README.md) | `docker-archive/<registry>/<repository>/<tag>.oci.tar`, e.g. `docker-archive/docker.io/library/alpine/3.18.oci.tar`; a port becomes `_<port>`, a digest `@sha256-<hex>` | An OCI image layout tarball with every platform, byte for byte as the registry serves it. Archives written before 6 December 2026 are `docker save` tarballs under `docker-archive/<host>/<reference with / → _, : → __COLON__, . → __DOT__>.tar`. |
| [Collector.Wget](Collector.Wget/README.md) | `wget/<host>/<path>` | Website files; directory URLs become `index.html`, pages get `.html`, query strings are folded into the name |
| [Collector.Container](Collector.Container/README.md) | — | No S3: images go to `BP_COLLECTOR_CONTAINER_REGISTRY` as `<registry>/<host><path>:<tag>`, e.g. `registry.internal:5000/docker.io/library/nginx:1.27` |

## When a file is downloaded

| Collector | Downloads when | So |
| :--- | :--- | :--- |
| Collector.Http | The key doesn't exist, or the request has `force` | A file that changes upstream under the same URL isn't refreshed. If several URLs map to one key, the first one stored wins. |
| Collector.Huggingface | The stored `x-hf-etag` differs from upstream's ETag | Files that changed are downloaded again; the revision isn't part of the key |
| Collector.Git | Always fetches; uploads when the repository changed within the bundle window, in full on Force collect | Each bundle is a new object; transfer all of them |
| Collector.DockerArchive | The archive doesn't exist, or the request has `force` | A moving tag such as `latest` is only refreshed by Force collect on its direct-collect artifact |
| Collector.Wget | Always | Every request downloads and overwrites everything |
| Collector.Container | The image isn't in the target registry | Moving tags aren't refreshed |

Only Force collect, on a direct-collect artifact, sends `force`: re-tracks, validations and
routed files never do.

## Writing objects

- **Bucket**: created on first use if it doesn't exist and the key may create buckets;
  otherwise create it yourself.
- **No partial objects**: a put stores the whole object or nothing. Bodies that can't be
  rewound (HTTP downloads) are first buffered in full in the temp directory so an upload
  can be retried, so give collectors temp space for the largest file.
- **Failures**: each upload is tried up to 6 times; while S3 keeps failing, the call goes on
  trying for up to 10 minutes. Then the collect request is redelivered every 15 minutes for
  a day before it's discarded (see [Collector.Kernel](Collector.Kernel/README.md#uploads-and-retries)).
- **Concurrency**: two collectors writing the same key store the same content, and the last
  write wins.

## Delta links

Most newly stored files also get a small marker object:

```text
delta/<module>/<yyyy_MM_dd>/<host><path>
```

The date is the UTC day the file was stored, and the object's content is the key of the
stored file. For a file with a [storage path override](#storage-path-overrides),
`<host><path>` is the override, so the delta folder has the same layout as the stored files.
Listing `delta/<module>/<day>/` therefore gives exactly what was added to that module on that
day.

| Collector | Delta links |
| :--- | :--- |
| Collector.Http | For every stored file, after confirming it's in the bucket; written again when a retried message finds the file stored (unless `BP_COLLECTOR_HTTP_DELTA` isn't `true`) |
| Collector.Huggingface | For downloaded files only, not ones found up to date, except when a message is handled again (unless `BP_COLLECTOR_HTTP_DELTA` isn't `true`) |
| Collector.Git | For every uploaded bundle |
| Collector.DockerArchive | For every stored archive, and again when a retried message finds it stored |
| Collector.Wget, Collector.Container | None |

Backpack never removes delta objects; expire them with a bucket lifecycle rule if you don't
need them.

## Transferring and using the files

An incremental transfer copies what was added since the last one:

1. List the delta objects of the days since the last transfer, for the modules you carry.
2. Read each one to get the key of the file it points to.
3. Copy those files, keeping their keys, to the transfer medium, and from there into a bucket
   or directory on the other side.

Backpack doesn't serve what it collects. On the other side, use the files as they are or
load them into whatever serves each ecosystem, keeping the `<host><path>` structure where a
tool expects upstream URLs:

| Files | Use them with |
| :--- | :--- |
| Packages (`npm/`, `pypi/`, `nuget/`, `galaxy/`, ...) | A package proxy or repository server, or the package manager's offline install. Processor.Galaxy's README has the `ansible-galaxy` commands. |
| Git bundles (`git/`) | [Backpack.GitUnpack](Backpack.GitUnpack/README.md), which keeps bare mirrors up to date from them, or `git clone`/`git fetch` from a bundle by hand. Later bundles build on earlier ones: a bundle lost in transfer is covered by the next within the bundle window, after that only by a Force collect. |
| OCI archives (`docker-archive/`) | `skopeo copy --all --preserve-digests oci-archive:<file> docker://<your registry>/<repository>:<tag>`, which copies every platform and keeps the upstream digests |
| Images in a registry (Collector.Container) | Copy the registry's storage, or copy the images with `skopeo copy` |
