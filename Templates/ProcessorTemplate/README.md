# Templates/ProcessorTemplate

A `dotnet new` template (short name `backpack-processor`) for a processor project that
builds and runs as generated; you fill in `ProcessArtifact`. Processor.Galaxy was made with
it. This README is copied into every generated project, so replace it there. The full
walkthrough is in [Processor Development](../../docs/ProcessorDevelopment.md).

## Parameters

| Option | Replaces | Default | Meaning |
| :--- | :--- | :--- | :--- |
| `-n` / `--name` | `_NAME_` in file names and contents | the output directory's name | PascalCase name: project and namespace `Processor.<Name>`, classes `<Name>` and `I<Name>` |
| `--ENDPOINT` | `_ENDPOINT_` | `myprocessor` | The processor ID: the queue is `processor-<ENDPOINT>` |
| `--BASE_URL` | `_BASE_URL_` | `https://api.upstream.com` | The base URL of the `RestClient` in `<Name>.cs` |

`dotnet new backpack-processor --help` shows the option spellings your SDK uses.

## Generated files

| File | Purpose |
| :--- | :--- |
| `Processor.<Name>.csproj` | Worker SDK, net8.0, RestSharp 112.1.0; references Core.Infrastructure and Core.Kernel |
| `Program.cs` | Registers `processor-<ENDPOINT>` and `processor-<ENDPOINT>-preview` (10 at a time each) and builds the host with `ProcessorHost.Create`: logging and telemetry over OTLP, MassTransit, the health endpoint on `BP_HEALTH_PORT` |
| `Consumer.cs` | Hands `ArtifactProcessRequest` to `ProcessArtifact`, then replies with the artifact it passed in; answers previews by running `ProcessArtifact` on an unsaved artifact with the request's `config` |
| `I<Name>.cs` | `Task<Artifact> ProcessArtifact(Artifact artifact)` |
| `<Name>.cs` | A stub with a `RestClient` |

The consumer replies with the artifact it passed in, not the one `ProcessArtifact` returns,
so change the artifact in place. No Dockerfile, appsettings or launch profile is generated.

## Adding a processor

1. **Install the template** from the repository root:
   `dotnet new install ./Templates/ProcessorTemplate`.
2. **Generate the project**:
   `dotnet new backpack-processor -n Go -o Processor.Go --ENDPOINT go --BASE_URL https://proxy.golang.org`.
   Always pass `-o`; without it the template creates a nested `Go/` directory, which breaks
   the `..\Core.*` project references.
3. **Implement `ProcessArtifact`.** The preview reuses it.
   - Add versions and their files with `ArtifactVersion.AddFile(name, uri, folder)`. The
     URI's scheme picks the collector, and an empty folder stores the file under the
     processor ID.
   - Add direct dependencies with `artifact.AddDependency(id, processor)`; the gateway
     handles the recursion.
   - Throw `ArtifactTimeoutException` (no answer in time), `ArtifactUpstreamException`
     (network, 5xx) or `ArtifactRateLimitedException` (429) for problems that may pass,
     which are retried, and `ArtifactMetadataException` for answers that won't change. Any
     other exception isn't retried either.
4. **Add the project to `Backpack.sln`.** `dotnet sln add` from recent SDKs rewrites every
   project's entry (adding x64 and x86 configurations), so you may prefer to add the three
   entries by hand: the project, its four build configurations, and its place in the
   `Processors` folder.
5. **Add a Dockerfile.** Start from Processor.Galaxy's, which copies the Core.Infrastructure
   and Core.Services project files the references need, and add the project to the matrix
   in `.github/workflows/build-and-publish.yml`.
6. **Define the processor** (as an administrator), with `_id` equal to `ENDPOINT`: on the
   GUI's Processors page, or with `POST /api/processor` followed by
   `POST /api/processor/update`, or in the `backpack-processors` collection as
   `Compose/mongo-init.js` does. See
   [Processor definitions](../../docs/Configuration.md#processor-definitions).
