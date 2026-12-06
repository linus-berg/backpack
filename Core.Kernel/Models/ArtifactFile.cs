// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Core.Kernel.Models;

/// <summary>
///   Represents a file associated with an artifact version.
/// </summary>
public record ArtifactFile {
  /// <summary>
  ///   Gets or sets the URI of the file.
  /// </summary>
  public required string uri { get; set; }

  /// <summary>
  ///   Gets or sets the folder where the file is located.
  /// </summary>
  public string folder { get; set; } = "";

  /// <summary>
  ///   Where to store the file within its folder, replacing the
  ///   <c>&lt;host&gt;&lt;path&gt;</c> derived from <see cref="uri" />: the
  ///   key becomes <c>&lt;folder&gt;/&lt;storage_path&gt;</c>, taken as
  ///   written. Lets a file downloaded from a mirror be stored where the
  ///   original would be, e.g. <c>repo.maven.org/file.txt</c> for
  ///   <c>https://maven-mirror.google.com/file.txt</c>. Null or empty means
  ///   no override; see <see cref="StoragePath" /> for what is accepted.
  /// </summary>
  public string? storage_path { get; set; }
}