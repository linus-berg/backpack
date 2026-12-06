using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Library.Skopeo.Models;

/// <summary>
///   An image reference, <c>[registry[:port]/]repository[:tag][@digest]</c>,
///   parsed by the grammar of the distribution project and normalised the
///   way Docker does it: no registry means <c>docker.io</c>, and single
///   component Docker Hub names get <c>library/</c>.
/// </summary>
/// <remarks>
///   <c>index.docker.io</c> and <c>registry-1.docker.io</c> are the same
///   registry as <c>docker.io</c> and are normalised to it, so one image has
///   exactly one name.
/// </remarks>
public sealed partial class ImageReference {
  public const string C_DOCKER_HUB = "docker.io";

  /* distribution: NameTotalLengthMax. */
  private const int C_MAX_NAME_LENGTH_ = 255;

  private static readonly HashSet<string> S_DOCKER_HUB_ALIASES_ =
    new(StringComparer.Ordinal) {
      "docker.io",
      "index.docker.io",
      "registry-1.docker.io"
    };

  private ImageReference(string registry, string repository, string? tag,
                         string? digest) {
    Registry = registry;
    Repository = repository;
    Tag = tag;
    Digest = digest;
  }

  /// <summary>
  ///   Registry host, lower case, with <c>:port</c> when one was given, e.g.
  ///   <c>docker.io</c> or <c>registry.internal:5000</c>.
  /// </summary>
  public string Registry { get; }

  /// <summary>
  ///   Repository path within the registry, e.g. <c>library/nginx</c>.
  /// </summary>
  public string Repository { get; }

  /// <summary>The tag, or null for a reference by digest only.</summary>
  public string? Tag { get; }

  /// <summary>
  ///   The digest (<c>sha256:&lt;hex&gt;</c>), or null for a reference by
  ///   tag only.
  /// </summary>
  public string? Digest { get; }

  /// <summary><c>registry/repository</c>.</summary>
  public string Name => $"{Registry}/{Repository}";

  /// <summary>
  ///   What skopeo copies: by digest when there is one (the tag is then only
  ///   recorded), else by tag.
  /// </summary>
  public string Source =>
    Digest != null
      ? $"docker://{Name}@{Digest}"
      : $"docker://{Name}:{Tag}";

  /// <summary>
  ///   The full, normalised reference, e.g.
  ///   <c>docker.io/library/nginx:1.27</c> or
  ///   <c>ghcr.io/org/app:1.0@sha256:...</c>.
  /// </summary>
  public override string ToString() {
    string text = Name;
    if (Tag != null) {
      text += ":" + Tag;
    }

    if (Digest != null) {
      text += "@" + Digest;
    }

    return text;
  }

