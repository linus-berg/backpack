<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="images/backpack-logo-dark.svg">
    <img src="images/backpack-logo.svg" alt="Backpack logo" width="160">
  </picture>
</p>

<p align="center">
  <a href="https://github.com/linus-berg/backpack/actions/workflows/build-and-publish.yml"><img src="https://github.com/linus-berg/backpack/actions/workflows/build-and-publish.yml/badge.svg?branch=master" alt="Build and Publish"></a>
  <a href="https://github.com/linus-berg/backpack/actions/workflows/codeql.yml"><img src="https://github.com/linus-berg/backpack/actions/workflows/codeql.yml/badge.svg?branch=master" alt="CodeQL"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/linus-berg/backpack" alt="MIT License"></a>
</p>

# Backpack

Backpack mirrors software from the internet into S3-compatible storage, so you can carry it
into a network that has none. You name what you need (an npm package, a container image, an
Ansible collection, a Git repository) and Backpack fetches every version of it and of
everything it depends on, keeps checking for new releases, and records what it added each
day, so each trip across the air gap only carries what's new.

Your security team unplugged the internet; your developers kept typing `npm install`
anyway. Backpack is the hoarder that keeps both of them happy.

Backpack collects; it doesn't serve. On the other side of the air gap you load the files
into whatever serves your developers: a registry, a package proxy, a Git server.

## What it can mirror

| Ecosystem | Processor | Artifact ID example | What is collected |
|-----------|-----------|---------------------|-------------------|
| npm | `npm` | `express`, `@types/node` | Every version's tarball, and its dependencies |
| NuGet | `nuget` | `Newtonsoft.Json` | Every listed version's `.nupkg`, and its dependencies |
| PyPI | `pypi` | `requests` | Every version's wheels and source archives, and its dependencies |
| Ansible Galaxy | `galaxy` | `community.general` | Every version's collection tarball, and its dependencies |
| Terraform | `terraform` | `hashicorp/aws` | Every version of a provider, for linux/amd64 |
| Helm (Artifact Hub) | `helm` | `bitnami/nginx` | Every chart version, the images it declares, and its dependencies |
| Container images | `container` | `nginx`, `ghcr.io/owner/image` | Every tag, copied into your registry |
| Image lists in GitHub releases | `rancher` | `rancher/rancher` | Every image a release lists, copied into your registry |
| GitHub releases | `github-releases` | `cli/cli` | The release assets you select |
| Hugging Face | `huggingface` | `openai-community/gpt2` | Every file of a model's current commit |
| JetBrains IDEs | `jetbrains-ide` | `IIU` | Every release's Linux download |
| JetBrains plugins | `jetbrains-plugins` | `7724` | Every build on the channels you choose |
| Git repositories | `git` (direct collect) | `git://github.com/owner/repo` | Git bundles: the whole repository first, then what changed |
| Single files and images | `direct` (direct collect) | `https://example.com/tool.tar.gz`, `docker-archive://docker.io/library/alpine:3.18` | The file, or the image with every platform as an OCI archive |

A **filter** on an artifact (a regular expression or a semver range) limits which of its
versions are collected. Its dependencies are still collected in full. Each processor's
README describes exactly what it reports; the [Service Inventory](docs/ServiceInventory.md)
lists them all.

## How it works

```mermaid
flowchart LR
    U([You, or a schedule]) --> API[Integration.API]
    API --> GW[Core.Gateway]
    GW <--> P["Processor<br/>npm, pypi, ..."]
    GW --> R[Collector.Router]
    R --> C["Collectors<br/>http, git, ..."]
    C --> S3[(S3 bucket)]
    P -. metadata .-> UP[(Upstream registries)]
    C -. downloads .-> UP
```

1. You add an artifact in the [GUI](https://github.com/linus-berg/backpack-gui) or through
   the API.
2. The ecosystem's **processor** asks the upstream registry for every version, the URL of
   every file, and the direct dependencies.
3. **Core.Gateway** stores what changed in MongoDB, sends the files to **Collector.Router**,
   and sends each dependency to its processor in turn, until the whole tree is known.
4. The router applies the artifact's filter and hands each file to the **collector** for
   its URL scheme, which downloads it unless it's already in the bucket.
5. **Tracker.Scheduler** re-tracks ecosystems on a schedule to pick up new releases.

The services talk only through RabbitMQ, so each ecosystem and each download protocol is
its own small service that you deploy only if you need it.
[Architecture](docs/ArchitectureDiagrams.md) has the details.

## Getting files across the air gap

Files are stored under keys that mirror their source URL, grouped by ecosystem:

```text
https://registry.npmjs.org/express/-/express-4.18.2.tgz
→ npm/registry.npmjs.org/express/express-4.18.2.tgz
```

Most newly collected files also get a small **delta link** under
`delta/<ecosystem>/<yyyy_MM_dd>/`, pointing at its key. To transfer incrementally, list the
delta folders of the days since your last transfer and copy the files they point to.
[Storage](STORAGE.md) describes the layout, the collectors with their own formats (Git
bundles, OCI image archives) and how to use the files on the other side.

## Getting started

- **Try it**: [`example/`](example/README.md) runs a complete stack on one machine with
  Docker Compose.
- **Develop**: start the infrastructure from [`Compose/`](Compose/README.md) and run the
  services from your IDE; see [Development Setup](docs/DevelopmentSetup.md).
- **Deploy**: Kubernetes with the [Helm chart](https://github.com/linus-berg/helm-charts);
  see the [Deployment Guide](docs/DeploymentGuide.md).

## Documentation

| | |
|---|---|
| [Architecture](docs/ArchitectureDiagrams.md) | The services, the queues between them, and what happens to an artifact |
| [Service Inventory](docs/ServiceInventory.md) | Every processor and collector, and what they have in common |
| [Storage](STORAGE.md) | Object keys, delta links, and using the files after a transfer |
| [Deployment Guide](docs/DeploymentGuide.md) | Infrastructure, images, Helm, sign-in, health checks, security |
| [Configuration](docs/Configuration.md) | Every environment variable, processor definitions and schedules |
| [Development Setup](docs/DevelopmentSetup.md) | A local stack for working on Backpack |
| [Troubleshooting](docs/Troubleshooting.md) | Following an artifact through the system, and common problems |
| [Processor Development](docs/ProcessorDevelopment.md) | Adding an ecosystem in .NET |
| [Raw Integration](docs/RawIntegration.md) | Processors and collectors in other languages |
| [Type Reference](docs/TypeReference.md) | Artifacts, messages and stored documents |
| [Glossary](docs/Glossary.md) | The terms used in the code and these documents |
| [Integration.API](Integration.API/README.md) | REST endpoints, roles and API keys |

Every service also has a README in its directory.

## Requirements

| Component | Notes |
|-----------|-------|
| RabbitMQ | With the management and delayed-message-exchange plugins; the `masstransit/rabbitmq` image has both |
| MongoDB 4.4 or newer | Artifacts, processor definitions, schedules, jobs, events |
| Redis | Short-lived state while an artifact's dependencies are followed |
| S3-compatible storage | MinIO, SeaweedFS, Ceph, AWS S3, ... |
| An OIDC provider | Keycloak or any provider that can put roles in the token |
| A container registry | Only to mirror images with `container` or `rancher` |

The services are .NET 8, one container image each, using MassTransit on RabbitMQ, and
export OpenTelemetry traces, metrics and logs over OTLP.
