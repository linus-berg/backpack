# Collector.Huggingface

Downloads the files of Hugging Face models for the `hf://` locations Processor.HuggingFace
reports, and stores them in S3. A file is downloaded again only when its ETag on
huggingface.co changes.

| | |
| :--- | :--- |
| Queue | `collector-hf`, 10 requests at a time |
| Stores | S3, at `<module>/<model>/<path>`, with the ETag as metadata |
| Downloads | When the file isn't stored, or its stored ETag differs from huggingface.co's |
| Delta links | For downloaded files, unless `BP_COLLECTOR_HTTP_DELTA` isn't `true` |
| Image | `ghcr.io/linus-berg/backpack/collector/huggingface` |

The S3 settings, retries and other behaviour shared by every collector are described under
[What every collector has in common](../docs/ServiceInventory.md#what-every-collector-has-in-common).

## Locations

```text
hf://<model id>/<file path>?revision=<commit sha>&modelId=<model id>
hf://moonshotai/Kimi-K2-Instruct/config.json?revision=<sha>&modelId=moonshotai/Kimi-K2-Instruct
```

The collector fetches `https://huggingface.co/<modelId>/resolve/<revision>/<file path>`.
Without `revision` it uses `main`; without `modelId`, the host and first path segment. The
file path is what follows the model id, compared ignoring case (URI hosts are lower-cased).

## How a request is handled

1. The key is `<module>/<host><path>` of the location, without the query:

   ```text
   hf://moonshotai/Kimi-K2-Instruct/config.json?revision=abc&modelId=moonshotai/Kimi-K2-Instruct
   → huggingface/moonshotai/Kimi-K2-Instruct/config.json
   ```

   A request with a `storage_path` is stored at `<module>/<storage_path>` instead.
2. `HEAD` the resolve URL. The remote ETag is its `ETag` header (without quotes), or
   `X-Linked-Etag` when there's no `ETag`.
3. If the object exists and its `x-hf-etag` metadata equals the remote ETag, nothing is
   downloaded (`Skipped <location>: <key> is up to date` at Debug).
4. Otherwise `GET` the file into a temp file and upload it with the ETag as `x-hf-etag`
   metadata, replacing the old object. A download that receives nothing for 2 minutes is
   abandoned and retried.
5. A downloaded file gets a delta link, after its object is confirmed in the bucket. A file
   found up to date doesn't, so a new commit or a validation only adds what changed. The
   exception is a message handled again (retry, redelivery, or after a restart): the attempt
   that stored the file may have failed before it wrote the link.

The revision isn't part of the key, so a new commit replaces files in place, and files
removed from the model stay in the bucket. `force` is ignored.

## Settings

| Variable | Default | Meaning |
| :--- | :--- | :--- |
| `BP_HF_TOKEN` | unset | Sent as `Authorization: Bearer <token>` on every request; needed for gated and private models |
| `BP_COLLECTOR_HTTP_DELTA` | `true` | Exactly `true` writes delta links |

The image runs as the non-root user `$APP_UID`, which needs write access to the temp
directory.

## Failures

| Situation | Result |
| :--- | :--- |
| 401, 403, 404 and other 4xx | Warning, with a hint: 401 means a gated or private model and a missing or refused `BP_HF_TOKEN`, 403 that the model's terms weren't accepted; not retried |
| The location doesn't start with its model id | Error logged; nothing requested |
| 425 or 5xx; connection, DNS, TLS or proxy errors; a body that ends early | Retried |
| 408, no headers within 100 seconds, or no data for 2 minutes | Retried |
| 429, or 503 with `Retry-After` | Retried later |
| S3 failing | Retried for a day |
| The object isn't in the bucket after the upload | Error logged, no delta link, not retried |
| A location that isn't a URI | The message fails without a warning and isn't retried |

## Limitations

- Organisations are lower-cased in keys (`Qwen/Qwen2-7B` is stored under
  `huggingface/qwen/Qwen2-7B/`).
- A file whose `HEAD` answer has no ETag is stored without one, so it's downloaded and
  linked again on every collect.
- Model weights need tens of GB of temp space per concurrent download, and a download that
  keeps receiving data, however slowly, has no overall time limit apart from RabbitMQ's
  `consumer_timeout` (30 minutes by default), which redelivers the message.
- Releases before the fix for capitalised organisations stored some sub-directory files
  wrongly (`1_Pooling/config.json` holding `config.json`). Validating the Hugging Face
  artifacts repairs them: their ETags don't match, so they're downloaded again.
