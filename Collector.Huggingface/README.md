# Collector.Huggingface

Downloads files of Hugging Face model repositories for the `hf://` locations produced by
Processor.HuggingFace and stores them in S3. A file is downloaded again only when its
ETag on huggingface.co differs from the one stored with the object.

## Queue

| Queue          | Concurrency |
|----------------|-------------|
| `collector-hf` | 10          |

## Location format

Processor.HuggingFace emits one location per file of the model's current revision:

```text
hf://<model id>/<file path>?revision=<commit sha>&modelId=<model id>
hf://moonshotai/Kimi-K2-Instruct/config.json?revision=<sha>&modelId=moonshotai/Kimi-K2-Instruct
```

The collector fetches `https://huggingface.co/<modelId>/resolve/<revision>/<file path>`.
Without `revision` it uses `main`; without `modelId` it uses the host plus the first path
segment. The file path is the location's host and path with the model id removed from the
front, compared ignoring case (.NET lower-cases the host). A location that doesn't start
with its model id is logged as an error (`Not collected: <location> names no file of the
model in its modelId`) and nothing is requested.

## How a request is handled

1. Key: `<module>/<host><path>` of the location (query string dropped), or
   `<module>/<storage_path>` when the request has a
   [storage path override](../STORAGE.md#storage-path-overrides); the delta link is then
   named after the override. An invalid override is logged as a warning and the file is
   not collected.
2. `HEAD` the resolve URL. An error answer is handled as described under
   [Failure behaviour](#failure-behaviour).
3. The remote ETag is the `ETag` header (quotes removed), or `X-Linked-Etag` if there is
   no `ETag`. With neither, step 4 is skipped and the file is downloaded.
4. If the object exists and its `x-hf-etag` metadata equals the remote ETag, the download
   is skipped (logged at Debug: `Skipped <location>: <key> is up to date`).
5. Otherwise `GET` the file, copy it to a temp file, and upload it with the metadata
   `x-amz-meta-x-hf-etag`, replacing the old object (`Collected <location> to <key>
   (<size> in <ms> ms)`). If no data arrives for 2 minutes in the middle of the body, the
   download is abandoned and retried.
6. If `BP_COLLECTOR_HTTP_DELTA` is `true` and step 5 stored the file, a delta link is
   written (after checking that the object exists). A file that step 4 found up to date
   gets no link, so a new commit or a validation adds only the changed files to the delta,
   unless the message is being handled again (a retry, a redelivery, or RabbitMQ
   delivering it once more after a restart): the attempt that stored the file may have
   failed before it wrote the link.

The `force` flag is ignored.

## Storage layout

```text
module   huggingface   (the processor ID; the Router uses it when a file has no folder)
location hf://moonshotai/Kimi-K2-Instruct/config.json?revision=abc&modelId=moonshotai/Kimi-K2-Instruct

huggingface/moonshotai/Kimi-K2-Instruct/config.json
delta/huggingface/2026_10_31/moonshotai/Kimi-K2-Instruct/config.json  (content: the key above)
```

The revision is not part of the key, so a new revision overwrites files in place. Files
that disappear from the model are never deleted from the bucket.

## Configuration

| Variable                  | Default | Effect |
|---------------------------|---------|--------|
| `BP_HF_TOKEN`             | unset   | If set, sent as `Authorization: Bearer <token>` on every request. Needed for gated or private models. |
| `BP_COLLECTOR_HTTP_DELTA` | `true`  | Exactly `true` enables delta links. |

Also required: the S3 variables in [Collector.Kernel](../Collector.Kernel/README.md) and
the shared variables in [docs/Configuration.md](../docs/Configuration.md). Logs go to
the console only.

No external binaries are needed. The image runs as the non-root user `$APP_UID`, which
must be able to write to the temp directory.

## Failure behaviour

Failures that may pass are thrown with a type that says what failed, and retried by the
endpoint's policy (see `ConfigureRetrying` in Core.Kernel). Nothing partial is ever stored.

| Situation | Result |
|-----------|--------|
| 429, or 503 with `Retry-After` | `ArtifactRateLimitedException`: redelivered after 5, 15 and 30 minutes. |
| 425 or 5xx; connection, DNS, TLS or proxy error; a body that ends early | `ArtifactUpstreamException`: 5 immediate retries, then redelivered after 5, 15 and 30 minutes. |
| 408; no headers within 100 s (.NET default); no data for 2 minutes in the middle of the body | `ArtifactTimeoutException`: retried like the above. |
| 401, 403, 404 and other 4xx | Warning `Not collected: <location> answered <status>…. Not retried`, with a hint for 401 (gated or private model, `BP_HF_TOKEN` missing or refused), 403 (the model's terms not accepted) and 404. |
| The location doesn't start with its `modelId` | Error logged, nothing requested or stored. |
| S3 error | Waited out for up to 10 minutes, then redelivered every 15 minutes for a day (see [Collector.Kernel](../Collector.Kernel/README.md#uploads-and-retries)). |

## Limitations

- .NET lower-cases the host part of the URI. For organisations with capital letters
  (`Qwen/Qwen2-7B`) the key uses the lower-cased name (`huggingface/qwen/Qwen2-7B/...`).
- Before this was fixed, files in sub-directories of such organisations were requested by
  their file name alone: they were skipped (404), or stored with the content of the
  model's top-level file of the same name (`1_Pooling/config.json` holding `config.json`).
  A validation of the Hugging Face artifacts repairs them: their stored ETag doesn't match,
  so they are downloaded again and linked.
- If the message of an attempt that stored a file is lost (not redelivered) before the
  link is written, the file gets no delta link until it changes.
- Files are copied to the temp directory before upload; model weights may need tens of
  GB of temp space per concurrent download.
- A download that keeps receiving data, however slowly, has no overall time limit.
