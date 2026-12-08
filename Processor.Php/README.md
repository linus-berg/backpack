# Processor.Php

> [!WARNING]
> **Not built or shipped.** The project isn't in `Backpack.sln` or the CI image build, has
> no processor definition in the Compose seed data, and has the bugs listed below. It is
> kept as a starting point for Composer support.

Meant to mirror Composer packages from Packagist: the dist archive of every tagged
release, and the packages each release requires.

| | |
| :--- | :--- |
| Processor ID | `php` (queue `processor-php` takes 4 messages at a time, the preview queue 10) |
| Artifact ID | `<vendor>/<package>`: `monolog/monolog` |
| Settings | None |
| Files | `zipball`, one per version, for Collector.Http |
| Dependencies | Intended: `require` and `require-dev`, without `php` |

## How it works

One request, `GET https://repo.packagist.org/p2/<id>.json` (Composer v2 metadata), which
holds tagged releases only; dev branches (`p2/<id>~dev.json`) aren't read.

- **Versions**: each entry's `version`, e.g. `3.5.0`.
- **Files**: `zipball`, the entry's `dist.url`:

  ```text
  https://api.github.com/repos/Seldaek/monolog/zipball/<commit>
  → php/api.github.com/repos/Seldaek/monolog/zipball/<commit>
  ```

A timeout is retried; any other error, including 404 for an unknown package, is not.

## Known bugs

- **Runtime dependencies are never reported.** `GetRequired()` in
  `Models/PackageVersion.cs` reads `require_dev` instead of `require`, so the dev
  dependencies are added twice instead.
- **The wrong field is checked.** `GetRequiredDev()` checks `require` instead of
  `require_dev`, and both only read anything when `require` is an object. A version with
  `require-dev` but no `require` adds no dependencies.
- **Minified metadata isn't expanded.** p2 answers leave out fields equal to the previous
  version's, so such versions lose their dependencies too.
- **Platform packages are followed.** `ext-*` and `lib-*` aren't filtered out, and each
  fails as an artifact of its own.
- **Known versions are never skipped.** `Php.cs` passes the package name to `HasVersion`
  instead of the version. The result is still right, because `AddVersion` doesn't
  overwrite, but every version's dependencies are read on every run.
- **A missing `dist` throws** `NullReferenceException`.
