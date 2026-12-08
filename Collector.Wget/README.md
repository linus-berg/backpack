# Collector.Wget

Mirrors a website with a built-in crawler (AngleSharp parses the HTML; no `wget` binary is
involved), rewrites links between the downloaded files to relative paths, and stores the
files in S3 under `wget/`.

> [!WARNING]
> **It mirrors nothing through normal routing.** Collectors are picked by URL scheme, so
> only `wget://` locations reach this queue, but the crawler only fetches `http` and
> `https` URLs: a `wget://` location is skipped at once and logged as a mirror of 0
> resources. The crawler only does real work for messages put on `collector-wget` by hand
> with an `http(s)://` URL. (Backpack.Tester's `WebMirrorTest` calls the crawler directly,
> without a message.)

| | |
| :--- | :--- |
| Queue | `collector-wget`, 10 requests at a time |
| Stores | S3, at `wget/<host>/<path>` |
| Downloads | Always: every request downloads and overwrites everything |
| Delta links | None |
| Image | `ghcr.io/linus-berg/backpack/collector/wget` |

## How a crawl works

For a start URL such as `https://example.com/docs/`:

1. **Scope**: the same host (any scheme or port), and paths under the start URL's
   directory, its path up to the last `/`. `https://example.com/docs`, without the trailing
   slash, therefore covers the whole host.
2. Each URL is fetched once (fragment ignored, query kept, compared ignoring case) with
   `User-Agent: Backpack/1.0`, at most 10 redirects, compressed transfer, and 60 seconds
   for the headers. At most 8 requests run at a time, and the crawl stops at depth 50.
3. HTML and CSS up to 10 MB, or of unknown size, are kept in memory. HTML means a
   `text/html` or `application/xhtml+xml` content type, or a URL ending in `.html`, `.htm`,
   `.xhtml`, `.asp`, `.aspx`, `.php`, `.jsp`, `.shtml` or no extension; CSS means
   `text/css` or `.css`. Links are taken from `a[href]`, `link[href]`, `script[src]`,
   `img[src|srcset]`, `source[src|srcset]`, `video[src|poster]`, `audio[src]`,
   `embed[src]`, `object[data]`, `iframe[src]`, `style` attributes, `<style>` blocks, and
   CSS `url()` and `@import`. Links in scope are crawled.
4. Everything else is uploaded while the crawl runs.
5. When the crawl is done, links to downloaded URLs are rewritten to relative paths
   (quoted `href`, `src`, `action`, `poster`, `data` and `srcset`, and CSS `url()`), and
   the HTML and CSS are uploaded.

`module` and `force` are ignored, and `robots.txt` isn't read.

## Storage layout

`wget/<host>/<path>`: the path is percent-decoded, a path ending in `/` gets `index.html`,
HTML without an HTML extension gets `.html`, a query is folded into the file name (`?` and
`&` become `@`, `=` becomes `_`), and `<>:"|?*` become `_`.

```text
https://example.com/docs/                      → wget/example.com/docs/index.html
https://example.com/docs/guide   (text/html)   → wget/example.com/docs/guide.html
https://example.com/docs/search?q=a&p=2        → wget/example.com/docs/search@q_a@p_2.html
https://example.com/docs/img/logo.png          → wget/example.com/docs/img/logo.png
```

It has no settings of its own; proxies follow the .NET defaults.

## Failures

In every case the message completes normally; nothing is retried.

| Situation | Result |
| :--- | :--- |
| HTTP errors, timeouts or connection failures for a URL | Warning; the URL is skipped |
| A file fails to upload during the crawl | Warning; the crawl goes on, but pages still link to it |
| Reading an HTML or CSS body fails | The whole crawl ends before the rewrite, so no HTML or CSS is stored |
| An HTML or CSS upload still fails after the storage retries | The remaining uploads stop and the mirror is logged as failed |

## Limitations

- A page keeps its request slot until every page it links to has been crawled. Once 8
  pages wait like this, nothing can start and the crawl hangs until the 180-minute consume
  timeout cancels it; HTML and CSS are only uploaded at the end, so a cancelled crawl
  stores only the other files.
- URLs without an extension are treated as HTML even when they aren't: a download such as
  `/download/latest` is held in memory (with no size limit if the server sends no
  `Content-Length`) and stored with `.html` appended.
- All HTML and CSS stays in memory until the crawl ends, and pages are re-encoded as UTF-8
  whatever their declared charset.
- Images, CSS or scripts on other hosts or outside the start directory aren't downloaded,
  and links to them are left as they are.
- Links built by JavaScript aren't found, and once headers have arrived a download has no
  time limit.
