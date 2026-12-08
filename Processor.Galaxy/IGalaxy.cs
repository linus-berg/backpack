// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using Core.Kernel.Models;

namespace Processor.Galaxy;

/// <summary>
///   Resolves Ansible collections from Galaxy.
/// </summary>
public interface IGalaxy {
  /// <summary>
  ///   Adds every version the artifact doesn't have yet, each with its
  ///   tarball and its dependencies.
  /// </summary>
  /// <param name="artifact">The artifact, as stored.</param>
  /// <param name="token">Cancels the requests.</param>
  /// <returns>The same artifact.</returns>
  Task<Artifact> ProcessArtifact(Artifact artifact,
                                 CancellationToken token = default);

  /// <summary>
  ///   Lists every version, but reads the tarball and dependencies of the
  ///   newest one only, so a preview takes a few requests rather than one
  ///   per version.
  /// </summary>
  /// <param name="artifact">An artifact that isn't stored.</param>
  /// <param name="token">Cancels the requests.</param>
  /// <returns>The same artifact.</returns>
  Task<Artifact> PreviewArtifact(Artifact artifact,
                                 CancellationToken token = default);
}
