# Processor.Terraform

Mirrors Terraform provider builds for linux/amd64 from the public Terraform Registry:
the provider zip, its checksums and their signature, for every version. Providers only;
modules are not supported.

| | |
| :--- | :--- |
| Processor ID | `terraform` |
| Artifact ID | The provider address, `<namespace>/<type>`: `hashicorp/aws` |
| Settings | None |
| Files | `provider_zip`, `provider_sha` and `provider_sig` per version, collected by Collector.Http |
| Dependencies | None |
| Image | `ghcr.io/linus-berg/backpack/processor/terraform` |

Queues, previews, shared settings and retries work the same for every processor; see
[What every processor has in common](../docs/ServiceInventory.md#what-every-processor-has-in-common).
The Compose seed data has no `terraform` definition; add one before using it.

## How it works

1. `GET https://registry.terraform.io/v1/providers/<id>/versions` lists the versions.
2. For each version the artifact doesn't have yet,
   `GET https://registry.terraform.io/v1/providers/<id>/<version>/download/linux/amd64`
   gives three URLs, which become the version's files:

| File | Field |
| :--- | :--- |
| `provider_zip` | `download_url` |
| `provider_sha` | `shasums_url` |
| `provider_sig` | `shasums_signature_url` |

```text
https://releases.hashicorp.com/terraform-provider-aws/5.31.0/terraform-provider-aws_5.31.0_linux_amd64.zip
→ terraform/releases.hashicorp.com/terraform-provider-aws/5.31.0/terraform-provider-aws_5.31.0_linux_amd64.zip
```

The response's `signing_keys` are ignored, and no provider-mirror metadata (`index.json`,
`<version>.json`) is written. No credentials are used. A preview makes one download
request per version.

## Failures

| Problem | Result |
| :--- | :--- |
| The registry doesn't answer in time | Retried |
| Anything else | Not retried |

All versions are handled in one message. If any version has no linux/amd64 build, its
download request fails, the whole message fails, and no new version of the provider is
recorded.
