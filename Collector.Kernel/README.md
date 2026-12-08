# Collector.Kernel

The shared library of the collectors that write to S3-compatible storage (Http,
Huggingface, Git, Wget, DockerArchive). It builds the S3 client from environment variables
and provides `FileSystem`, which derives object keys, uploads files and writes delta links.
Integration.API also uses it, only to report on S3's health. (`ICollector`, the interface
every collector implements, is in Core.Kernel.)

## Setup

A collector calls `services.AddStorage()` and registers `FileSystem` as a singleton.
`AddStorage` reads the S3 variables below while the host is built, so a missing one stops
the service at startup (`NoNullAllowedException: <NAME> is null!`).

It also adds the `s3` readiness check on `/healthz/ready`: healthy when the bucket exists,
degraded when it doesn't exist yet (it's created on first write), unhealthy when S3 is
unreachable or rejects the credentials. Integration.API adds the same check, as degraded at
worst, and only when all the S3 variables are set; it never creates the bucket.

## Settings

| Variable | Default | Meaning |
| :--- | :--- | :--- |
| `BP_S3_ENDPOINT` | — | **Required.** `https://host:port` uses TLS; `http://host:port` or a bare `host:port` uses plain HTTP. |
| `BP_S3_ACCESS_KEY` | — | **Required.** |
| `BP_S3_SECRET_KEY` | — | **Required.** |
| `BP_S3_SESSION_TOKEN` | empty | The session token of temporary credentials (STS, SSO). Temporary credentials expire and aren't renewed. |
| `BP_S3_BUCKET` | — | **Required.** Created if it's missing: checked once per process, on the first storage call; a bucket another replica created at the same moment counts as created. |
| `BP_S3_REGION` | — | **Required, but may be empty.** Requests are signed for it, and a bucket created here is created in it. When empty, AWS endpoints (`*.amazonaws.com`) use the region in their host name (`s3.amazonaws.com` is `us-east-1`), and other servers get `us-east-1`. On AWS, set it to the bucket's region. |
| `BP_S3_TRACING` | `false` | `true` prints every S3 request (headers without the signature), its status, and the body of error answers. Anything but `true`/`false` stops the service at startup. |
| `BP_COLLECTOR_DIRECTORY` | `/data/` | Local working directory; `GetModuleDir(name)` returns `<dir>/<name>`. Only Collector.Git and Collector.DockerArchive use it. |

## Object keys

`GetArtifactPath(module, url)` returns `<module>/<host><path>`: the host is lower-cased and
loses its port, the path is percent-decoded, query and fragment are dropped, and every
`/-/` becomes `/`. Backslashes become `/` on every read and write.

```text
module npm, https://registry.npmjs.org/@babel/core/-/core-7.0.0.tgz
→ npm/registry.npmjs.org/@babel/core/core-7.0.0.tgz
```

`GetArtifactPath(module, url, storage_path)` returns `<module>/<storage_path>` instead when
`storage_path` is set, after `StoragePath.Validate` (Core.Kernel) has accepted it; it throws
`InvalidStoragePathException` otherwise. The URL is parsed either way, so an invalid URL
throws `UriFormatException` with or without an override. See
[Storage path overrides](../STORAGE.md#storage-path-overrides).

Collector.Http uses it for every request, Collector.Huggingface for requests with an
override. The other collectors build their own keys.

## Delta links

`CreateDeltaLink(module, url, artifact_path, storage_path)` writes a small object at
`delta/<module>/<yyyy_MM_dd>/<host><path>` (the UTC date of the write; host and path as
above, or the `storage_path` when it's set). Its content is the key of the stored file:
`artifact_path` if given, otherwise `GetArtifactPath(module, url, storage_path)`. A second
write on the same day overwrites the link, and nothing ever deletes links.

```text
delta/npm/2026_10_31/registry.npmjs.org/@babel/core/core-7.0.0.tgz
  content: npm/registry.npmjs.org/@babel/core/core-7.0.0.tgz
```

## Uploads and retries

Every storage call waits for S3 when it fails:

1. **Each upload attempt** (`PutFile`, `PutString`) is tried up to 6 times, 5 seconds
   apart.
2. **When S3 keeps failing** (unreachable, erroring, rejecting the credentials), the call
   goes on trying every 15 seconds for up to 10 minutes, with a warning once a minute.
   While it waits, so does the request; a collector whose request slots all wait takes no
   more messages, and the rest stay in its queue until S3 answers again.
3. **After 10 minutes** the call throws `ArtifactStorageException`. The collector endpoints
   redeliver such a message every 15 minutes for a day. Collector.Wget is the exception: it
   catches the exception and completes the message. Collector.DockerArchive first runs the
   request again up to 20 times itself.

A key or bucket that doesn't exist is an answer, not a failure: `Exists` is false and
`GetFileInfo` null only when S3 reports it missing.

- A stream that can't be rewound (an HTTP response body) is first copied in full to a temp
  file (`TMPDIR`, usually `/tmp`), deleted after the upload. Collectors need temp space for
  the largest file times the downloads running at once. A failing source (a download that
  ends early) throws as it is; a failing temp disk becomes `ArtifactStorageException`.
- An upload replaces what's at the key; the new object appears only once it's complete.
  Files of 16 MiB or more go up as a multipart upload, and metadata (such as
  Collector.Huggingface's `x-hf-etag`) is sent only with the request that starts it, since
  AWS S3 rejects metadata on the parts.
