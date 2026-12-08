# Processor.Pypi

Mirrors Python packages from PyPI: every distribution file (wheels and source archives)
of every version, and the packages each version requires.

| | |
| :--- | :--- |
| Processor ID | `pypi` |
| Artifact ID | The project name as on PyPI: `requests` |
| Settings | None |
| Files | Each distribution file of a version, collected by Collector.Http |
| Dependencies | `requires_dist` of each version |
| Image | `ghcr.io/linus-berg/backpack/processor/pypi` |

Queues, previews, shared settings and retries work the same for every processor; see
[What every processor has in common](../docs/ServiceInventory.md#what-every-processor-has-in-common).
Unlike the others, this processor exports no telemetry: `BP_OTEL_HOST` has no effect.

## How it works

1. `GET https://pypi.org/pypi/<id>/json` lists every release and its files.
2. For each version the artifact doesn't have yet,
   `GET https://pypi.org/pypi/<id>/<version>/json` reads its `requires_dist`.

- **Files**: every file of the release except yanked files, `bdist_wininst` installers and
  files whose name contains `macos` (all macOS wheels). A version with no file left is not
  reported. Each file is named after its filename:

  ```text
  https://files.pythonhosted.org/packages/<xx>/<yy>/<hash>/requests-2.31.0-py3-none-any.whl
  → pypi/files.pythonhosted.org/packages/<xx>/<yy>/<hash>/requests-2.31.0-py3-none-any.whl
  ```
- **Versions**: the release keys, PEP 440 strings such as `2.31.0` or `2.0.0rc1`.
  Pre-releases are included.
- **Dependencies**: the name in every `requires_dist` entry, up to the first space or any
  of `(;<>=!~`. Environment markers and extras are not evaluated, so Windows-only and
  `extra == "..."` requirements are followed too.

## Preview

A preview makes one metadata request per version, so previewing a package with a long
history is slow.

## Failures

| Problem | Result |
| :--- | :--- |
| PyPI doesn't answer in time | Retried |
| Anything else on the project request, including 404 for an unknown project | Not retried |
| A per-version request fails | The version is added without its dependencies, and they are never picked up, because known versions are skipped on later runs |

## Limitations

- Names are not normalised: `Django` and `django` are two artifacts.
- `[` doesn't end a name, so `urllib3[socks]>=1.26` becomes the dependency
  `urllib3[socks]`, which PyPI doesn't know.
