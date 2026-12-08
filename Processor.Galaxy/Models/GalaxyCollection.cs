// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Processor.Galaxy.Models;

/// <summary>
///   A collection, as <c>.../collections/index/&lt;namespace&gt;/&lt;name&gt;/</c>
///   describes it.
/// </summary>
public sealed class GalaxyCollection {
  /// <summary>The namespace, e.g. <c>community</c>.</summary>
  public string? @namespace { get; set; }

  /// <summary>The name within the namespace, e.g. <c>general</c>.</summary>
  public string? name { get; set; }

  /// <summary>The maintainers deprecated the collection.</summary>
  public bool deprecated { get; set; }

  /// <summary>The newest version, by version number.</summary>
  public GalaxyVersionRef? highest_version { get; set; }
}
