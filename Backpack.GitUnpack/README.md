# Backpack.GitUnpack

A standalone tool for the receiving side of a transfer: it applies the Git bundles made by
[Collector.Git](../Collector.Git/README.md) to bare mirror repositories, then runs
`git update-server-info`, so any static web server can serve the mirrors ("dumb HTTP"). It
uses no RabbitMQ, MongoDB, Redis or S3, and serves nothing itself.

| | |
| :--- | :--- |
| Input | The bundles under the `git/` prefix of the bucket, copied with their layout |
| Output | Bare mirrors, one per repository |
| Image | `ghcr.io/linus-berg/backpack/git-unpack` |

Collector.Git stores each bundle at `git/<host>/<owner path>/<repository>@<id>`, e.g.
`git/github.com/linus-berg/ATM.Npm@20261215T120000123Z`. Copy the bundles the delta links
name into the input directory, keeping the layout below `git/`.

## Directories

```text
$GIT_BUNDLE_INPUT/github.com/linus-berg/ATM.Npm@20261215T120000123Z    bundles waiting to be applied
$GIT_BUNDLE_REPOS/github.com/linus-berg/ATM.Npm/                        the bare mirror; serve this over HTTP
$GIT_BUNDLE_ARCHIVE/github.com/linus-berg/ATM.Npm@20261215T120000123Z  the last bundle applied
$GIT_BUNDLE_ERROR/github.com/linus-berg/ATM.Npm@20261214T060000000Z    bundles that couldn't be applied
```

A bundle's directory, relative to the input directory, is the owner, and its file name up to
the last `@` is the repository; both are used as they are for the mirror, archive and error
paths.

## How it works

It runs a pass, waits 2 seconds, and repeats. Each pass lists every file under
`GIT_BUNDLE_INPUT`, skips those whose name starts with `__IGNORE__`, and handles
repositories in parallel and the bundles of one repository one after the other.

Every bundle carries the whole state of its repository, and usually also what the bundles
before it carried (see [The bundle window](../Collector.Git/README.md#the-bundle-window)).
So the **newest** bundle of a repository is tried first; if it applies, the older ones are
deleted. Otherwise the bundles are applied **oldest first**, as far as they go, then the
newest is tried again.

Applying a bundle:

1. If the mirror already has the state of this bundle or a newer one (the mirror's
   `backpack.applied` config holds the ID of the last bundle applied), the bundle is deleted.
2. If there's no mirror yet, a full bundle creates one with `git init --bare`; a bundle with
   only the changes since an earlier one waits (see below).
3. The bundle is checked: the commits it builds on must be in the mirror, `git bundle
   verify` must pass, `git bundle unbundle` adds its objects, and every object the new refs
   need must then be there.
4. The mirror gets exactly the refs of the bundle's manifest: refs it doesn't list are
   deleted, then the others are created or moved, each step in one transaction; then HEAD is
   set.
5. `git update-server-info` and `git gc --auto`, and the bundle moves to
   `<archive>/<owner>/`, replacing the repository's previous one.

Nothing in the mirror changes until step 4, so a bundle that can't be applied leaves it as
it was:

- A bundle that needs **an earlier bundle** the mirror lacks waits in the input directory,
  logged once, until that bundle arrives, a newer bundle that covers it arrives, or a full
  bundle (Force collect) does. It isn't moved to the error directory.
- A bundle that **can't be applied** at all, such as a damaged or incomplete file, is logged
  and tried again on the next pass. With `GIT_BUNDLE_ERROR` set, a bundle that fails 3
  passes in a row without changing is moved to `<error>/<owner>/<file name>`. A file that
  changes in between, such as a copy still in progress, starts the count again. To try a
  bundle again, move it back into the input directory.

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

- A new mirror needs a full bundle: the first one Collector.Git uploaded for the
  repository, or one of a Force collect.
- Losing bundles in transfer does no harm as long as a later bundle of the repository
  arrives within Collector.Git's bundle window (7 days by default). After a longer gap the
  repository waits until a Force collect's full bundle arrives.
- Bundles from before incremental bundles, named after the repository alone, are full
  bundles. They are applied as the oldest bundle of their repository, and deleted once the
  mirror has applied a newer one. Mirrors made by earlier versions of this tool are updated
  as they are.
- Failed attempts and waiting bundles are tracked in memory, so a restart starts every
  count again and logs each waiting bundle once more.
- Files aren't checked for being complete. Copy a bundle in under a name starting with
  `__IGNORE__` (or elsewhere) and rename it when the copy is done.
- A file directly in `GIT_BUNDLE_INPUT`, without an owner directory, is ignored with a
  warning.
