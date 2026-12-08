# Processor.Github.Releases

Mirrors selected assets of a GitHub repository's releases, and optionally their source
tarballs. Each release that is neither a draft nor a prerelease becomes a version.

| | |
| :--- | :--- |
| Processor ID | `github-releases` |
| Artifact ID | The repository, `<owner>/<repo>`: `cli/cli` |
| Settings | `files` (required) and `include_source` per artifact; optional `GITHUB_API_KEY` |
| Files | The matching assets of each release, collected by Collector.Http |
| Dependencies | None |
| Image | `ghcr.io/linus-berg/backpack/processor/github-releases` |

Queues, previews, shared settings and retries work the same for every processor; see
[What every processor has in common](../docs/ServiceInventory.md#what-every-processor-has-in-common).
The Compose seed data has no `github-releases` definition; add one before using it.

## Settings

| `artifact.config` key | Required | Meaning |
| :--- | :--- | :--- |
| `files` | yes | `;`-separated .NET regular expressions, matched against asset names. They aren't anchored unless you add `^`/`$`, and an asset is included if any of them matches. An empty element matches everything, so a trailing `;` selects every asset. |
| `include_source` | no | `true` (any case) adds the release's source tarball as `source_tar`. |

There are no defaults: without `files`, processing fails. A processor definition that
offers both in the GUI's add form:

```json
{
  "_id": "github-releases",
  "config": {
    "files": { "key": "files", "type": "string", "name": "Asset name regexes, separated by ;", "placeholder": "^gh_.*_linux_amd64\\.tar\\.gz$" },
    "include_source": { "key": "include_source", "type": "string", "name": "Include source tarball (true/false)", "placeholder": "false" }
  },
  "direct_collect": false
}
```

`GITHUB_API_KEY` is a GitHub token for listing releases; without it GitHub allows 60
requests an hour. Collector.Http doesn't use it for the downloads. See
[Library.Github](../Library.Github/README.md).

## How it works

Library.Github lists the releases, newest first, without drafts and prereleases, and stops
after about 100. Releases are listed before `files` is read, so a missing `files` key
still costs the GitHub requests.

- **Versions**: each release's `tag_name`. A tag already on the artifact keeps the files
  it was stored with, so changing `files` only affects new releases. A release with no
  matching asset is still added, with no files.
- **Files**: each matching asset, named after the last segment of its URL:

  ```text
  https://github.com/cli/cli/releases/download/v2.40.0/gh_2.40.0_linux_amd64.tar.gz
  → github-releases/github.com/cli/cli/releases/download/v2.40.0/gh_2.40.0_linux_amd64.tar.gz
  ```
- **Source tarball**: `source_tar` is `https://api.github.com/repos/<repo>/tarball/<tag>`,
  stored as `github-releases/api.github.com/repos/cli/cli/tarball/v2.40.0`, without a
  file extension.

The preview uses the request's config, so `files` has to be filled in.

## Failures

Nothing here is retried:

| Problem | Result |
| :--- | :--- |
| GitHub API errors: unknown repository, rate limit, network | Not retried |
| An invalid regular expression in `files` | Not retried |
| No `files` key | Not retried (`The given key 'files' was not present in the dictionary.`) |
