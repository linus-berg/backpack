# Collector.Rsync

> [!WARNING]
> **Not usable as shipped.** CI doesn't build or publish it, and its image doesn't contain
> the `rsync-os` binary it runs.

Hands `rsync://` locations to an external `rsync-os` binary.

| | |
| :--- | :--- |
| Queue | `collector-rsync`, 10 requests at a time |
| Locations | `rsync://...` |
| Stores | Whatever `rsync-os` does; the collector itself writes nothing |
| Delta links | None |

## How a request is handled

The collector runs `rsync-os <location> rsync` (the second argument, which `RSync.cs`
calls the bucket, is fixed) and waits for it to exit. It ignores `module` and `force`,
checks nothing for existence and writes no delta links.

It doesn't use Collector.Kernel or read the `BP_S3_*` variables. `rsync-os` inherits the
service's environment, so any storage settings it needs have to be given in the form it
expects, and you have to add it to the image yourself.

## Failures

A non-zero exit or a missing binary is logged as a warning with `rsync-os`'s output, but
the request completes normally: nothing is retried. `rsync-os` runs without a time limit.