  /// <summary>
  ///   Parses and normalises a reference.
  /// </summary>
  /// <param name="text">
  ///   E.g. <c>nginx:1.27</c>, <c>docker.io/nginx:1.27</c>,
  ///   <c>registry.internal:5000/team/app:1.0</c> or
  ///   <c>ghcr.io/org/app@sha256:...</c>.
  /// </param>
  /// <param name="reference">The parsed reference.</param>
  /// <param name="problem">Why the text is not a valid reference.</param>
  /// <returns>True when the text is a valid reference.</returns>
  public static bool TryParse(string? text,
                              [NotNullWhen(true)] out ImageReference? reference,
                              [NotNullWhen(false)] out string? problem) {
    reference = null;
    if (string.IsNullOrWhiteSpace(text)) {
      problem = "it is empty";
      return false;
    }

    string rest = text;
    string? digest = null;
    int at = rest.IndexOf('@');
    if (at >= 0) {
      digest = rest[(at + 1)..];
      rest = rest[..at];
      if (!DigestRegex().IsMatch(digest)) {
        problem = $"'{digest}' is not a sha256 digest";
        return false;
      }
    }

    /* The tag follows the last ':' after the last '/'; a ':' before that
       separates the registry's port. */
    string? tag = null;
    int colon = rest.LastIndexOf(':');
    if (colon > rest.LastIndexOf('/')) {
      tag = rest[(colon + 1)..];
      rest = rest[..colon];
      if (!TagRegex().IsMatch(tag)) {
        problem = $"'{tag}' is not a valid tag";
        return false;
      }
    }

    string registry = C_DOCKER_HUB;
    string repository = rest;
    int slash = rest.IndexOf('/');
    if (slash > 0) {
      string first = rest[..slash];
      /* Docker's rule: the first component is a registry when it looks
         like a host (a dot, a port or localhost). Repository paths are
         lower case, so an upper case letter also means a host. */
      if (first.Contains('.') ||
          first.Contains(':') ||
          first == "localhost" ||
          first.Any(char.IsUpper)) {
        registry = first.ToLowerInvariant();
        repository = rest[(slash + 1)..];
      }
    }

    if (!RegistryRegex().IsMatch(registry)) {
      problem = $"'{registry}' is not a valid registry host";
      return false;
    }

    if (S_DOCKER_HUB_ALIASES_.Contains(registry)) {
      registry = C_DOCKER_HUB;
      if (!repository.Contains('/')) {
        repository = "library/" + repository;
      }
    }

    if (!RepositoryRegex().IsMatch(repository)) {
      problem = $"'{repository}' is not a valid repository name";
      return false;
    }

    if (registry.Length + 1 + repository.Length > C_MAX_NAME_LENGTH_) {
      problem = $"the name is longer than {C_MAX_NAME_LENGTH_} characters";
      return false;
    }

    reference = new ImageReference(registry, repository, tag, digest);
    problem = null;
    return true;
  }

  /// <summary>
  ///   Parses and normalises a reference.
  /// </summary>
  /// <param name="text">The reference.</param>
  /// <returns>The parsed reference.</returns>
  /// <exception cref="FormatException">Not a valid reference.</exception>
  public static ImageReference Parse(string text) {
    if (!TryParse(text, out ImageReference? reference, out string? problem)) {
      throw new FormatException(
        $"'{text}' is not a valid image reference: {problem}"
      );
    }

    return reference;
  }

  /// <summary>
  ///   A reference from its parts, which have to be normalised already.
  /// </summary>
  /// <param name="registry">Registry host, with <c>:port</c>.</param>
  /// <param name="repository">Repository path.</param>
  /// <param name="tag">Tag, or null.</param>
  /// <param name="digest">Digest, or null.</param>
  /// <returns>The reference.</returns>
  /// <exception cref="FormatException">
  ///   A part is invalid or not normalised.
  /// </exception>
  public static ImageReference Create(string registry, string repository,
                                      string? tag, string? digest) {
    ImageReference reference = Parse(
      $"{registry}/{repository}" +
      (tag == null ? "" : ":" + tag) +
      (digest == null ? "" : "@" + digest)
    );
    if (reference.Registry != registry ||
        reference.Repository != repository) {
      throw new FormatException(
        $"'{registry}/{repository}' is not a normalised name " +
        $"(it is '{reference.Name}')"
      );
    }

    return reference;
  }

  /* distribution's domain: dot separated components of letters, digits and
     inner dashes, and an optional port. IPv6 literals are not supported. */
  [GeneratedRegex(
    @"^(?:[a-z0-9]|[a-z0-9][a-z0-9-]*[a-z0-9])(?:\.(?:[a-z0-9]|[a-z0-9][a-z0-9-]*[a-z0-9]))*(?::[0-9]{1,5})?$"
  )]
  private static partial Regex RegistryRegex();

  /* distribution's path: components of [a-z0-9] separated by '.', '_',
     '__' or dashes. */
  [GeneratedRegex(
    @"^[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*(?:/[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*)*$"
  )]
  private static partial Regex RepositoryRegex();

  [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$")]
  private static partial Regex TagRegex();

  [GeneratedRegex("^sha256:[a-f0-9]{64}$")]
  private static partial Regex DigestRegex();
}