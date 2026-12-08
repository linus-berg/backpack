# Backpack documentation

New to Backpack? Start with the [main README](../README.md), then
[Architecture](ArchitectureDiagrams.md).

## Understanding Backpack

- [Architecture](ArchitectureDiagrams.md): the services, the queues between them, and what
  happens to an artifact.
- [Service Inventory](ServiceInventory.md): every processor and collector, and what all
  processors and all collectors have in common.
- [Storage](../STORAGE.md): object keys, delta links, and using the files after a transfer.
- [Glossary](Glossary.md): the terms used in the code and these documents.
- [Type Reference](TypeReference.md): artifacts, messages and stored documents.

## Running Backpack

- [Deployment Guide](DeploymentGuide.md): infrastructure, images, Helm and Compose,
  sign-in, health checks, security notes.
- [Configuration](Configuration.md): every environment variable, processor definitions and
  schedules.
- [Troubleshooting](Troubleshooting.md): following an artifact through the system, and
  common problems.
- [Example stack](../example/README.md): a single-machine Compose deployment for evaluation.

## Developing Backpack

- [Development Setup](DevelopmentSetup.md): a local stack for working on Backpack.
- [Processor Development](ProcessorDevelopment.md): adding an ecosystem with the .NET
  template.
- [Raw Integration](RawIntegration.md): processors and collectors in other languages.

Every service also has a README in its directory with its settings and behaviour in detail,
for example [Collector.Git](../Collector.Git/README.md). The API's endpoints are in
[Integration.API](../Integration.API/README.md).
