// Copyright (c) 2022 Linus Berg. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using Core.Kernel.Messages;
using Microsoft.Extensions.Logging;

namespace Core.Kernel.Extensions;

/// <summary>
///   Helpers shared by collectors.
/// </summary>
public static class CollectorExtensions {
  /// <summary>
  ///   For collectors with a storage layout of their own: warns when a
  ///   request has a storage path override, which they don't apply, so that
  ///   it isn't ignored silently.
  /// </summary>
  /// <param name="logger">The collector's logger.</param>
  /// <param name="request">The request being handled.</param>
  public static void WarnIfStoragePathIgnored(this ILogger logger,
                                              ArtifactCollectRequest request) {
    if (!StoragePath.IsSet(request.storage_path)) {
      return;
    }

    logger.LogWarning(
      "{Location} has the storage path {StoragePath}, which this collector doesn't support; storing it at its usual place",
      request.location,
      request.storage_path
    );
  }
}
