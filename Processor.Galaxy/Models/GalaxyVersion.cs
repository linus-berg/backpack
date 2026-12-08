// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Processor.Galaxy.Models;

/// <summary>
///   One version of a collection, as
///   <c>.../collections/index/&lt;namespace&gt;/&lt;name&gt;/versions/&lt;version&gt;/</c>
///   describes it.
/// </summary>
public sealed class GalaxyVersion {
  /// <summary>The version, e.g. <c>14.1.0</c>.</summary>
  public string? version { get; set; }

  /// <summary>
  ///   Where the tarball is downloaded, e.g.
  ///   <c>https://galaxy.ansible.com/api/v3/plugin/ansible/content/published/collections/artifacts/community-general-14.1.0.tar.gz</c>.
  ///   It redirects to a signed URL that expires; this one stays the same.
  /// </summary>
  public string? download_url { get; set; }

  /// <summary>The tarball's name, size and checksum.</summary>
  public GalaxyArtifact? artifact { get; set; }

  /// <summary>The collection's <c>galaxy.yml</c> metadata.</summary>
  public GalaxyVersionMetadata? metadata { get; set; }
}

/// <summary>
///   The tarball of a version.
/// </summary>
public sealed class GalaxyArtifact {
  /// <summary>E.g. <c>community-general-14.1.0.tar.gz</c>.</summary>
  public string? filename { get; set; }

  /// <summary>The SHA-256 of the tarball, in hex.</summary>
  public string? sha256 { get; set; }

  /// <summary>The size in bytes.</summary>
  public long size { get; set; }
}

/// <summary>
///   The parts of a version's metadata the processor reads.
/// </summary>
public sealed class GalaxyVersionMetadata {
  /// <summary>
  ///   The collections this version needs, by full name, each with a version
  ///   range, e.g. <c>{ "community.library_inventory_filtering_v1": "&gt;=1.0.0" }</c>.
  /// </summary>
  public Dictionary<string, string>? dependencies { get; set; }
}
