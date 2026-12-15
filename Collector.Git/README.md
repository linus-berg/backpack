# Collector.Git

Mirrors Git repositories over HTTPS and uploads Git bundles of what changed in each mirror
to S3, from which [Backpack.GitUnpack](../Backpack.GitUnpack/README.md) keeps mirrors up to
date on the other side. Repositories reach it as direct-collect artifacts of the `git`
processor.

| | |
| :--- | :--- |
| Queue | `collector-git`, 10 requests at a time |
| Locations | `git://<host>[:port]/<path>`, e.g. `git://github.com/owner/repo` (a `.git` suffix is optional) |
| Stores | S3, at `git/<host>/<path>@<id>`: a new bundle on every run with something to send, the first one in full |
| Downloads | Always fetches; uploads a bundle when the repository changed within the [bundle window](#the-bundle-window), and a full one on Force collect |
| Delta links | Yes, for every uploaded bundle |
| Image | `ghcr.io/linus-berg/backpack/collector/git` |

The S3 settings, retries and other behaviour shared by every collector are described under
[What every collector has in common](../docs/ServiceInventory.md#what-every-collector-has-in-common).

## How a request is handled

1. The repository is fetched from `https://<host>[:port]/<path>`. An explicit port other
   than 9418 is kept for the fetch.
2. The first time, `git clone --mirror` into `<BP_COLLECTOR_DIRECTORY>/git/<host>/<path>`;
   after that, `git remote update --prune` in that mirror. Requests for the same repository
   run one at a time within a process, and stale `*.lock` and `tmp_*` files are removed
   first. A clone or fetch may take at most 120 minutes.
3. The mirror's refs are compared with what earlier bundles sent (see [Bundles](#bundles)).
   If there is something to send, `git bundle create`; the bundle is uploaded, its delta
   link written, and the local bundle deleted.

```text
git://github.com/linus-berg/backpack.git
local mirror  /data/git/github.com/linus-berg/backpack
bundle        git/github.com/linus-berg/backpack@20261215T120000123Z
delta link    delta/git/2026_12_15/github.com/linus-berg/backpack@20261215T120000123Z
```

The request's `module` is ignored. `force` (Force collect) makes the bundle a full one.

## Bundles

A repository's bundles are named `<repository>@<id>`. The ID is the UTC time the bundle was
made, to the millisecond, so the bundles of a repository sort in the order they were made.

- The **first bundle** of a mirror, and every bundle of a Force collect, is **full**: it
  holds every object, and a new mirror can be made from it.
- **Later bundles** hold only the objects of the refs that changed, minus what the other
  side already has. A mirror on the other side can apply one once it has applied an
  earlier bundle the new one builds on (see the next section).
- Every bundle has a **manifest**: the complete list of the mirror's refs and what HEAD
  points at, stored as the blob that the bundle's ref `refs/backpack/bundle-manifest` points
  at. The bundle's own ref list only names refs whose commits it carries, so the manifest
  is what tells the other side about deleted refs, refs moved back, and new branches and
  tags on commits it already has. Backpack.GitUnpack gives its mirror exactly the manifest's
  refs.

The manifests of uploaded bundles are kept in `<mirror>/backpack-bundles/`, from the start
of the bundle window on. A bundle counts as uploaded once it and its delta link are stored;
one that wasn't is covered by the next. Deleting the mirror deletes that record too, so the
next bundle is full.

### The bundle window

Each bundle is made against the newest state uploaded at least `BP_GIT_BUNDLE_WINDOW_DAYS`
(default 7) days earlier, not against the previous bundle (while no state is that old,
against the first bundle). So every bundle carries all the changes of the window, and any
one of them brings a mirror up to date that missed bundles for less than that: a bundle
lost or delayed on the way doesn't have to be sent again.

- A repository gets a bundle on every run until none of the bundles in the window could be
  missing anything, i.e. until it has been unchanged for a whole window. After that runs
  upload nothing.
- A bundle is the size of the window's changes. For libgit2 (7,300 refs) the changes of 6
  hours took 0.3 MB, of 1 day 0.8 MB, of 7 days 1.1 MB, and of 30 days 1.8 MB; a full
  bundle is 87 MB.
- With `0`, every bundle carries only the changes since the previous one, and a single lost
  bundle holds the repository up on the other side until it turns up.
- A mirror on the other side that missed bundles for longer than the window, or never got
  the first, full bundle, needs a Force collect.

## Settings

| Variable | Default | Meaning |
| :--- | :--- | :--- |
| `BP_COLLECTOR_DIRECTORY` | `/data/` | Mirrors and bundles live under `<dir>/git/`. Give it a persistent volume, or every restart clones every repository again and uploads it in full. |
| `BP_GIT_BUNDLE_WINDOW_DAYS` | `7` | How far back each bundle reaches, see [The bundle window](#the-bundle-window). A number of days from 0 to 3650, e.g. `0.5`; any other value stops the collector at startup. |
| `BP_CREDENTIALS_FILE` | unset | Credentials for private repositories; see below |
| `HTTPS_PROXY` | unset | Written to Git's global config as `http.proxy` when the first request is handled |

The image installs Debian's `git`; credentials need Git 2.31 or later.

## Failures

| Situation | Result |
| :--- | :--- |
| Clone or fetch fails (network, authentication, unknown repository, the 120-minute limit) | Git's output is logged as a warning, followed by a hint (see [Troubleshooting](#troubleshooting)); nothing is uploaded and nothing retries it until the next re-track or validation |
| `git bundle create` fails | Warning; nothing is uploaded, and the next run's bundle carries the same changes |
| S3 failing | Redelivered every 15 minutes for a day; each redelivery fetches and bundles again |
| The delta link can't be written | Error; the bundle stays in S3 without a link and doesn't count as uploaded, so the next bundle carries its changes |

RabbitMQ redelivers a message that isn't finished within its `consumer_timeout`
(30 minutes by default), which is shorter than the 120-minute Git limit: raise it if you
mirror repositories that take longer to clone.

## Using the bundles

[Backpack.GitUnpack](../Backpack.GitUnpack/README.md) applies them. Transfer every bundle
the delta links name; within the bundle window, losing some does no harm.

By hand, a full bundle can be cloned, and later bundles fetched:

```console
git clone --mirror <full bundle> /srv/git/github.com/linus-berg/backpack
git -C /srv/git/github.com/linus-berg/backpack fetch <later bundle> '+refs/*:refs/*'
git -C /srv/git/github.com/linus-berg/backpack update-ref -d refs/backpack/bundle-manifest
git -C /srv/git/github.com/linus-berg/backpack update-server-info   # if serving over HTTP
```

A fetch brings the refs the bundle carries, but not deletions, nor new refs on commits the
mirror already has: those are only in the manifest, which Backpack.GitUnpack applies.

## Private repositories (e.g. GitHub Enterprise)

Credentials are looked up by host and sent as an HTTP header for that host only. They are
never part of the artifact ID, the remote URL, the mirror's Git config, the command line or
the logs.

### 1. Create a token

Use a dedicated machine user (e.g. `backpack-mirror`) with **read** access to the
repositories you mirror, and create a personal access token for it:

- **Fine-grained token** (preferred): access to the repositories or organisation you
  mirror, with *Contents: Read-only* (Metadata is added automatically).
- **Classic token**, if your instance has no fine-grained tokens: the `repo` scope. Its
  effective access is limited to what the machine user can read.

Give the token an expiry date. If the organisation enforces SAML SSO, authorise the token
for it.

### 2. Configure the collector

Create a credentials file keyed by host (`host:port` if the instance runs on a
non-standard port):

```json
{
  "ghe.example.com": {
    "username": "backpack-mirror",
    "token_file": "/run/secrets/ghe-token"
  }
}
```

| Field | Meaning |
| :--- | :--- |
| `username` | The account that owns the token. Default `x-access-token`. |
| `token_file` | A file containing the token (recommended; mount it as a secret) |
| `token_env` | Or the name of an environment variable holding the token |
| `token` | Or the token itself; for local testing only |

Point `BP_CREDENTIALS_FILE` at it, and mount both files read-only into the Collector.Git
container only:

```shell
docker run \
  -e BP_CREDENTIALS_FILE=/run/secrets/backpack-credentials.json \
  -v ./secrets/backpack-credentials.json:/run/secrets/backpack-credentials.json:ro \
  -v ./secrets/ghe-token:/run/secrets/ghe-token:ro \
  ... ghcr.io/linus-berg/backpack/collector/git
```

On Kubernetes, put both files in a `Secret` and mount it as a volume (the Helm chart's
`credentials` value does this).

The token file is read on every fetch, so rotating the token only means replacing the file.
The credentials file is read once, when the first request is handled; changing it needs a
restart. A missing or malformed file doesn't stop the collector, but every request fails
with that error and is discarded, so check the log after deploying.

### 3. Add repositories

Add them to the `git` processor like public ones, e.g.
`git://ghe.example.com/my-org/my-repo`, or with a port,
`git://ghe.example.com:8443/my-org/my-repo`.

### Troubleshooting

When a fetch fails, the collector logs Git's output as a warning, then one of:

- *"Mirroring failed using the credentials configured for &lt;host&gt;"*: the token is
  wrong, expired, not SSO-authorised, or can't read that repository.
- *"Mirroring failed. If the repository is private, add credentials for &lt;host&gt;"*:
  there is no entry for the host in the credentials file.

Git never prompts for a password (`GIT_TERMINAL_PROMPT=0`), so a missing or rejected
credential fails at once instead of hanging.

## Limitations

- The port isn't part of the mirror path, the key or the delta link: the same path on two
  ports of one host shares a mirror and a key.
- What was uploaded is recorded with each mirror, on the replica's volume. Run one replica:
  with several, each one uploads its own full bundles and makes its bundles against its own
  uploads.
- With the image's Git (Debian 12, Git 2.39), the mirror's HEAD is set when it's cloned,
  and a later change of the default branch upstream doesn't reach it. Newer Git versions
  update it on every fetch. Bundles carry whatever HEAD the mirror has.
- Versions before incremental bundles uploaded a full bundle at `git/<host>/<path>`, without
  an ID, replaced on every run. Backpack.GitUnpack still applies those. After upgrading, the
  first run of each repository uploads a full bundle, since no earlier upload is recorded.
