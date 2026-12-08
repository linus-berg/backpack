# Processor.Jetbrains.Plugins

Mirrors plugin builds from the JetBrains Marketplace: every build on the chosen channels.

| | |
| :--- | :--- |
| Processor ID | `jetbrains-plugins` |
| Artifact ID | The numeric plugin id, optionally with the slug from its URL: `7724` or `7724-docker` (from `https://plugins.jetbrains.com/plugin/7724-docker`). Everything from the first `-` is dropped for the API call; the full string stays the artifact ID. |
| Settings | `channels` (per artifact, see below) |
| Files | `plugin`, one per build, collected by Collector.Http |
| Dependencies | None (plugin dependencies are not followed) |
| Image | `ghcr.io/linus-berg/backpack/processor/jetbrains-plugins` |

Queues, previews, shared settings and retries work the same for every processor; see
[What every processor has in common](../docs/ServiceInventory.md#what-every-processor-has-in-common).

## Settings

| `artifact.config` key | Default | Meaning |
| :--- | :--- | :--- |
| `channels` | `stable` | A comma-separated list such as `stable, eap`, or `all` for every channel the plugin has. Channel names are the plugin's own (`eap`, `nightly`, `dev`, ...); `stable` stands for the Marketplace's unnamed default channel. |

To offer it in the GUI's add form, give the processor definition a config field:

```json
{ "channels": { "key": "channels", "name": "Channels", "type": "string",
                "placeholder": "stable, eap, nightly or all", "default": "stable" } }
```

Pre-release channels can be large (GitHub Copilot has about 1,350 nightly builds, IdeaVim
about 1,000 on `dev`); narrow them with a version filter.

## How it works

For each channel, every page of
`GET https://plugins.jetbrains.com/api/plugins/<numeric id>/updates?channel=<channel>&size=100&page=<n>`
(60 second timeout per request). Pages hold at most 100 builds, newest first, and the
`Link` header names the next one; paging stops when there is none, or a page is empty or
holds nothing new. With `channels: all`, the channel list comes from
`GET /api/plugins/<id>/channels`. No IDE build is sent, so builds for every IDE version are
reported.

- **Versions**: each build's `version`. Some plugins publish the same version on several
  channels; the first channel's copy is kept, and `stable` always comes first.
- **Files**: `plugin`, `https://plugins.jetbrains.com/files/<file>`:

  ```text
  https://plugins.jetbrains.com/files/7724/<update id>/<name>.zip
  → jetbrains-plugins/plugins.jetbrains.com/files/7724/<update id>/<name>.zip
  ```

The log has one line per channel, e.g. `Plugin 7724, channel stable: 852 updates on 9
pages, 852 versions added`. The preview uses the request's config, so `channels` applies.
No credentials are used.

## Failures

A failure on any page fails the whole artifact, so a run never stores a partial list.

| Problem | Result |
| :--- | :--- |
| No answer in 60 seconds, no connection, 429 or 5xx | Retried |
| An unknown id (404), a non-numeric id (400), another 4xx, an unexpected answer | Not retried, with the Marketplace's message where it gives one |
| A channel the plugin doesn't have | No versions and no error; the log says `0 updates` |
| More than 100,000 builds on one channel | Not retried; no plugin comes close |
