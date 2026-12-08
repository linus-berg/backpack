# Backpack.Tester

A console program for trying processors and collectors by hand. It calls their classes
directly, in-process, against the real upstream sources and the configured S3 storage;
RabbitMQ, MongoDB, the gateway and the API aren't involved. It isn't a test suite: there are
no assertions, only console output.

## Usage

Edit `Program.cs` so exactly one test call is active, then:

```shell
dotnet run --project Backpack.Tester
```

The launch profile sets `BP_S3_*` for an S3 server on `localhost:9000` (the development
stack's) and `BP_COLLECTOR_DIRECTORY=./data`. `Program.cs` ends with
`No test selected...`, even after a test ran.

| Test | What it does | Needs |
| :--- | :--- | :--- |
| `HuggingFaceTest` (active by default) | Processes `google/gemma-4-31B-it-assistant` with Processor.HuggingFace and downloads every file into storage: a large download | S3 |
| `PypiTest` | Processes `pandas` with Processor.Pypi and prints the version count | — |
| `TerraformTest` | A placeholder; its body is commented out | — |
| `GitTest` | Mirrors `git://github.com/linus-berg/ATM.Npm` with Collector.Git and uploads the bundle | S3, `git` |
| `SkopeoTest` | Lists the tags of `docker.io/amazon/aws-cli` with Library.Skopeo | `skopeo` |
| `S3Test` | Prints the region, endpoint and bucket from the `BP_S3_*` variables, without connecting | — |
| `WebMirrorTest` | Mirrors a URL into storage with Collector.Wget's crawler, logging at Debug | S3 |

`ServiceSetup.Build()`, which calls `AddStorage()`, runs before every test, so the S3
variables are required for all of them unless you comment that line out.

## Settings

| Variable | Default | Used by |
| :--- | :--- | :--- |
| `BP_S3_ENDPOINT`, `BP_S3_ACCESS_KEY`, `BP_S3_SECRET_KEY`, `BP_S3_BUCKET`, `BP_S3_REGION` | — (required) | Storage |
| `BP_S3_TRACING` | `false` | Storage request tracing |
| `BP_COLLECTOR_DIRECTORY` | `/data/` | Git clones |
| `BP_CREDENTIALS_FILE` | — | `GitTest`, for private repositories |
| `GITHUB_API_KEY` | — | Library.Github |
| `HTTPS_PROXY` | — | Collector.Git |

The launch profile also sets `BP_MONGO_STR` and `BP_COLLECTOR_CONTAINER_REGISTRY`, which no
test reads.

## Things to know

- Logging has no provider, so the processors' and collectors' log output is discarded; only
  `WebMirrorTest` adds a console logger.
- The Docker image has neither `git` nor `skopeo`, so `GitTest` and `SkopeoTest` only work
  outside it.
- The shared `HttpClient` sends no Hugging Face token: files of gated models aren't
  downloaded, and the test doesn't say so.
