# Collector.Git

Mirrors Git repositories over HTTPS and uploads a Git bundle of each mirror to S3, from
which the repository can be cloned or updated on the other side. Repositories reach it as
direct-collect artifacts of the `git` processor.

| | |
| :--- | :--- |
| Queue | `collector-git`, 10 requests at a time |
| Locations | `git://<host>[:port]/<path>`, e.g. `git://github.com/owner/repo` (a `.git` suffix is optional) |
| Stores | S3, at `git/<host>/<path>`: one bundle of all refs, replaced on every run |
| Downloads | Always: every request fetches and uploads a new bundle |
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
3. `git bundle create <bundle> --all`, then the bundle is uploaded, its delta link written,
   and the local bundle deleted.

```text
git://github.com/linus-berg/backpack.git
local mirror  /data/git/github.com/linus-berg/backpack
bundle        git/github.com/linus-berg/backpack
delta link    delta/git/2026_10_31/github.com/linus-berg/backpack
```

The request's `module` and `force` are ignored. A new bundle and delta link are written on
every successful run, even when nothing changed upstream.

## Settings

| Variable | Default | Meaning |
| :--- | :--- | :--- |
| `BP_COLLECTOR_DIRECTORY` | `/data/` | Mirrors and bundles live under `<dir>/git/`. Give it a persistent volume, or every restart clones every repository again. |
| `BP_CREDENTIALS_FILE` | unset | Credentials for private repositories; see below |
| `HTTPS_PROXY` | unset | Written to Git's global config as `http.proxy` when the first request is handled |

The image installs Debian's `git`; credentials need Git 2.31 or later.

## Failures

| Situation | Result |
| :--- | :--- |
| Clone or fetch fails (network, authentication, unknown repository, the 120-minute limit) | Git's output is logged as a warning, followed by a hint (see [Troubleshooting](#troubleshooting)); nothing is uploaded and nothing retries it until the next re-track or validation |
| `git bundle create` fails, e.g. on an empty repository | Warning; nothing is uploaded |
| S3 failing | Redelivered every 15 minutes for a day; each redelivery fetches and bundles again |

RabbitMQ redelivers a message that isn't finished within its `consumer_timeout`
(30 minutes by default), which is shorter than the 120-minute Git limit: raise it if you
mirror repositories that take longer to clone.

## Using the bundles

Each bundle contains every ref of the mirror, so each one is complete on its own and
replaces the previous bundle at the same key. The object has no file extension and is named
after the repository. [Backpack.GitUnpack](../Backpack.GitUnpack/README.md) applies bundles
automatically. By hand:

```console
# First bundle: clone a bare mirror from it. The bundle's path becomes the
# mirror's remote, so later bundles must be put at the same path.
cp <bundle> /incoming/github.com/linus-berg/backpack
git clone --mirror /incoming/github.com/linus-berg/backpack /srv/git/github.com/linus-berg/backpack
git -C /srv/git/github.com/linus-berg/backpack update-server-info   # if serving over HTTP
```

```console
# Later bundles: replace the file at the same path, then fetch from it.
cp <new bundle> /incoming/github.com/linus-berg/backpack
git -C /srv/git/github.com/linus-berg/backpack bundle verify /incoming/github.com/linus-berg/backpack
git -C /srv/git/github.com/linus-berg/backpack remote update --prune   # --prune drops deleted branches and tags
git -C /srv/git/github.com/linus-berg/backpack update-server-info      # if serving over HTTP
```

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
- A failed upload leaves the local bundle on disk until the next run of that repository.
