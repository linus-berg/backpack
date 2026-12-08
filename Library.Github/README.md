# Library.Github

A minimal GitHub REST client, built on RestSharp, that lists a repository's releases. Used
by Processor.Github.Releases and Processor.Rancher. It has no caching, no retries and no
rate-limit handling.

## API

`IGithubClient.GetReleases(string repo)`, with `repo` as `<owner>/<repo>` (e.g. `cli/cli`),
returns `List<GithubRelease>`:

- It requests `GET https://api.github.com/repos/<repo>/releases?page=<n>&per_page=10`
  for `n = 1, 2, ...`.
- Drafts and prereleases are dropped.
- It stops at an empty page, or once it has kept 100 releases or more (a full last page
  can bring that to 109). GitHub lists the newest releases first, so older ones are never
  returned, and a repository with many prereleases needs more pages to get there.

| Model | Fields |
| :--- | :--- |
| `GithubRelease` | `tag_name`, `draft`, `prerelease`, `assets`, `tarball_url`; `GetReleaseFile(name)` gives the `browser_download_url` of the asset with exactly that name, or `""` |
| `GithubReleaseAsset` | `name`, `browser_download_url` |

## Authentication

`GITHUB_API_KEY` is read once, when the client is created. If it's set, every request
carries `Authorization: Bearer <token>`; public repositories need a token without scopes.
Otherwise requests are anonymous. GitHub allows 60 requests an hour per IP address
anonymously and 5,000 an hour with a token. Set it on both processor/github-releases and
processor/rancher.

## Errors

RestSharp throws on error answers and network failures (404 for an unknown repository,
403 or 429 when rate limited). The client writes the exception to stdout and rethrows it
unchanged. It isn't one of Backpack's transient exceptions, so the calling processor's
message fails at once and is not retried.
