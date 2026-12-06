// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Library.Skopeo.Models;

namespace Collector.DockerArchive;

/// <summary>
///   The S3 key of an image archive, following the <c>&lt;module&gt;/&lt;host&gt;&lt;path&gt;</c>
///   layout of the bucket and reversible back to the image reference.
/// </summary>
/// <remarks>
///   <code>
///   docker-archive/&lt;registry&gt;/&lt;repository&gt;/&lt;tag&gt;.oci.tar
///   docker-archive/&lt;registry&gt;/&lt;repository&gt;/@sha256-&lt;hex&gt;.oci.tar        (by digest)
///   docker-archive/&lt;registry&gt;/&lt;repository&gt;/&lt;tag&gt;@sha256-&lt;hex&gt;.oci.tar  (both)
///   </code>
///   The registry and repository are the normalised ones of
///   <see cref="ImageReference" /> and are kept as they are: repository
///   paths only contain <c>[a-z0-9._-]</c> and <c>/</c>, which S3 keys hold
///   unchanged. A registry port is written as <c>_port</c> (host names cannot
///   contain <c>_</c>), so keys stay free of <c>:</c>. Tags cannot start with
///   <c>@</c>, so <c>@</c> marks the digest. A tag's key is overwritten when
///   the tag is collected again; the archive inside records when.
/// </remarks>
public static partial class ArchiveKey {
  public const string C_MODULE = "docker-archive";
  public const string C_SUFFIX = ".oci.tar";

  private const string C_DIGEST_PREFIX_ = "sha256:";
  private const string C_KEY_DIGEST_PREFIX_ = "sha256-";

  /// <summary>
  ///   The key of the archive of <paramref name="reference" />, including the
  ///   <c>docker-archive/</c> module.
  /// </summary>
  /// <param name="reference">A reference with a tag, a digest or both.</param>
  /// <returns>The key.</returns>
  public static string Encode(ImageReference reference) {
    if (reference.Tag == null && reference.Digest == null) {
      throw new ArgumentException(
        "The reference has neither a tag nor a digest",
        nameof(reference)
      );
    }

    string registry = reference.Registry.Replace(':', '_');
    string file = reference.Tag ?? "";
    if (reference.Digest != null) {
      file += "@" +
              C_KEY_DIGEST_PREFIX_ +
              reference.Digest[C_DIGEST_PREFIX_.Length..];
    }

    return $"{C_MODULE}/{registry}/{reference.Repository}/{file}{C_SUFFIX}";
  }

  /// <summary>
  ///   The key without the module, as the delta link's storage path.
  /// </summary>
  /// <param name="reference">The reference.</param>
  /// <returns><c>&lt;registry&gt;/&lt;repository&gt;/&lt;file&gt;</c>.</returns>
  public static string EncodeStoragePath(ImageReference reference) {
    return Encode(reference)[(C_MODULE.Length + 1)..];
  }

  /// <summary>
  ///   The reference an archive key was made from.
  /// </summary>
  /// <param name="key">A key made by <see cref="Encode" />.</param>
  /// <param name="reference">The reference.</param>
  /// <returns>
  ///   False for keys of another layout (such as the flat
  ///   <c>docker-archive/&lt;host&gt;/&lt;name&gt;__COLON__&lt;tag&gt;.tar</c> keys of
  ///   older releases).
  /// </returns>
  public static bool TryDecode(string key,
                               [NotNullWhen(true)] out ImageReference?
                                 reference) {
    reference = null;
    string prefix = C_MODULE + "/";
    if (!key.StartsWith(prefix, StringComparison.Ordinal) ||
        !key.EndsWith(C_SUFFIX, StringComparison.Ordinal)) {
      return false;
    }

    string[] parts = key[prefix.Length..^C_SUFFIX.Length].Split('/');
    if (parts.Length < 3) {
      return false;
    }

    Match port = PortRegex().Match(parts[0]);
    string registry = port.Success
                        ? $"{port.Groups[1].Value}:{port.Groups[2].Value}"
                        : parts[0];
    string repository = string.Join('/', parts[1..^1]);
    string file = parts[^1];
    string? tag = file;
    string? digest = null;
    int at = file.IndexOf('@');
    if (at >= 0) {
      string hex = file[(at + 1)..];
      if (!hex.StartsWith(C_KEY_DIGEST_PREFIX_, StringComparison.Ordinal)) {
        return false;
      }

      digest = C_DIGEST_PREFIX_ + hex[C_KEY_DIGEST_PREFIX_.Length..];
      tag = at == 0 ? null : file[..at];
    }

    try {
      reference = ImageReference.Create(registry, repository, tag, digest);
    } catch (FormatException) {
      return false;
    }

    return Encode(reference) == key;
  }

  [GeneratedRegex("^(.+)_([0-9]{1,5})$")]
  private static partial Regex PortRegex();
}