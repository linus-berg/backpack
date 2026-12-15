# Backpack.GitUnpack

A standalone tool for the receiving side of a transfer: it applies the Git bundles made by
[Collector.Git](../Collector.Git/README.md) to bare mirror repositories, then runs
`git update-server-info`, so any static web server can serve the mirrors ("dumb HTTP"). It
uses no RabbitMQ, MongoDB, Redis or S3, and serves nothing itself.

| | |
| :--- | :--- |
| Input | The `git/` prefix of the bucket, copied with its layout |
| Output | Bare mirrors, one per repository |
| Image | `ghcr.io/linus-berg/backpack/git-unpack` |

Collector.Git stores each bundle at `git/<host>/<owner path>/<repository>`, e.g.
`git/github.com/linus-berg/ATM.Npm`. Copy everything below `git/` into the input directory,
keeping that layout.

## Directories

```text
$GIT_BUNDLE_INPUT/github.com/linus-berg/ATM.Npm     a bundle waiting to be applied
$GIT_BUNDLE_REPOS/github.com/linus-berg/ATM.Npm/    the bare mirror; serve this over HTTP
$GIT_BUNDLE_ARCHIVE/github.com/linus-berg/ATM.Npm   the last bundle applied
$GIT_BUNDLE_ERROR/github.com/linus-berg/ATM.Npm     the last bundle that couldn't be applied
```

A bundle's directory, relative to the input directory, is the owner, and its file name is
the repository; both are used as they are for the mirror, archive and error paths.

## How it works

It runs a pass, waits 2 seconds, and repeats. Each pass lists every file under
`GIT_BUNDLE_INPUT` and handles them in parallel:

1. Files whose name starts with `__IGNORE__` are skipped.
2. If `<repos>/<owner>/<repository>` doesn't exist, `git clone --mirror <bundle> <repository>`
   in `<repos>/<owner>`.
3. Otherwise `git bundle verify <bundle>` in the mirror and, if that succeeds,
   `git remote update --prune`. Branches and tags that aren't in the bundle are deleted
   from the mirror, as Collector.Git deletes them from its own.
4. On success, `git update-server-info`, and the bundle moves to
   `<archive>/<owner>/<file name>`, replacing an earlier one.
5. On failure the error is logged and the bundle stays, to be tried again on the next pass.
   With `GIT_BUNDLE_ERROR` set, a bundle that fails 3 passes in a row without changing is
   moved to `<error>/<owner>/<file name>`, replacing an earlier one. A file that changes in
   between, such as a copy still in progress, starts the count again. To try a bundle
   again, move it back into the input directory.

## Settings

| Variable | Meaning |
| :--- | :--- |
| `GIT_BUNDLE_INPUT` | The directory scanned for bundles |
| `GIT_BUNDLE_REPOS` | The directory of the bare mirrors |
| `GIT_BUNDLE_ARCHIVE` | Where applied bundles are moved |
| `GIT_BUNDLE_ERROR` | Optional. Where bundles that can't be applied are moved; without it they stay in the input directory and are tried again on every pass |

All are absolute paths. The first three are required; without one the tool stops at
startup.

## Running

```shell
docker run \
  -e GIT_BUNDLE_INPUT=/git/input -e GIT_BUNDLE_REPOS=/git/repos -e GIT_BUNDLE_ARCHIVE=/git/archive \
  -e GIT_BUNDLE_ERROR=/git/error \
  -v ./input:/git/input -v ./repos:/git/repos -v ./archive:/git/archive -v ./error:/git/error \
  ghcr.io/linus-berg/backpack/git-unpack
```

Locally, `dotnet run --project Backpack.GitUnpack` needs `git` on the `PATH`; set the
variables yourself, since the launch profile's paths are machine-specific.

## Things to know

- A mirror's `origin` is the path of its first bundle, and `git remote update` fetches from
  that path: later bundles must arrive at the same path with the same name, and the input
  directory must stay mounted at the same place.
- A file directly in `GIT_BUNDLE_INPUT`, without an owner directory, makes the whole pass
  fail, so nothing is applied until it's removed.
- Failed attempts are counted in memory, so a restart starts every count again.
- Files aren't checked for being complete. Copy a bundle in under a name starting with
  `__IGNORE__` (or elsewhere) and rename it when the copy is done.
- All bundles of a repository have the same name, so only one can wait at a time. That is
  enough: Collector.Git's bundles contain the full history, so the newest one brings a
  mirror up to date.
