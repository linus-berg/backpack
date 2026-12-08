// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Processor.Galaxy;

/// <summary>
///   A collection's full name, <c>&lt;namespace&gt;.&lt;name&gt;</c>, e.g.
///   <c>community.general</c>: the artifact ID, what
///   <c>ansible-galaxy collection install</c> takes, and how collections name
///   their dependencies.
/// </summary>
/// <param name="namespace">The namespace, e.g. <c>community</c>.</param>
/// <param name="name">The name within the namespace, e.g. <c>general</c>.</param>
public sealed partial record CollectionName(string @namespace, string name) {
  /// <summary>
  ///   Parses a full name. Galaxy names are lower case letters, digits and
  ///   <c>_</c>, so anything else (upper case, a missing or second dot, a
  ///   path) is rejected rather than guessed at.
  /// </summary>
  /// <param name="text">The text to parse.</param>
  /// <param name="collection">The name, when it is valid.</param>
  /// <returns>True when <paramref name="text" /> is a full collection name.</returns>
  public static bool TryParse(string? text,
                              [NotNullWhen(true)] out CollectionName? collection) {
    collection = null;
    if (text == null) {
      return false;
    }

    Match match = Pattern().Match(text);
    if (!match.Success) {
      return false;
    }

    collection = new CollectionName(
      match.Groups["namespace"].Value,
      match.Groups["name"].Value
    );
    return true;
  }

  /// <summary>
  ///   The full name, e.g. <c>community.general</c>.
  /// </summary>
  public override string ToString() {
    return $"{@namespace}.{name}";
  }

  [GeneratedRegex(@"^(?<namespace>[a-z0-9_]+)\.(?<name>[a-z0-9_]+)$")]
  private static partial Regex Pattern();
}
