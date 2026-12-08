# Processor.Jetbrains.IDE

Mirrors the Linux downloads of JetBrains IDE releases, from JetBrains' product data
service.

| | |
| :--- | :--- |
| Processor ID | `jetbrains-ide` |
| Artifact ID | A JetBrains product code: `IIU` (IntelliJ IDEA Ultimate), `IIC`, `PCP`, `GO`, `WS` |
| Settings | None |
| Files | `linux`, one per release, collected by Collector.Http |
| Dependencies | None |
| Image | `ghcr.io/linus-berg/backpack/processor/jetbrains-ide` |

Queues, previews, shared settings and retries work the same for every processor; see
[What every processor has in common](../docs/ServiceInventory.md#what-every-processor-has-in-common).

## How it works

One request,
`GET https://data.services.jetbrains.com/products?code=<id>&release.type=release`, so EAP
and RC builds are not included. If it returns more than one product, the first is used.

- **Versions**: every release that has a `linux` download, e.g. `2024.1.4`.
- **Files**: `linux`, the release's `downloads.linux.link`:

  ```text
  https://download.jetbrains.com/idea/ideaIU-2024.1.4.tar.gz
  → jetbrains-ide/download.jetbrains.com/idea/ideaIU-2024.1.4.tar.gz
  ```

Other downloads (`linuxARM64`, `windows`, `mac`) and checksum links are not collected. No
credentials are used.

## Failures

| Problem | Result |
| :--- | :--- |
| The service doesn't answer in time | Retried |
| Anything else: network errors, 5xx, 429, an unknown product code | Not retried (`<id> metadata error!`) |
