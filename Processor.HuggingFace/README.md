# Processor.HuggingFace

Mirrors Hugging Face Hub models: every file of a model's current commit. Collector.Huggingface
downloads them.

| | |
| :--- | :--- |
| Processor ID | `huggingface` |
| Artifact ID | The model id from its URL: `openai-community/gpt2`. Models only; datasets and Spaces are not supported. |
| Settings | None |
| Files | One per file in the model repository, collected by Collector.Huggingface (`hf://`) |
| Dependencies | None |
| Image | `ghcr.io/linus-berg/backpack/processor/huggingface` |

Queues, previews, shared settings and retries work the same for every processor; see
[What every processor has in common](../docs/ServiceInventory.md#what-every-processor-has-in-common).
The Compose seed data has no `huggingface` definition; add one before using it.

## How it works

One request, `GET https://huggingface.co/api/models/<id>` (60 second timeout).

- **Version**: exactly one, the commit `sha` the API returns. Earlier versions are removed
  from the artifact first, so when the model changes the previous commit disappears.
- **Files**: one per entry in `siblings`, named by its path in the repository
  (`config.json`, `onnx/model.onnx`), with the URI
  `hf://<model>/<path>?revision=<sha>&modelId=<model>`, where `<model>` is the id the API
  returns.

Collector.Huggingface downloads `https://huggingface.co/<model>/resolve/<sha>/<path>`
and stores it under the module `huggingface`:

```text
hf://openai-community/gpt2/config.json?revision=<sha>&modelId=openai-community/gpt2
→ huggingface/openai-community/gpt2/config.json
```

Private models can't be added, because the processor sends no token. Downloading the files
of gated models needs `BP_HF_TOKEN` on the collector (see its README).

## Failures

| Answer | Result |
| :--- | :--- |
| No answer in time, or 408 | Retried |
| Unreachable (connection, DNS, TLS), 425 or 5xx | Retried |
| 429, or 503 with `Retry-After` | Retried later |
| 401 or 404 (Hugging Face answers 401 for a model that doesn't exist, too) | Not retried; the preview says "no public model with this id" |
| Another 4xx, an unreadable answer, or no `sha` | Not retried |

## Limitations

- Every file is collected: there's no include or exclude pattern, and the artifact's
  filter is matched against the commit sha, not file names.
- A `SEMVER_RANGE` filter fails on the sha, and then nothing is routed.
- Keys don't contain the revision: a new commit's files replace the previous ones under
  the same keys (the collector re-downloads files whose ETag changed).
- The organisation is lower-cased in keys, because URI hosts are:
  `Qwen/Qwen2.5-7B-Instruct` is stored under `huggingface/qwen/Qwen2.5-7B-Instruct/`.
