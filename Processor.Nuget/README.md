# Processor.Nuget

Mirrors NuGet packages from nuget.org: the `.nupkg` of every listed version, and the
packages in its dependency groups. It uses the NuGet client SDK (NuGet.Protocol 7.9.0).

| | |
| :--- | :--- |
| Processor ID | `nuget` |
| Artifact ID | The package id: `Newtonsoft.Json` |
| Settings | None |
| Files | `nupkg`, one per version, collected by Collector.Http |
| Dependencies | The packages of every dependency group (all target frameworks) |
| Image | `ghcr.io/linus-berg/backpack/processor/nuget` |

Queues, previews, shared settings and retries work the same for every processor; see
[What every processor has in common](../docs/ServiceInventory.md#what-every-processor-has-in-common).

## How it works

The processor asks the V3 source `https://api.nuget.org/v3/index.json` for the package's
metadata (`GetMetadataAsync` with pre-releases, without unlisted versions).

- **Versions**: every listed version, pre-releases included, e.g. `13.0.3`. Unlisted
  versions are skipped.
- **Files**: `nupkg`. The URL is built rather than taken from the metadata, and is all
  lower case:

  ```text
  https://api.nuget.org/v3-flatcontainer/newtonsoft.json/13.0.3/newtonsoft.json.13.0.3.nupkg
  → nuget/api.nuget.org/v3-flatcontainer/newtonsoft.json/13.0.3/newtonsoft.json.13.0.3.nupkg
  ```
- **Dependencies**: the package ids of every dependency group of each new version. Version
  ranges are ignored.

The source is fixed to nuget.org, and no feed credentials are used. The SDK caches its
answers (by default for 30 minutes), so a version published shortly before a run may
only show up on a later one.

## Failures

| Problem | Result |
| :--- | :--- |
| A package that doesn't exist | No versions and no error: the SDK answers with an empty list |
| The SDK returns no result at all | Retried |
| HTTP and protocol errors from the SDK | Not retried |
| A version without dependency groups | Not retried (`No versions found!`) |

## Limitations

- Ids are compared case-sensitively, nuget.org's are not: `Newtonsoft.Json` and
  `newtonsoft.json` are two artifacts that store the same files.
