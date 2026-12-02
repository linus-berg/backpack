# Processor.HuggingFace

Mirrors Hugging Face Hub model repositories. The processor reports a single version, the
model's current commit, with one file for each file in the repository. Collector.Huggingface
downloads the files. Image: `ghcr.io/linus-berg/backpack/processor/huggingface`.

## Queues

| Queue | Handles | Concurrency |
| :--- | :--- | :--- |
| `processor-huggingface` | `ArtifactProcessRequest`, replies `ArtifactProcessedRequest` to `gateway-ingest-processed` | 10 |
| `processor-huggingface-preview` | `ArtifactPreviewRequest`, responds with `ArtifactPreviewResponse` | 10 |

The processor document in `backpack-processors` must have `_id: "huggingface"`.
Compose/mongo-init.js doesn't create it.

## Artifact ID

The model id as it appears in the Hub URL, for example `openai-community/gpt2`. Only
models are supported, because the lookup goes to `/api/models/<id>`. Datasets and Spaces are
not.

## Configuration

None. The processor reads no `artifact.config` keys.

## What it reports

The processor sends one unauthenticated request: `GET https://huggingface.co/api/models/<id>`.

- **Versions**: exactly one, keyed by the `sha` the API returns. Existing versions are
  removed first (HuggingFace.cs:51). When the model changes, the previous commit therefore
  disappears from the artifact.
- **Files**: one per entry in `siblings`. The name is `rfilename`, the file's path in the
  repository (for example `config.json` or `onnx/model.onnx`). The URI is
  `hf://<id>/<rfilename>?revision=<sha>&modelId=<id>`. The folder is empty, so the module is
  `huggingface`.
- **Download**: the `hf` scheme routes each file to `collector-hf` (Collector.Huggingface).
  It downloads `https://huggingface.co/<id>/resolve/<sha>/<rfilename>` and stores it at
  `<module>/<URI host><URI path>`, for example
  `huggingface/openai-community/gpt2/config.json`.
- **Dependencies** and **collect_requests**: none.

## Preview

The preview handler runs the same lookup on a new artifact (request config ignored). A
failure is returned as the preview's error, e.g. `<id>: Hugging Face has no public model with
this id (HTTP 401)` for a mistyped id or a pasted URL.

## Environment

- The shared variables `BP_RABBIT_MQ_HOST`, `BP_RABBIT_MQ_USER`, `BP_RABBIT_MQ_PASS` and
  `BP_OTEL_HOST`.
- The processor sends no token, so private models are not visible to it.
- `BP_HF_TOKEN` is read only by Collector.Huggingface, for downloads.

## Failure behaviour

The metadata call (60 s timeout) is checked answer by answer, and the artifact is left
unchanged whenever it fails:

| Answer | Thrown | Retried |
| :--- | :--- | :--- |
| No answer in time; 408 | `ArtifactTimeoutException` | yes |
| Unreachable (connection, DNS, TLS); 425, 5xx | `ArtifactUpstreamException` | yes |
| 429, or 503 with `Retry-After` | `ArtifactRateLimitedException` | later only (redelivery) |
| 401 or 404: no public model with this id (Hugging Face answers 401 for a model that doesn't exist, too) | `ArtifactMetadataException` | no |
| Another 4xx, an unreadable body, or no `sha` | `ArtifactMetadataException` | no |

## Limitations

- **All files are collected.** There is no include or exclude pattern, and the artifact
  filter is matched against the commit sha, not against file names.
- **Semver filters fail.** With `filter_type` `SEMVER_RANGE`, the sha fails to parse in
  Collector.Router and the route request faults.
- **Keys don't include the revision.** A new commit overwrites the stored files under the
  same keys. Collector.Huggingface compares ETags to decide whether to download again.
- **Organisation names are lower-cased in keys.** `System.Uri` lower-cases the URI host, so
  `Qwen/Qwen2.5-7B-Instruct` is stored under
  `huggingface/qwen/Qwen2.5-7B-Instruct/...`.
