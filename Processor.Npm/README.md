# Processor.Npm

Mirrors npm packages from the public registry: the tarball of every published version,
and the packages each version depends on.

| | |
| :--- | :--- |
| Processor ID | `npm` |
| Artifact ID | The package name, with its scope if it has one: `express`, `@types/node` |
| Settings | None |
| Files | `tarball`, one per version, collected by Collector.Http |
| Dependencies | `dependencies` and `peerDependencies` of each version |
| Image | `ghcr.io/linus-berg/backpack/processor/npm` |

Queues, previews, shared settings and retries work the same for every processor; see
[What every processor has in common](../docs/ServiceInventory.md#what-every-processor-has-in-common).

## How it works

One request per artifact, `GET https://registry.npmjs.org/<id>/`, returns the whole
package document.

- **Versions**: every key of `versions` the artifact doesn't have yet, pre-releases
  included. Dist-tags are ignored.
- **Files**: `tarball`, the version's `dist.tarball`. The module is `npm`, and the `/-/`
  in npm's URLs is dropped from the key:

  ```text
  https://registry.npmjs.org/express/-/express-4.18.2.tgz
  → npm/registry.npmjs.org/express/express-4.18.2.tgz
  ```
- **Dependencies**: the names in `dependencies` and `peerDependencies` of each new version.
  Version ranges are ignored, because every version of a dependency is collected.
  `devDependencies` and `optionalDependencies` are not followed.

No registry credentials are used.

## Failures

| Problem | Result |
| :--- | :--- |
| The registry doesn't answer in time | Retried |
| Anything else, including 404 for a package that doesn't exist | Not retried; the stored artifact stays as it was |
