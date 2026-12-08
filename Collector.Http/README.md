# Collector.Http

Downloads single files over HTTP or HTTPS into S3. It collects the files of most
processors (npm, NuGet, PyPI, Galaxy, Terraform, JetBrains, GitHub releases, Helm charts)
and direct-collect `https://` artifacts.

| | |
| :--- | :--- |
| Queues | `collector-http` and `collector-https`, 10 requests at a time each |
| Stores | S3, at `<module>/<host><path>`, or `<module>/<storage_path>` |
| Downloads | When nothing is stored at the key, or the request has `force` |
| Delta links | Yes, unless `BP_COLLECTOR_HTTP_DELTA` isn't `true` |
| Image | `ghcr.io/linus-berg/backpack/collector/http` |

The S3 settings, retries and other behaviour shared by every collector are described under
[What every collector has in common](../docs/ServiceInventory.md#what-every-collector-has-in-common).

## How a request is handled

1. The key is derived from the request's `module` and `location`:

   ```text
   https://registry.npmjs.org/@babel/core/-/core-7.0.0.tgz   (module npm)
   → npm/registry.npmjs.org/@babel/core/core-7.0.0.tgz
   ```

   The host is lower-cased and loses its port, the path is percent-decoded, the query
   string is dropped and `/-/` becomes `/` (see [Storage](../STORAGE.md#object-keys)).
   A request with a `storage_path` is stored at `<module>/<storage_path>` instead
   ([Storage path overrides](../STORAGE.md#storage-path-overrides)).
2. If an object exists at the key and the request isn't forced, nothing is downloaded. When
   the message is being handled again (a retry or redelivery), the delta link is written
   first, in case that is what failed before.
3. `GET <location>` with `User-Agent: Backpack/1.0`. Redirects are followed, except from
   HTTPS to HTTP.
4. The body goes to a temp file, then to the key, replacing what was there.
5. The collector checks that the object is in the bucket and writes its delta link,
   `delta/<module>/<yyyy_MM_dd>/<host><path>`. If either fails, the request is retried.

## Settings

| Variable | Default | Meaning |
| :--- | :--- | :--- |
| `BP_COLLECTOR_HTTP_DELTA` | `true` | Exactly `true` (case-sensitive) writes delta links |
| `BP_COLLECTOR_HTTP_MODE` | `lake` | Read, but has no effect |

Proxies follow the .NET defaults (`HTTP_PROXY`, `HTTPS_PROXY`, `NO_PROXY`).

## Failures

| Situation | Result |
| :--- | :--- |
| 404, 403, 410 and other 4xx; a redirect from HTTPS to HTTP | Warning (`Not collected: <url> answered 404 NotFound…`); not retried |
| A location that isn't a URL, or an invalid `storage_path` | Warning; not retried |
| 425 or 5xx; DNS, connection, TLS or proxy errors; a body that ends early | Retried |
| 408, or no response headers within 100 seconds | Retried |
| 429, or 503 with `Retry-After` | Retried later; the warning includes `Retry-After` |
| S3 failing, or the temp disk full | Retried for a day (see [storage failures](../docs/ServiceInventory.md#what-every-collector-has-in-common)) |

A request that fails its last retry is discarded. MassTransit logs every retry (`R-RETRY`)
and the final failure (`R-FAULT`) with the reason.

## Limitations

- Existence is checked by key only: a file that changes upstream under the same URL isn't
  downloaded again unless the request is forced, which routed requests never are.
- The query string and port aren't part of the key, so URLs that differ only in those
  share a key and only the first is stored.
- Once headers have arrived, the body has no time limit, but RabbitMQ redelivers a message
  that isn't finished within its `consumer_timeout` (30 minutes by default).
- Each download is buffered in full in the temp directory: allow for the largest file
  times up to 20 downloads at once.
