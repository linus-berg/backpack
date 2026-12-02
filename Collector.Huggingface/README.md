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

1. Key: `<module>/<host><path>` of the location (query string dropped).
2. `HEAD` the resolve URL. A non-2xx response ends the request silently.
3. The remote ETag is the `ETag` header (quotes removed), or `X-Linked-Etag` if there is
   no `ETag`.
4. If the object exists and its `x-hf-etag` metadata equals the remote ETag, the download
   is skipped.
5. Otherwise `GET` the file (non-2xx ends the request silently), copy it to a temp file,
   and upload it with the metadata `x-amz-meta-x-hf-etag`, replacing the old object.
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

| Situation | Result |
|-----------|--------|
| Non-2xx on `HEAD` or `GET` (404, 401 for gated models, 429) | Request completes, nothing stored, nothing logged. |
| `HEAD` response has neither `ETag` nor `X-Linked-Etag` | Exception; message faulted and discarded. |
| The location doesn't start with its `modelId` | Error logged, nothing requested or stored. |
| Connection error, no headers within 100 s (.NET default) | Message faulted and discarded. |
| S3 error | Retried by the storage policy, then faulted and discarded. |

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
- Once headers have arrived, the body download has no time limit.
